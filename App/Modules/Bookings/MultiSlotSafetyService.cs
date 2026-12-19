using System.Data;
using App.Modules.Bookings.Data;
using App.StartUp.Database;
using CSharp_Result;
using Domain.Booking;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Bookings;

// one entry of the rollback drain list (multi-slot plan §4.6 step 5): a feature row old code must never see
public sealed record MultiSlotDrainRow(Guid Id, string Reason, BookStatus Status, DateOnly Date, TimeOnly Time, Guid? PartyId);

public sealed record PassportKeyBackfillResult(int Keyed, int Unkeyed, int ErasedBlockers, bool Complete);

public sealed record TicketBackfillResult(int Inserted, int Ambiguous, int Uncovered, bool Complete);

public sealed record MultiSlotSweepResult(int FencesResolved, int Reconciled, int PinsChanged, int KeysCleared, int Keyed);

// The database lifecycle of the multi-slot safety foundation (multi-slot plan §4.3, §4.4, §4.6): the passport guard
// toggle, the passport-key and ticket-ownership backfills, the drain list and the safety sweep. Every write runs in
// its own READ COMMITTED transaction; per-booking work goes through BookingMultiSlotSafety.Lock (the one lock order).
public sealed class MultiSlotSafetyService(
  MainDbContext db,
  IPassportKeyer keyer,
  ILogger<MultiSlotSafetyService> logger
)
{
  private const int Batch = 500;

  // Singapore calendar date of `now` minus a day: every row whose departure has not passed is on or after it
  private static DateOnly Horizon(DateTimeOffset now) => DateOnly.FromDateTime(now.UtcDateTime.AddHours(8)).AddDays(-1);

  private static bool Passed(DateOnly d, TimeOnly t, DateTimeOffset now) =>
    BookingPurchaseTiming.DepartureUtc(d, t) <= now.UtcDateTime;

  public Task<MultiSlotSafetyState> State() => MultiSlotGate.ReadState(db);

  // does this pod's configured secret match the guard's (what the admin sees; never the identity bytes)
  public async Task<bool> KeyMatches() => (await this.State()).KeyMatches(keyer.Identity);

  // ---------------------------------------------------------------- drain list

  // still being worked on, whatever the date (until the refund job, staff or a buyer ends them)
  private static readonly byte[] Open =
  [
    (byte)BookStatus.Pending,
    (byte)BookStatus.Buying,
    (byte)BookStatus.Recovering,
    (byte)BookStatus.RequireManualIntervention,
  ];

  // Feature rows (multi-slot or party-only) old code must never see. Interpretation of plan §4.6 step 5:
  //  - "open": Pending, Buying, Recovering, RequireManualIntervention — any date, until they end;
  //  - "completed": Completed whose latest requested departure has not passed (afterwards the ticket is travelled);
  //  - "fence": pay started, no booking number, fence not resolved (resolves only at the sweep);
  //  - "unreconciled": stale proof not yet reconciled (cleared only at the sweep);
  //  - "termination_unconfirmed": Terminated without a positive KTMB cancellation confirmation — any date.
  public async Task<IReadOnlyList<MultiSlotDrainRow>> Drain(DateTimeOffset now, int limit = 1000)
  {
    var horizon = Horizon(now);
    var rows = await db
      .Bookings.AsNoTracking()
      .Where(BookingMultiSlotSafety.IsFeatureRow)
      .Where(x =>
        Open.Contains(x.Status)
        || (x.Status == (byte)BookStatus.Completed && x.Date >= horizon)
        || (x.Status == (byte)BookStatus.Terminated && !db.BookingCancellations.Any(c => c.Id == x.Id && c.ConfirmedAt != null))
        || (x.PayStartedAt != null && x.FenceResolvedAt == null && x.BookingNo == null)
        || db.BookingAttemptEvidence.Any(e => e.BookingId == x.Id && e.Unreconciled)
      )
      .Select(x => new
      {
        x.Id,
        x.Status,
        x.Date,
        x.Time,
        x.LastSlotTime,
        x.PartyId,
        x.BookingNo,
        x.PayStartedAt,
        x.FenceResolvedAt,
        Unreconciled = db.BookingAttemptEvidence.Any(e => e.BookingId == x.Id && e.Unreconciled),
        Confirmed = db.BookingCancellations.Any(c => c.Id == x.Id && c.ConfirmedAt != null),
      })
      .OrderBy(x => x.Date)
      .ThenBy(x => x.Id)
      .ToListAsync();

    var drain = new List<MultiSlotDrainRow>();
    foreach (var x in rows)
    {
      var deadline = x.LastSlotTime ?? x.Time;
      string? reason =
        x.PayStartedAt != null && x.FenceResolvedAt == null && x.BookingNo == null ? "fence"
        : x.Unreconciled ? "unreconciled"
        : Open.Contains(x.Status) ? "open"
        : x.Status == (byte)BookStatus.Completed && !Passed(x.Date, deadline, now) ? "completed"
        : x.Status == (byte)BookStatus.Terminated && !x.Confirmed ? "termination_unconfirmed"
        : null;
      if (reason != null)
        drain.Add(new MultiSlotDrainRow(x.Id, reason, (BookStatus)x.Status, x.Date, x.Time, x.PartyId));
      if (drain.Count >= limit)
        break;
    }
    return drain;
  }

  // ---------------------------------------------------------------- the guard toggle

  // protected bookings (departure ahead) whose key does not count for this secret identity: none, or another secret's
  private async Task<(int Unkeyed, int Erased)> UnkeyedProtected(DateTimeOffset now, byte[]? identity, CancellationToken ct = default)
  {
    var horizon = Horizon(now);
    var rows = await db
      .Bookings.AsNoTracking()
      .Where(x => x.Date >= horizon && (x.PassportKey == null || x.PassportKeyId == null || identity == null || x.PassportKeyId != identity))
      .Select(x => new { x.Date, Deadline = x.LastSlotTime ?? x.Time, Blank = x.Passenger.PassportNumber == "" })
      .ToListAsync(ct);
    var live = rows.Where(r => !Passed(r.Date, r.Deadline, now)).ToList();
    return (live.Count(r => !r.Blank), live.Count(r => r.Blank));
  }

  private Task<int> UncoveredTickets() =>
    db
      .Database.SqlQueryRaw<int>(
        "SELECT ((SELECT COUNT(*) FROM \"Bookings\" b WHERE booking_ticket_identifier(b.\"BookingNo\") <> '' "
          + "AND booking_ticket_identifier(b.\"TicketNo\") <> '' AND NOT EXISTS (SELECT 1 FROM \"KtmbTickets\" t "
          + "WHERE t.\"BookingId\" = b.\"Id\" AND t.\"BookingNumber\" = booking_ticket_identifier(b.\"BookingNo\") "
          + "AND t.\"TicketNumber\" = booking_ticket_identifier(b.\"TicketNo\"))) "
          + "+ (SELECT COUNT(*) FROM \"KtmbTickets\" t WHERE t.\"BookingNumber\" <> booking_ticket_identifier(t.\"BookingNumber\") "
          + "OR t.\"TicketNumber\" <> booking_ticket_identifier(t.\"TicketNumber\")))::int AS \"Value\""
      )
      .SingleAsync();

  private async Task<MultiSlotSafetyData> Row(CancellationToken ct = default) =>
    await db.MultiSlotSafety.FirstOrDefaultAsync(x => x.Id == MultiSlotSafetyData.SingletonId, ct)
    ?? throw new InvalidOperationException("The MultiSlotSafety singleton row is missing (migration AddMultiSlotBookings)");

  // Shared guard locks allow backfill and sweep to overlap. Serialize their
  // readiness measurements/writes, and wait for admitted feature creates.
  private async Task<MultiSlotSafetyData> LockReadiness(CancellationToken ct = default)
  {
    var row = await db.MultiSlotSafety.FromSqlRaw("SELECT * FROM \"MultiSlotSafety\" WHERE \"Id\" = 1 FOR UPDATE").SingleAsync(ct);
    await db.Entry(row).ReloadAsync(ct);
    return row;
  }

  // Turn the passport guard ON: only with the passport-key secret configured, zero un-keyed protected rows (erased
  // rows are tracked blockers, not refusals) and full KTMB ticket-ownership coverage. EXCLUSIVE guard lock.
  public async Task<Result<MultiSlotSafetyState>> GuardOn(string? by, DateTimeOffset now)
  {
    if (!keyer.Configured)
      return BookingMultiSlotSafety.Refuse("passport_key_unconfigured", "Booking:PassportKeySecret is not configured");
    await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
    await BookingMultiSlotSafety.LockGuardExclusive(db);
    var current = await Row();
    // the secret identity changes only from OFF (empty drain): a running guard is never re-pointed to another secret
    if (current.PassportGuard && current.PassportKeyId != null && !current.PassportKeyId.AsSpan().SequenceEqual(keyer.Identity))
      return BookingMultiSlotSafety.Refuse("passport_key_mismatch",
        "The guard runs with another Booking:PassportKeySecret: turn it off (empty drain), re-key, then on");
    var (unkeyed, erased) = await UnkeyedProtected(now, keyer.Identity);
    var uncovered = await UncoveredTickets();
    if (unkeyed > 0 || uncovered > 0)
      return BookingMultiSlotSafety.Refuse(
        "backfill_incomplete",
        $"Run both backfills first: {unkeyed} un-keyed protected booking(s), {uncovered} booking(s) without ticket ownership"
      );
    var row = current;
    row.PassportGuard = true;
    row.PassportKeyId = keyer.Identity;
    row.PassportBackfillAt ??= now.UtcDateTime;
    row.TicketBackfillAt ??= now.UtcDateTime;
    row.UpdatedAt = now.UtcDateTime;
    row.UpdatedBy = by;
    await db.SaveChangesAsync();
    await tx.CommitAsync();
    logger.LogWarning("Multi-slot passport guard turned ON ({Erased} erased blocker row(s))", erased);
    return new MultiSlotSafetyState(row.PassportGuard, row.PassportBackfillAt, row.TicketBackfillAt, row.PassportKeyId);
  }

  // Turn the passport guard OFF: only when the drain list is empty, checked under the EXCLUSIVE guard lock, so no
  // uncommitted feature admission or claim (they hold the SHARED lock) can be missed.
  public async Task<Result<MultiSlotSafetyState>> GuardOff(string? by, DateTimeOffset now)
  {
    await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
    await BookingMultiSlotSafety.LockGuardExclusive(db);
    var drain = await this.Drain(now, 1);
    if (drain.Count > 0)
      return BookingMultiSlotSafety.Refuse("drain_not_empty", "Feature bookings are still live: see admin/multi-slot-drain");
    var row = await Row();
    row.PassportGuard = false;
    row.UpdatedAt = now.UtcDateTime;
    row.UpdatedBy = by;
    await db.SaveChangesAsync();
    await tx.CommitAsync();
    logger.LogWarning("Multi-slot passport guard turned OFF");
    return new MultiSlotSafetyState(row.PassportGuard, row.PassportBackfillAt, row.TicketBackfillAt, row.PassportKeyId);
  }

  // ---------------------------------------------------------------- backfills

  // may this pod (re-)key rows? Only with its secret being the guard's, or while the guard is off (guard/on then adopts
  // this pod's identity and re-validates every protected row). A pod with another secret never rewrites keys.
  private static bool MayKey(BookingMultiSlotSafety.GuardState guard, byte[]? identity) =>
    identity != null && (!guard.On || (guard.KeyId != null && guard.KeyId.AsSpan().SequenceEqual(identity)));

  // Keys un-keyed (or other-secret keyed) bookings whose departure has not passed. Every batch is its own READ
  // COMMITTED transaction holding the SHARED guard lock, and re-checks this pod's identity against the guard AFTER
  // the lock: a guard/on (EXCLUSIVE) with another identity can never interleave with a batch that rewrites keys.
  private async Task<int> KeyBatches(DateTimeOffset now, int maxBatches, CancellationToken ct = default)
  {
    if (!keyer.Configured)
      return 0;
    var identity = keyer.Identity!;
    var horizon = Horizon(now);
    var keyed = 0;
    for (var i = 0; i < maxBatches; i++)
    {
      ct.ThrowIfCancellationRequested();
      db.ChangeTracker.Clear();
      await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
      if (!MayKey(await BookingMultiSlotSafety.LockGuardState(db, ct), identity))
        break;
      var rows = await db
        .Bookings.Where(x =>
          (x.PassportKey == null || x.PassportKeyId == null || x.PassportKeyId != identity)
          && x.Date >= horizon
          && x.Passenger.PassportNumber != ""
        )
        .OrderBy(x => x.Id)
        .Take(Batch)
        .ToListAsync(ct);
      if (rows.Count == 0)
        break;
      foreach (var r in rows)
      {
        ct.ThrowIfCancellationRequested();
        keyer.Stamp(r);
      }
      await db.SaveChangesAsync(ct);
      await tx.CommitAsync(ct);
      keyed += rows.Count;
      if (rows.Count < Batch)
        break;
    }
    db.ChangeTracker.Clear();
    return keyed;
  }

  // rerunnable: keys every protected booking; reports what is left. Erased rows (blank passport) cannot be keyed:
  // they are blockers that refuse feature claims on their date + direction until they depart. The readiness stamp is
  // written under the same SHARED guard lock and identity re-check as the batches.
  public async Task<Result<PassportKeyBackfillResult>> BackfillPassportKeys(DateTimeOffset now)
  {
    if (!keyer.Configured)
      return BookingMultiSlotSafety.Refuse("passport_key_unconfigured", "Booking:PassportKeySecret is not configured");
    var keyed = await this.KeyBatches(now, int.MaxValue);
    await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
    if (!MayKey(await BookingMultiSlotSafety.LockGuardState(db), keyer.Identity))
      return BookingMultiSlotSafety.Refuse("passport_key_mismatch",
        "The guard runs with another Booking:PassportKeySecret: this pod must not re-key");
    var row = await LockReadiness();
    var (unkeyed, erased) = await UnkeyedProtected(now, keyer.Identity);
    var complete = unkeyed == 0;
    row.PassportBackfillAt = complete ? now.UtcDateTime : null;
    row.UpdatedAt = now.UtcDateTime;
    await db.SaveChangesAsync();
    await tx.CommitAsync();
    logger.LogInformation("Passport-key backfill keyed {Keyed}; {Unkeyed} un-keyed, {Erased} erased blocker(s)", keyed, unkeyed, erased);
    return new PassportKeyBackfillResult(keyed, unkeyed, erased, complete);
  }

  // the KtmbTickets ownership backfill (also run by the migration), rerunnable over every identifier-bearing status;
  // pre-existing duplicates are recorded as ambiguous (never claimed by a feature row). Only while the guard is off:
  // with it on, every identifier write already goes through BookingMultiSlotSafety.OwnTicket.
  public const string TicketBackfillSql =
    "INSERT INTO \"KtmbTickets\" (\"Id\", \"BookingNumber\", \"TicketNumber\", \"BookingId\", \"AttemptId\", \"Ambiguous\", \"CreatedAt\") "
    + "SELECT gen_random_uuid(), booking_ticket_identifier(b.\"BookingNo\"), booking_ticket_identifier(b.\"TicketNo\"), b.\"Id\", NULL, false, now() "
    + "FROM \"Bookings\" b WHERE booking_ticket_identifier(b.\"BookingNo\") <> '' AND booking_ticket_identifier(b.\"TicketNo\") <> '' "
    + "ON CONFLICT (\"BookingNumber\", \"TicketNumber\", \"BookingId\") DO NOTHING";

  public const string TicketAmbiguousSql =
    "UPDATE \"KtmbTickets\" t SET \"Ambiguous\" = true FROM (SELECT \"BookingNumber\", \"TicketNumber\" "
    + "FROM \"KtmbTickets\" GROUP BY \"BookingNumber\", \"TicketNumber\" HAVING COUNT(*) > 1) d "
    + "WHERE t.\"BookingNumber\" = d.\"BookingNumber\" AND t.\"TicketNumber\" = d.\"TicketNumber\" AND NOT t.\"Ambiguous\"";

  public async Task<Result<TicketBackfillResult>> BackfillTickets(DateTimeOffset now)
  {
    await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
    await BookingMultiSlotSafety.LockGuardExclusive(db);
    if (await BookingMultiSlotSafety.ReadGuard(db))
      return BookingMultiSlotSafety.Refuse("guard_on", "The ticket backfill runs only while the passport guard is off");
    // Reconcile owners written by an older backfill, including proof-only owners
    // whose numbers no longer appear on the booking. Preserve one row per owner
    // and any ambiguity marker before normalizing keys that may collide.
    await db.Database.ExecuteSqlRawAsync("LOCK TABLE \"KtmbTickets\" IN SHARE ROW EXCLUSIVE MODE");
    await db.Database.ExecuteSqlRawAsync("""
      UPDATE "KtmbTickets" t SET "Ambiguous" = true
      FROM "KtmbTickets" old
      WHERE old."Ambiguous" AND NOT t."Ambiguous" AND old."BookingId" = t."BookingId"
        AND booking_ticket_identifier(old."BookingNumber") = booking_ticket_identifier(t."BookingNumber")
        AND booking_ticket_identifier(old."TicketNumber") = booking_ticket_identifier(t."TicketNumber");
      DELETE FROM "KtmbTickets" t USING (
        SELECT "Id", row_number() OVER (
          PARTITION BY booking_ticket_identifier("BookingNumber"), booking_ticket_identifier("TicketNumber"), "BookingId"
          ORDER BY ("AttemptId" IS NULL), "CreatedAt", "Id") AS rank
        FROM "KtmbTickets"
      ) d WHERE t."Id" = d."Id" AND d.rank > 1;
      UPDATE "KtmbTickets" SET "BookingNumber" = booking_ticket_identifier("BookingNumber"),
        "TicketNumber" = booking_ticket_identifier("TicketNumber")
      WHERE "BookingNumber" <> booking_ticket_identifier("BookingNumber")
        OR "TicketNumber" <> booking_ticket_identifier("TicketNumber");
      """);
    var inserted = await db.Database.ExecuteSqlRawAsync(TicketBackfillSql);
    var ambiguous = await db.Database.ExecuteSqlRawAsync(TicketAmbiguousSql);
    var uncovered = await this.UncoveredTickets();
    var row = await Row();
    row.TicketBackfillAt = uncovered == 0 ? now.UtcDateTime : null;
    row.UpdatedAt = now.UtcDateTime;
    await db.SaveChangesAsync();
    await tx.CommitAsync();
    logger.LogInformation("Ticket ownership backfill inserted {Inserted}, marked {Ambiguous} ambiguous, {Uncovered} uncovered", inserted, ambiguous, uncovered);
    return new TicketBackfillResult(inserted, ambiguous, uncovered, uncovered == 0);
  }

  // ---------------------------------------------------------------- the safety sweep

  // One booking at a time through the one lock order: resolves fences whose latest REQUESTED departure passed (the
  // ONLY writer of FenceResolvedAt), clears unreconciled markers at the same moment, recomputes the party pin and
  // emits CDC for pin changes. Then clears PassportKey of erased rows whose protection ended, and keys any new
  // un-keyed protected rows (if some cannot be keyed, the passport backfill stamp is cleared: the gate fails closed).
  public async Task<MultiSlotSweepResult> Sweep(DateTimeOffset now, CancellationToken ct = default)
  {
    ct.ThrowIfCancellationRequested();
    var fenced = await db
      .Bookings.AsNoTracking()
      .Where(x => x.PayStartedAt != null && x.FenceResolvedAt == null)
      .Select(x => new { x.Id, x.Date, Deadline = x.LastSlotTime ?? x.Time })
      .ToListAsync(ct);
    var stale = await db
      .BookingAttemptEvidence.AsNoTracking()
      .Where(e => e.Unreconciled)
      .Join(db.Bookings, e => e.BookingId, b => b.Id, (e, b) => new { b.Id, b.Date, Deadline = b.LastSlotTime ?? b.Time })
      .Distinct()
      .ToListAsync(ct);
    var due = fenced
      .Concat(stale)
      .Where(x => Passed(x.Date, x.Deadline, now))
      .Select(x => x.Id)
      .Distinct()
      .ToList();

    int resolved = 0, reconciled = 0, pins = 0;
    foreach (var id in due)
    {
      ct.ThrowIfCancellationRequested();
      try
      {
        var (f, r, p) = await this.SweepOne(id, now, ct);
        resolved += f;
        reconciled += r;
        pins += p ? 1 : 0;
      }
      catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
      {
        logger.LogError(e, "Multi-slot sweep failed for Booking '{Id}'; retrying next run", id);
      }
      finally
      {
        db.ChangeTracker.Clear();
      }
    }

    var cleared = 0;
    try
    {
      cleared = await this.ClearEndedKeys(now, ct);
    }
    catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
    {
      logger.LogError(e, "Multi-slot erased-key cleanup failed; retrying next run");
    }
    var keyed = 0;
    try
    {
      keyed = await this.KeyBatches(now, 4, ct);
    }
    catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
    {
      logger.LogError(e, "Multi-slot passport keying failed; retrying next run");
    }
    // Measure readiness even if a batch failed: its transaction has disposed
    // and rolled back, so the fresh measurement can clear an obsolete stamp.
    try
    {
      // the readiness clear crosses the same boundary as the key batches: its own READ COMMITTED transaction, the
      // SHARED guard lock, and a fresh identity check AFTER the lock, so a sweep on a pod with another (or old) secret
      // can never clear the readiness of a guard turned on with a new identity
      db.ChangeTracker.Clear();
      await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
      var guard = await BookingMultiSlotSafety.LockGuardState(db, ct);
      if (MayKey(guard, keyer.Identity))
      {
        var safety = await LockReadiness(ct);
        if (safety.PassportBackfillAt != null)
        {
          // measured against the guard's identity (or this pod's while the guard is off)
          var (unkeyed, _) = await UnkeyedProtected(now, guard.On ? guard.KeyId : keyer.Identity, ct);
          if (unkeyed > 0)
          {
            safety.PassportBackfillAt = null;
            safety.UpdatedAt = now.UtcDateTime;
            await db.SaveChangesAsync(ct);
            logger.LogWarning("{Unkeyed} un-keyed protected booking(s): multi-slot admission is off until the passport-key backfill completes", unkeyed);
          }
        }
      }
      await tx.CommitAsync(ct);
    }
    catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
    {
      logger.LogError(e, "Multi-slot readiness check failed; retrying next run");
    }
    return new MultiSlotSweepResult(resolved, reconciled, pins, cleared, keyed);
  }

  private async Task<(int Resolved, int Reconciled, bool PinChanged)> SweepOne(Guid id, DateTimeOffset now, CancellationToken ct)
  {
    await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
    var row = await BookingMultiSlotSafety.Lock(db, id, ct);
    if (row == null || !BookingMultiSlotSafety.DeadlinePassed(row, now))
      return (0, 0, false);
    var resolved = 0;
    if (row.PayStartedAt != null && row.FenceResolvedAt == null)
    {
      row.FenceResolvedAt = now.UtcDateTime;
      resolved = 1;
    }
    var reconciled = await db
      .BookingAttemptEvidence.Where(e => e.BookingId == id && e.Unreconciled)
      .ExecuteUpdateAsync(s => s.SetProperty(e => e.Unreconciled, false), ct);
    await db.SaveChangesAsync(ct);
    var pin = await BookingMultiSlotSafety.RecomputePin(db, row, ct);
    await db.SaveChangesAsync(ct);
    await tx.CommitAsync(ct);
    return (resolved, reconciled, pin);
  }

  // erasure retention: an erased row keeps its PassportKey only while protected (latest requested departure not
  // passed, or a fence / stale proof unresolved)
  private async Task<int> ClearEndedKeys(DateTimeOffset now, CancellationToken ct)
  {
    var candidates = await db
      .Bookings.Where(x =>
        x.PassportKey != null
        && x.Passenger.PassportNumber == ""
        && !(x.PayStartedAt != null && x.FenceResolvedAt == null && x.BookingNo == null)
        && !db.BookingAttemptEvidence.Any(e => e.BookingId == x.Id && e.Unreconciled)
      )
      .Select(x => new { x.Id, x.Date, Deadline = x.LastSlotTime ?? x.Time })
      .ToListAsync(ct);
    var ids = candidates.Where(c => Passed(c.Date, c.Deadline, now)).Select(c => c.Id).ToArray();
    if (ids.Length == 0)
      return 0;
    return await db
      .Bookings.Where(x =>
        ids.Contains(x.Id)
        && x.Passenger.PassportNumber == ""
        && !(x.PayStartedAt != null && x.FenceResolvedAt == null && x.BookingNo == null)
      )
      .ExecuteUpdateAsync(s => s.SetProperty(x => x.PassportKey, (byte[]?)null), ct);
  }
}
