using System.Linq.Expressions;
using System.Transactions;
using App.Error.V1;
using App.StartUp.Database;
using CSharp_Result;
using Domain.Booking;
using Domain.Exceptions;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace App.Modules.Bookings.Data;

// The database safety foundation of multi-slot booking (multi-slot plan §4.3, §4.4, §7.1): the ONE lock order every
// claim takes, the claim guard, the party pin and KTMB ticket ownership. Static helpers over the caller's
// MainDbContext so every repository / card transaction path shares exactly the same rules.
//
// Rules for callers:
//  - Lock, CheckClaim, StartBuying, RecomputePin run inside ONE open READ COMMITTED transaction (ambient
//    TransactionScope or an EF transaction). Lock refuses anything else (a RepeatableRead snapshot taken before the
//    lock wait would decide on stale rows).
//  - Call Lock BEFORE mutating the booking: it reloads the row (pending in-memory changes of it are discarded).
//  - Helpers never write to Redis. Feature writes stage a CDC outbox row in this
//    same transaction; the background publisher delivers it after commit.
//  - StartBuying and RecomputePin only change tracked entities; the caller's SaveChanges persists them. OwnTicket
//    saves itself (its row must exist before any capture).
public static class BookingMultiSlotSafety
{
  public const string GuardLockKey = "multi-slot:passport-guard";

  // a multi-slot or party booking ("feature row"); the EF twin of BookingMapper.IsFeatureRow
  public static readonly Expression<Func<BookingData, bool>> IsFeatureRow = x => x.SlotOptions != null || x.PartyId != null;

  public static bool IsFeature(BookingData b) => b.IsFeatureRow();

  // the latest REQUESTED departure time (immutable, never the party pin)
  public static TimeOnly DeadlineTime(BookingData b) => b.LastSlotTime ?? b.Time;

  // the immutable requested times: SlotOptions, else Time (a party-only row never rewrites Time to another value
  // than its single requested time or the pin, which equals it)
  public static IReadOnlyList<TimeOnly> RequestedTimes(BookingData b) =>
    b.SlotOptions is { Length: > 0 } s ? s : [b.Time];

  public static bool DeadlinePassed(BookingData b, DateTimeOffset now) =>
    BookingPurchaseTiming.DepartureUtc(b.Date, DeadlineTime(b)) <= now.UtcDateTime;

  // a fence that may still hide a ticket: pay started on a row that never got a booking number, not yet resolved
  public static bool UnresolvedFence(BookingData b) =>
    b.PayStartedAt != null && b.FenceResolvedAt == null && b.BookingNo == null;

  public static string PassportLockKey(byte[] key, DateOnly date, int direction) =>
    FormattableString.Invariant($"booking-passport:{Convert.ToHexString(key)}:{date:yyyy-MM-dd}:{direction}");

  // the date + direction coordination lock: keyed claims share it, an un-keyed claim takes it exclusively, so an
  // un-keyed claimant (it cannot take a passport lock) is serialized with every keyed claim of that train day
  public static string DayLockKey(DateOnly date, int direction) =>
    FormattableString.Invariant($"booking-passport-day:{date:yyyy-MM-dd}:{direction}");

  public static string TicketLockKey(string bookingNo, string ticketNo) =>
    FormattableString.Invariant($"ktmb-ticket:{bookingNo.Length}:{bookingNo}:{ticketNo}");

  public static BookingSubmitException Refuse(string code, string message) => new(409, code, message);

  // ---------------------------------------------------------------- transactions

  private static bool InTransaction(MainDbContext db) =>
    Transaction.Current != null || db.Database.CurrentTransaction != null;

  public static async Task<bool> IsReadCommitted(MainDbContext db, CancellationToken ct = default)
  {
    var level = await db
      .Database.SqlQueryRaw<string>("SELECT current_setting('transaction_isolation') AS \"Value\"")
      .ToListAsync(ct);
    return level.FirstOrDefault() == "read committed";
  }

  private static async Task RequireReadCommitted(MainDbContext db, string what, CancellationToken ct = default)
  {
    if (!InTransaction(db))
      throw new InvalidOperationException($"{what} needs an open transaction (advisory locks are transaction-scoped)");
    if (!await IsReadCommitted(db, ct))
      throw new InvalidOperationException($"{what} needs a READ COMMITTED transaction");
  }

  private static Task AdvisoryLock(MainDbContext db, string key, CancellationToken ct = default) =>
    db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtextextended({0}, 0))", [key], ct);

  // ---------------------------------------------------------------- the passport guard

  // The shared guard lock + the guard read (feature admission and every claim). Takes the SHARED advisory lock on the
  // guard key for the rest of the transaction, so the admin toggle (EXCLUSIVE) can never straddle this transaction.
  // The read is fresh even inside a RepeatableRead transaction (it then runs on its own connection, committed rows).
  public static async Task<bool> LockGuard(MainDbContext db, CancellationToken ct = default) => (await LockGuardState(db, ct)).On;

  // the guard and the identity of the passport-key secret it was turned on with
  public sealed record GuardState(bool On, byte[]? KeyId)
  {
    public static GuardState Off { get; } = new(false, null);
  }

  public static async Task<GuardState> LockGuardState(MainDbContext db, CancellationToken ct = default)
  {
    if (!InTransaction(db))
      throw new InvalidOperationException("LockGuard needs an open transaction (advisory locks are transaction-scoped)");
    await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock_shared(hashtextextended({0}, 0))", [GuardLockKey], ct);
    return await IsReadCommitted(db, ct) ? await ReadGuardState(db, ct) : await CommittedGuard(db, ct);
  }

  // the guard as this transaction sees it (call under LockGuard / Lock)
  public static async Task<bool> ReadGuard(MainDbContext db) => (await ReadGuardState(db)).On;

  public static async Task<GuardState> ReadGuardState(MainDbContext db, CancellationToken ct = default) =>
    await db
      .MultiSlotSafety.AsNoTracking()
      .Where(x => x.Id == MultiSlotSafetyData.SingletonId)
      .Select(x => new GuardState(x.PassportGuard, x.PassportKeyId))
      .FirstOrDefaultAsync(ct) ?? GuardState.Off;

  // a booking key counts only with the guard on and when it was stamped with the guard's secret identity; anything
  // else (no key, another secret, an old secret) is treated as un-keyed: compared by passport, fail closed
  public static byte[]? EffectiveKey(byte[]? key, byte[]? keyId, GuardState guard) =>
    guard.On && key != null && keyId != null && guard.KeyId != null && keyId.AsSpan().SequenceEqual(guard.KeyId)
      ? key
      : null;

  public static byte[]? EffectiveKey(BookingData b, GuardState guard) => EffectiveKey(b.PassportKey, b.PassportKeyId, guard);

  // the EXCLUSIVE guard lock, for the admin toggle only
  public static async Task LockGuardExclusive(MainDbContext db)
  {
    await RequireReadCommitted(db, "LockGuardExclusive");
    await AdvisoryLock(db, GuardLockKey);
  }

  // the committed guard row, on a connection outside the ambient transaction
  private static async Task<GuardState> CommittedGuard(MainDbContext db, CancellationToken ct = default)
  {
    var connection = db.Database.GetConnectionString() ?? throw new InvalidOperationException("No connection string");
    using var outside = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
    await using var conn = new NpgsqlConnection(connection);
    await conn.OpenAsync(ct);
    await using var cmd = new NpgsqlCommand(
      "SELECT \"PassportGuard\", \"PassportKeyId\" FROM \"MultiSlotSafety\" WHERE \"Id\" = $1", conn);
    cmd.Parameters.Add(new NpgsqlParameter { Value = MultiSlotSafetyData.SingletonId });
    await using var r = await cmd.ExecuteReaderAsync(ct);
    if (!await r.ReadAsync(ct))
      return GuardState.Off;
    return new GuardState(r.GetBoolean(0), r.IsDBNull(1) ? null : (byte[])r.GetValue(1));
  }

  // ---------------------------------------------------------------- the one lock order

  // user row -> party row (FOR UPDATE) -> shared guard lock -> date+direction lock (guard on: shared when keyed,
  // exclusive when un-keyed) -> passport lock (guard on, row keyed) -> booking row (FOR UPDATE), then a fresh read of the booking (and its party). Every final ordinary / feature claim and every
  // transition of a feature row goes through here. Returns null when the booking does not exist.
  public static async Task<BookingData?> Lock(MainDbContext db, Guid bookingId, CancellationToken ct = default)
  {
    await RequireReadCommitted(db, "BookingMultiSlotSafety.Lock", ct);
    // UserId, PartyId, Date and Direction never change; PassportKey is re-checked after the row lock
    var head = await db
      .Bookings.AsNoTracking()
      .Where(x => x.Id == bookingId)
      .Select(x => new
      {
        x.UserId,
        x.PartyId,
        x.PassportKey,
        x.PassportKeyId,
        x.Date,
        x.Direction,
      })
      .FirstOrDefaultAsync(ct);
    if (head == null)
      return null;

    await db.Database.ExecuteSqlRawAsync("UPDATE \"Users\" SET \"Id\" = \"Id\" WHERE \"Id\" = {0}", [head.UserId], ct);
    if (head.PartyId != null)
      await db.Database.ExecuteSqlRawAsync(
        "SELECT 1 FROM \"BookingParties\" WHERE \"Id\" = {0} FOR UPDATE",
        [head.PartyId.Value], ct
      );
    var state = await LockGuardState(db, ct);
    var guard = state.On;
    var headKey = EffectiveKey(head.PassportKey, head.PassportKeyId, state);
    if (guard)
    {
      var day = DayLockKey(head.Date, head.Direction);
      if (headKey != null)
      {
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock_shared(hashtextextended({0}, 0))", [day], ct);
        await AdvisoryLock(db, PassportLockKey(headKey, head.Date, head.Direction), ct);
      }
      else
        await AdvisoryLock(db, day, ct);
    }
    await db.Database.ExecuteSqlRawAsync("SELECT 1 FROM \"Bookings\" WHERE \"Id\" = {0} FOR UPDATE", [bookingId], ct);

    var row = await Fresh(db, bookingId, ct);
    if (row == null)
      return null;
    // keyed by the backfill between the first read and the row lock: take its passport lock now (the exclusive day lock
    // already serializes it). Safe out of order: every holder of a passport lock took its own user row first and never
    // waits on another user's booking row.
    var rowKey = EffectiveKey(row, state);
    if (guard && rowKey != null && (headKey == null || !rowKey.SequenceEqual(headKey)))
      await AdvisoryLock(db, PassportLockKey(rowKey, row.Date, row.Direction), ct);
    return row;
  }

  // a fresh read of a booking and its party: a tracked instance is reloaded (same instance, current values)
  private static async Task<BookingData?> Fresh(MainDbContext db, Guid id, CancellationToken ct = default)
  {
    var tracked = db.ChangeTracker.Entries<BookingData>().FirstOrDefault(e => e.Entity.Id == id);
    BookingData? row;
    if (tracked != null)
    {
      await tracked.ReloadAsync(ct);
      row = tracked.State == EntityState.Detached ? null : tracked.Entity;
    }
    else
      row = await db.Bookings.FirstOrDefaultAsync(x => x.Id == id, ct);
    if (row?.PartyId != null)
      row.Party = await FreshParty(db, row.PartyId.Value, ct);
    return row;
  }

  private static async Task<BookingPartyData?> FreshParty(MainDbContext db, Guid partyId, CancellationToken ct = default)
  {
    var tracked = db.ChangeTracker.Entries<BookingPartyData>().FirstOrDefault(e => e.Entity.Id == partyId);
    if (tracked == null)
      return await db.BookingParties.FirstOrDefaultAsync(x => x.Id == partyId, ct);
    await tracked.ReloadAsync(ct);
    return tracked.State == EntityState.Detached ? null : tracked.Entity;
  }

  private static async Task<BookingPartyData?> PartyOf(MainDbContext db, BookingData row, CancellationToken ct = default) =>
    row.PartyId == null ? null : (row.Party ??= await db.BookingParties.FirstOrDefaultAsync(x => x.Id == row.PartyId, ct));

  // ---------------------------------------------------------------- the claim guard

  private static readonly byte[] InFlight =
  [
    (byte)BookStatus.Buying,
    (byte)BookStatus.Recovering,
    (byte)BookStatus.RequireManualIntervention,
  ];

  // The final Pending -> Buying check, under Lock. Ordinary rows keep today's generic refusal; feature rows answer the
  // hand-off codes tin understands. Then the cross-account passport guard (only when either side is a feature row).
  public static async Task<Result<Unit>> CheckClaim(MainDbContext db, BookingData row, TimeOnly? time, DateTimeOffset now)
  {
    var status = (BookStatus)row.Status;
    var feature = row.IsFeatureRow();
    if (!feature)
    {
      if (status != BookStatus.Pending || row.BookingNo != null || (time != null && time != row.Time))
        return new InvalidBookingOperationException(
          "Buying requires an uncaptured booking in 'Pending' Status",
          status,
          BookingOperations.Buy
        );
    }
    else
    {
      if (status != BookStatus.Pending || row.BookingNo != null)
        return Refuse("booking_not_pending", "The booking is no longer waiting for a seat");
      if (time is not { } t)
        return Refuse("slot_required", "A multi-slot or party booking needs the seat's time");
      var pin = (await PartyOf(db, row))?.PinnedTime;
      if (pin != null && pin != t)
        return Refuse("party_pinned", "The party is pinned to another train");
      if (!BookingSlotRules.EffectiveOptions(row.Time, row.SlotOptions, pin).Contains(t))
        return Refuse("slot_not_acceptable", "The booking does not accept this time");
      if (!BookingSlotRules.IsOpen(row.Date, t, now))
        return Refuse("slot_not_acceptable", "This time is past its closing cutoff");
    }

    return await CheckPassengerProtection(db, row, now);
  }

  // The passenger half of the claim check, with NO status requirement, under Lock: CheckClaim uses it for the claim,
  // and the pay grant re-checks it right before granting (a stale proof or another claim may have committed between
  // the claim and the grant). Refuses 409 passenger_busy when:
  //  - feature row: the guard is off, the row's key does not count (none / another secret), it has its own
  //    unreconciled proof, or its party has unreconciled proof on another train than the pin (or on several trains);
  //  - any row: another booking of the same passenger (any account, same date and direction, overlapping requested
  //    times, either side a feature row) may hold or be buying a ticket.
  public static async Task<Result<Unit>> CheckPassengerProtection(MainDbContext db, BookingData row, DateTimeOffset now)
  {
    var feature = row.IsFeatureRow();
    var state = await ReadGuardState(db);
    if (!state.On)
      // no feature row can be claimed while the guard is off (feature rows exist only after it was turned on, and it
      // turns off only once they all drained); ordinary claims are today's behaviour
      return feature ? Refuse("passenger_busy", "The passenger guard is off") : new Unit();
    var key = EffectiveKey(row, state);
    if (feature && key == null)
      return Refuse("passenger_busy", "The passenger cannot be checked");
    if (feature)
    {
      // this booking's own unreconciled stale proof: a ticket of an older attempt may exist, so it is never re-bought
      // until the sweep reconciles it after the latest requested departure
      if (await db.BookingAttemptEvidence.AsNoTracking().AnyAsync(e => e.BookingId == row.Id && e.Unreconciled))
        return Refuse("passenger_busy", "The booking has unreconciled proof of an earlier attempt");
      if (row.PartyId != null)
      {
        var pin = (await PartyOf(db, row))?.PinnedTime;
        var trains = await db
          .BookingAttemptEvidence.AsNoTracking()
          .Where(e => e.Unreconciled && db.Bookings.Any(b => b.Id == e.BookingId && b.PartyId == row.PartyId))
          .Select(e => e.Train)
          .Distinct()
          .ToListAsync();
        if (trains.Count > 1 || (trains.Count == 1 && trains[0] != pin))
          return Refuse("passenger_busy", "The party has unreconciled proof on another train");
      }
    }

    var busy = await Busy(db, row, key, state, now);
    return busy ? Refuse("passenger_busy", "The passenger has another purchase in progress") : new Unit();
  }

  private sealed record Candidate(
    Guid Id,
    byte Status,
    DateOnly Date,
    TimeOnly Time,
    TimeOnly[]? SlotOptions,
    TimeOnly? LastSlotTime,
    Guid? PartyId,
    string? BookingNo,
    DateTime? LastBuyingAt,
    DateTime? PayStartedAt,
    DateTime? FenceResolvedAt,
    byte[]? PassportKey,
    byte[]? PassportKeyId,
    string PassportNumber
  )
  {
    public bool Feature => this.SlotOptions != null || this.PartyId != null;
    public IReadOnlyList<TimeOnly> Requested => this.SlotOptions is { Length: > 0 } s ? s : [this.Time];
    public TimeOnly Deadline => this.LastSlotTime ?? this.Time;
  }

  // any OTHER booking of this passenger (any account), same date and direction, that may hold or be buying a ticket
  // on a time the claim's request overlaps
  private static async Task<bool> Busy(MainDbContext db, BookingData row, byte[]? key, GuardState state, DateTimeOffset now)
  {
    var active = state.KeyId;
    var candidates = await db
      .Bookings.AsNoTracking()
      .Where(x =>
        x.Date == row.Date
        && x.Direction == row.Direction
        && x.Id != row.Id
        // an un-keyed claimant compares every row of the train day by passport (it holds the exclusive day lock)
        // (and every row whose key does not count: another / no secret identity)
        && (key == null || x.PassportKey == null || x.PassportKeyId == null || x.PassportKeyId != active || x.PassportKey == key)
      )
      .Select(x => new Candidate(
        x.Id,
        x.Status,
        x.Date,
        x.Time,
        x.SlotOptions,
        x.LastSlotTime,
        x.PartyId,
        x.BookingNo,
        x.LastBuyingAt,
        x.PayStartedAt,
        x.FenceResolvedAt,
        x.PassportKey,
        x.PassportKeyId,
        x.Passenger.PassportNumber
      ))
      .ToListAsync();
    if (candidates.Count == 0)
      return false;

    var feature = row.IsFeatureRow();
    var mine = string.IsNullOrWhiteSpace(row.Passenger?.PassportNumber) ? null : PassportKeyer.Normalize(row.Passenger.PassportNumber);
    bool Passed(DateOnly d, TimeOnly t) => BookingPurchaseTiming.DepartureUtc(d, t) <= now.UtcDateTime;

    // erased before the backfill (blank passport, no key) and still protected: unkeyable, so a feature claim on this
    // date + direction fails closed until it departs
    byte[]? KeyOf(Candidate c) => EffectiveKey(c.PassportKey, c.PassportKeyId, state);
    if (feature && candidates.Any(c => KeyOf(c) == null && string.IsNullOrWhiteSpace(c.PassportNumber) && !Passed(c.Date, c.Deadline)))
      return true;

    // same passenger: equal keys when both are keyed; otherwise the normalized passports. When either side is erased
    // (blank) it cannot be compared, so it counts as the same passenger: only a pair involving a feature row is ever
    // refused below, so this fails closed without touching ordinary vs ordinary.
    bool Same(Candidate c) =>
      key != null && KeyOf(c) is { } theirs
        ? theirs.SequenceEqual(key)
        : mine == null || string.IsNullOrWhiteSpace(c.PassportNumber) || PassportKeyer.Normalize(c.PassportNumber) == mine;

    var same = candidates
      .Where(Same)
      .Where(c => feature || c.Feature) // ordinary vs ordinary: the guard never refuses (today's behaviour)
      .Where(c => c.Requested.Intersect(RequestedTimes(row)).Any())
      .ToList();
    if (same.Count == 0)
      return false;

    var ids = same.Select(c => c.Id).ToArray();
    var confirmed = (await db
      .BookingCancellations.AsNoTracking()
      .Where(c => ids.Contains(c.Id) && c.ConfirmedAt != null)
      .Select(c => c.Id)
      .ToListAsync()).ToHashSet();
    var unreconciled = (await db
      .BookingAttemptEvidence.AsNoTracking()
      .Where(e => ids.Contains(e.BookingId) && e.Unreconciled)
      .Select(e => e.BookingId)
      .Distinct()
      .ToListAsync()).ToHashSet();

    return same.Any(c =>
      InFlight.Contains(c.Status)
      || c.Status == (byte)BookStatus.Completed
      // a termination is only proof once KTMB confirmed the cancellation (a wallet one never has a row: it counts
      // until its departure passes)
      || (c.Status == (byte)BookStatus.Terminated && !confirmed.Contains(c.Id)
        && !Passed(c.Date, c.Feature ? c.Deadline : c.Time))
      || (c.PayStartedAt != null && c.FenceResolvedAt == null && c.BookingNo == null)
      || unreconciled.Contains(c.Id)
      // an ordinary row has no fence: once it ever entered Buying without a booking number, a Pay may still be in
      // flight until its departure passes (any status, incl. recycled Pending and ended rows)
      || (!c.Feature && c.BookingNo == null && c.LastBuyingAt != null && !Passed(c.Date, c.Time))
    );
  }

  // ---------------------------------------------------------------- buying and the party pin

  // Feature rows only, under Lock, in the transaction that writes Pending -> Buying: Time = the attempt time, a new
  // BuyAttemptId, a clean fence, and the party pin when the party is not pinned yet. The caller writes the status.
  // Returns true when the party pin changed; its invalidation commits with the write. Ordinary rows: no-op, false.
  public static async Task<bool> StartBuying(MainDbContext db, BookingData row, TimeOnly? time, Guid attemptId)
  {
    if (!row.IsFeatureRow())
      return false;
    if (time is { } t)
      row.Time = t;
    row.BuyAttemptId = attemptId;
    row.PayStartedAt = null;
    row.PayToken = null;
    BookingCdcOutbox.Enqueue(db, row.Id, "update");
    var party = await PartyOf(db, row);
    if (party == null || party.PinnedTime != null)
      return false;
    party.PinnedTime = row.Time;
    party.PinnedByBookingId = row.Id;
    BookingCdcOutbox.Enqueue(db, row.Id, "pin");
    return true;
  }

  private static bool HoldsPin(BookingData m, ISet<Guid> confirmed, ISet<Guid> unreconciled) =>
    (BookStatus)m.Status
      is BookStatus.Buying
        or BookStatus.Recovering
        or BookStatus.RequireManualIntervention
        or BookStatus.Completed
    || ((BookStatus)m.Status == BookStatus.Terminated && !confirmed.Contains(m.Id))
    || unreconciled.Contains(m.Id)
    || UnresolvedFence(m);

  // After every transition of any party member (and on ktmb-cancellation-confirmed), same transaction, under Lock:
  // the pin stays while ANY member may hold a seat on it (Buying, Recovering, RMI, Completed, Terminated without a
  // confirmed cancellation, unreconciled stale proof, unresolved fence); otherwise it is lifted. Reads the members'
  // tracked (possibly unsaved) state. Returns true when PinnedTime changed and stages its durable invalidation.
  public static async Task<bool> RecomputePin(MainDbContext db, BookingData row, CancellationToken ct = default)
  {
    var party = await PartyOf(db, row, ct);
    if (party == null)
      return false;
    // fresh committed state of the other members (we hold the party row lock, so it cannot change under us); a member
    // this unit of work changed but has not saved yet (the transition row) counts with its in-memory state. An
    // unchanged tracked instance may be stale (read before another transaction moved it), so it is never trusted.
    var fresh = await db.Bookings.AsNoTracking().Where(x => x.PartyId == party.Id).ToListAsync(ct);
    var members = fresh
      .Select(m =>
      {
        if (m.Id == row.Id)
          return row;
        var tracked = db.ChangeTracker.Entries<BookingData>().FirstOrDefault(e => e.Entity.Id == m.Id);
        return tracked is { State: EntityState.Modified or EntityState.Added } ? tracked.Entity : m;
      })
      .ToList();
    if (!members.Contains(row))
      members.Add(row);
    var ids = members.Select(m => m.Id).ToArray();
    var confirmed = (await db
      .BookingCancellations.Where(c => ids.Contains(c.Id) && c.ConfirmedAt != null)
      .Select(c => c.Id)
      .ToListAsync(ct)).ToHashSet();
    var proofs = (await db
      .BookingAttemptEvidence.AsNoTracking()
      .Where(e => ids.Contains(e.BookingId) && e.Unreconciled)
      .Select(e => new { e.Id, e.BookingId, e.Train, e.CreatedAt })
      .ToListAsync(ct))
      .Select(e => (e.Id, e.BookingId, e.Train, e.CreatedAt))
      .ToList();
    // evidence added in this unit of work but not saved yet counts too
    foreach (var e in db.BookingAttemptEvidence.Local.Where(e => e.Unreconciled && ids.Contains(e.BookingId)))
      if (proofs.All(x => x.Id != e.Id))
        proofs.Add((e.Id, e.BookingId, e.Train, e.CreatedAt));
    var unreconciled = proofs.Select(e => e.BookingId).ToHashSet();

    var holders = members.Where(m => HoldsPin(m, confirmed, unreconciled)).ToList();
    if (holders.Count == 0)
    {
      if (party.PinnedTime == null && party.PinnedByBookingId == null)
        return false;
      var changed = party.PinnedTime != null;
      party.PinnedTime = null;
      party.PinnedByBookingId = null;
      if (changed) BookingCdcOutbox.Enqueue(db, row.Id, "pin");
      return changed;
    }

    // a member holds the seat by its status / fence (its Time is the train), or only by stale proof (the proof's train
    // is the train: its Time may since have moved to a later attempt)
    var seated = members.Where(m => HoldsPin(m, confirmed, new HashSet<Guid>())).ToList();
    var pinner =
      holders.FirstOrDefault(m => m.Id == party.PinnedByBookingId)
      ?? seated.OrderBy(m => m.LastBuyingAt ?? DateTime.MaxValue).ThenBy(m => m.Id).FirstOrDefault()
      ?? holders.OrderBy(m => m.Id).First();
    party.PinnedByBookingId = pinner.Id;
    if (party.PinnedTime != null)
      return false;
    party.PinnedTime = seated.Contains(pinner)
      ? pinner.Time
      // proof only: the earliest stale proof's train (claims and grants refuse while proofs disagree with the pin)
      : proofs.OrderBy(e => e.CreatedAt).ThenBy(e => e.Id).First().Train;
    BookingCdcOutbox.Enqueue(db, row.Id, "pin");
    return true;
  }

  // ---------------------------------------------------------------- KTMB ticket ownership

  // Every write of KTMB identifiers (completion, verified evidence, AttachTicket on a Completed row) calls this in
  // the same transaction, BEFORE any capture. Ticket-key advisory lock, then: the same owner coexists (evidence and
  // completion); a feature row on either side refuses any other owner (409 ticket_owned, incl. an ambiguous one);
  // ordinary vs ordinary is recorded with Ambiguous = true and never refused (today's behaviour). Saves itself.
  public static async Task<Result<Unit>> OwnTicket(
    MainDbContext db,
    BookingData row,
    string? bookingNo,
    string? ticketNo,
    Guid? attemptId
  )
  {
    if (string.IsNullOrWhiteSpace(bookingNo) || string.IsNullOrWhiteSpace(ticketNo))
      return new Unit();
    if (!InTransaction(db))
      throw new InvalidOperationException("OwnTicket needs an open transaction (the ownership row commits with the write)");
    var bn = KtmbTicketIdentifier.Normalize(bookingNo);
    var tn = KtmbTicketIdentifier.Normalize(ticketNo);
    await AdvisoryLock(db, TicketLockKey(bn, tn));

    // committed owners: in a RepeatableRead transaction the snapshot predates the lock wait, so read outside it
    List<(Guid Id, Guid BookingId, bool Feature)> owners;
    if (await IsReadCommitted(db))
      owners = (await db
        .KtmbTickets.AsNoTracking()
        .Where(t => t.BookingNumber == bn && t.TicketNumber == tn)
        .Join(db.Bookings, t => t.BookingId, b => b.Id, (t, b) => new { t.Id, t.BookingId, Feature = b.SlotOptions != null || b.PartyId != null })
        .ToListAsync())
        .Select(o => (o.Id, o.BookingId, o.Feature))
        .ToList();
    else
      owners = await CommittedOwners(db, bn, tn);
    foreach (var local in db.KtmbTickets.Local.Where(t => t.BookingNumber == bn && t.TicketNumber == tn))
      if (owners.All(o => o.Id != local.Id))
        owners.Add((local.Id, local.BookingId, local.BookingId == row.Id && row.IsFeatureRow()));

    // other owners first: a feature row on either side refuses ANY other owner, even when this booking already holds
    // a (pre-existing, ambiguous) ownership row of the same ticket
    var others = owners.Where(o => o.BookingId != row.Id).ToList();
    if (others.Count > 0 && (row.IsFeatureRow() || others.Any(o => o.Feature)))
      return Refuse("ticket_owned", "This KTMB ticket already belongs to another booking");

    var self = owners.Where(o => o.BookingId == row.Id).ToList();
    if (self.Count > 0)
    {
      if (attemptId != null)
      {
        var own = await db.KtmbTickets.FirstOrDefaultAsync(t => t.Id == self[0].Id);
        if (own is { AttemptId: null })
        {
          own.AttemptId = attemptId;
          await db.SaveChangesAsync();
        }
      }
      return new Unit();
    }

    var ambiguous = others.Count > 0;
    if (ambiguous)
    {
      var ids = others.Select(o => o.Id).ToArray();
      await db
        .KtmbTickets.Where(t => ids.Contains(t.Id) && !t.Ambiguous)
        .ExecuteUpdateAsync(s => s.SetProperty(t => t.Ambiguous, true));
    }
    db.KtmbTickets.Add(new KtmbTicketData
    {
      Id = Guid.NewGuid(),
      BookingNumber = bn,
      TicketNumber = tn,
      BookingId = row.Id,
      AttemptId = attemptId,
      Ambiguous = ambiguous,
      CreatedAt = DateTime.UtcNow,
    });
    await db.SaveChangesAsync();
    return new Unit();
  }

  private static async Task<List<(Guid Id, Guid BookingId, bool Feature)>> CommittedOwners(MainDbContext db, string bn, string tn)
  {
    var connection = db.Database.GetConnectionString() ?? throw new InvalidOperationException("No connection string");
    using var outside = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
    await using var conn = new NpgsqlConnection(connection);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(
      "SELECT t.\"Id\", t.\"BookingId\", (b.\"SlotOptions\" IS NOT NULL OR b.\"PartyId\" IS NOT NULL) "
        + "FROM \"KtmbTickets\" t JOIN \"Bookings\" b ON b.\"Id\" = t.\"BookingId\" "
        + "WHERE t.\"BookingNumber\" = $1 AND t.\"TicketNumber\" = $2",
      conn
    );
    cmd.Parameters.Add(new NpgsqlParameter { Value = bn });
    cmd.Parameters.Add(new NpgsqlParameter { Value = tn });
    var list = new List<(Guid, Guid, bool)>();
    await using var r = await cmd.ExecuteReaderAsync();
    while (await r.ReadAsync())
      list.Add((r.GetGuid(0), r.GetGuid(1), r.GetBoolean(2)));
    return list;
  }
}
