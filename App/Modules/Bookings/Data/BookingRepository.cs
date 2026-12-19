using System.Data;
using System.Linq.Expressions;
using App.Error.V1;
using App.Modules.Timings.Data;
using App.StartUp.Database;
using App.Utility;
using CSharp_Result;
using Domain.Booking;
using Domain.Timings;
using EntityFramework.Exceptions.Common;
using Microsoft.EntityFrameworkCore;
using Npgsql.EntityFrameworkCore.PostgreSQL;

namespace App.Modules.Bookings.Data;

public partial class BookingRepository(
  MainDbContext db,
  ILogger<BookingRepository> logger,
  IBookingCdcRepository cdc,
  IPassportKeyer? keyer = null,
  TimeProvider? safetyClock = null
) : IBookingRepository
{
  // shared by Search and SearchCount so the count always agrees with the page
  private static IQueryable<BookingData> ApplyFilters(
    IQueryable<BookingData> query,
    BookingSearch search
  )
  {
    if (!string.IsNullOrWhiteSpace(search.UserId))
      query = query.Where(x => x.UserId == search.UserId);

    if (search.Date != null)
      query = query.Where(x => x.Date == search.Date);

    if (search.Time != null)
      query = query.Where(x => x.Time == search.Time);

    if (search.Status != null)
      query = query.Where(x => x.Status == (byte)search.Status);

    if (search.Direction != null)
    {
      var d = search.Direction?.ToData();
      query = query.Where(x => x.Direction == d);
    }

    if (!string.IsNullOrWhiteSpace(search.PassportNumber))
      query = query.Where(x => x.Passenger.PassportNumber == search.PassportNumber);

    if (!string.IsNullOrWhiteSpace(search.PassengerName))
    {
      // fuzzy = case-insensitive contains; escape ILIKE wildcards so a
      // literal % or _ in the input cannot widen the match
      var pattern =
        "%"
        + search
          .PassengerName.Replace(@"\", @"\\")
          .Replace("%", @"\%")
          .Replace("_", @"\_")
        + "%";
      query = query.Where(x => EF.Functions.ILike(x.Passenger.FullName, pattern, @"\"));
    }

    if (search.BuyingBefore != null)
      query = query.Where(x => x.LastBuyingAt != null && x.LastBuyingAt < search.BuyingBefore.Value.UtcDateTime);

    // ticket-repair worklist: Completed bookings that carry no ticket file
    // reference. DB-level only — storage is deliberately never probed here
    if (search.MissingTicket == true)
      query = query.Where(x =>
        x.Status == (byte)BookStatus.Completed
        && x.Ticket == null
        // an erased account's bookings are never repair work: no new PDF may be attached to them
        && !x.User.WipedAt.HasValue
      );

    if (search.Recycled == true)
      query = query.Where(x => x.FirstRecoveringAt != null);

    // multi-slot bookings (a list of accepted times); false = only single-time rows
    if (search.MultiSlot == true)
      query = query.Where(x => x.SlotOptions != null);
    else if (search.MultiSlot == false)
      query = query.Where(x => x.SlotOptions == null);

    if (search.PartyId != null)
    {
      var party = search.PartyId.Value;
      query = query.Where(x => x.PartyId == party);
    }

    return query;
  }

  private static bool HasPassengerFilter(BookingSearch s) =>
    !string.IsNullOrWhiteSpace(s.PassportNumber) || !string.IsNullOrWhiteSpace(s.PassengerName);

  public async Task<Result<IEnumerable<BookingPrincipal>>> Search(BookingSearch search)
  {
    try
    {
      // ids and shape only: the name / passport filters are personal data
      logger.LogInformation("Searching for Booking (user {UserId}, status {Status}, passenger filter: {HasPassengerFilter})", search.UserId, search.Status, HasPassengerFilter(search));
      var query = ApplyFilters(db.Bookings.AsQueryable(), search);

      // Id tiebreaker everywhere: Skip/Take pagination needs a stable total
      // order, and none of the sort keys are unique
      var sorted = search.Sort switch
      {
        BookingSort.Timing => query.OrderBy(x => x.Date).ThenBy(x => x.Time).ThenBy(x => x.Id),
        BookingSort.PassengerName => query
          .OrderBy(x => x.Passenger.FullName)
          .ThenBy(x => x.Id),
        BookingSort.PassportNumber => query
          .OrderBy(x => x.Passenger.PassportNumber)
          .ThenBy(x => x.Id),
        // purchase instant, newest first
        BookingSort.BuyTime => query.OrderByDescending(x => x.CreatedAt).ThenBy(x => x.Id),
        // fulfilment instant, newest first; unfulfilled (null) bookings last
        BookingSort.FulfilTime => query
          .OrderBy(x => x.CompletedAt == null)
          .ThenByDescending(x => x.CompletedAt)
          .ThenBy(x => x.Id),
        _ => query.OrderByDescending(x => x.Date).ThenBy(x => x.Id),
      };

      var result = await sorted.Skip(search.Skip).Take(search.Limit).ToArrayAsync();
      await this.LoadParties(result);

      return result.Select(x => x.ToPrincipal()).ToResult();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed search for Booking (user {UserId}, passenger filter: {HasPassengerFilter})", search.UserId, HasPassengerFilter(search));
      return e;
    }
  }

  public async Task<Result<int>> SearchCount(BookingSearch search)
  {
    try
    {
      return await ApplyFilters(db.Bookings.AsQueryable(), search).CountAsync();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed counting Bookings (user {UserId}, passenger filter: {HasPassengerFilter})", search.UserId, HasPassengerFilter(search));
      return e;
    }
  }

  // statuses still waiting for the buyer form the timeslot's queue,
  // processed priority-first, then oldest-first
  private static bool IsQueued(byte status) =>
    status
      is (byte)BookStatus.Pending
        or (byte)BookStatus.Buying
        or (byte)BookStatus.Recovering;

  public async Task<Result<BookingQueuePosition?>> QueuePosition(string? userId, Guid id)
  {
    try
    {
      var b = await db
        .Bookings.Where(x => x.Id == id && (userId == null || x.UserId == userId))
        .FirstOrDefaultAsync();
      if (b == null)
        return (BookingQueuePosition?)null;

      if (!IsQueued(b.Status))
        return new BookingQueuePosition
        {
          Status = (BookStatus)b.Status,
          Position = null,
          Total = null,
          PriorityTotal = null,
          NormalTotal = null,
        };

      await this.LoadParties([b]);
      var feature = b.SlotOptions != null || b.PartyId != null;

      // the buyer works priority-first (earliest boost wins), then
      // oldest-first (Id as the deterministic tiebreak) — the predicate must
      // mirror Reserve()'s ordering exactly or the shown position lies
      var aheadOf = BookingQueue.AheadOf(b);
      async Task<(int Position, int Total, int Priority)> Place(TimeOnly t)
      {
        // everything that ACCEPTS this time competes for its seat (ordinary bookings reduce to Time = t)
        var slot = db.Bookings.Where(x =>
          x.Date == b.Date
          && x.Direction == b.Direction
          && (
            x.Status == (byte)BookStatus.Pending
            || x.Status == (byte)BookStatus.Buying
            || x.Status == (byte)BookStatus.Recovering
          )
        ).Where(BookingAccepts.Accepts(t));
        var ahead = await slot.Where(aheadOf).CountAsync();
        var total = await slot.CountAsync();
        var priority = await slot.CountAsync(x => x.Priority);
        return (ahead + 1, total, priority);
      }

      var options = BookingSlotRules.EffectiveOptions(b.Time, b.SlotOptions, b.Party?.PinnedTime);
      var slots = new List<BookingQueueSlot>();
      (int Position, int Total, int Priority) main = default;
      for (var i = 0; i < options.Count; i++)
      {
        var p = await Place(options[i]);
        if (i == 0)
          main = p;
        if (feature)
          slots.Add(new BookingQueueSlot { Time = options[i], Position = p.Position, Total = p.Total });
      }

      return new BookingQueuePosition
      {
        Status = (BookStatus)b.Status,
        Position = main.Position,
        Total = main.Total,
        PriorityTotal = main.Priority,
        NormalTotal = main.Total - main.Priority,
        Slots = feature ? slots : null,
      };
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to compute queue position for Booking '{Id}'", id);
      return e;
    }
  }

  // refresh-on-read state for the booking_stats materialized view: one
  // timestamp per pod; staleness is checked in-process so most reads cost
  // nothing extra
  private static DateTime statsRefreshedAtUtc = DateTime.MinValue;

  private static readonly TimeSpan StatsMaxStaleness = TimeSpan.FromMinutes(5);

  // Refresh booking_stats when this pod last saw a refresh > 5 minutes ago.
  // pg_try_advisory_lock makes concurrent pods/requests skip instead of
  // stampeding, and any failure falls through to reading the (possibly
  // slightly stale) view — a refresh must never block reads. REFRESH
  // CONCURRENTLY cannot run inside a transaction, so this uses a raw command
  // and is skipped when an ambient transaction exists (the stats read path
  // never starts one).
  private async Task RefreshStatsViewIfStale()
  {
    if (DateTime.UtcNow - statsRefreshedAtUtc < StatsMaxStaleness)
      return;
    // writes use ambient TransactionScope (TransactionManager), which never
    // surfaces on CurrentTransaction — check both so REFRESH CONCURRENTLY
    // can never be dragged into a transaction
    if (
      db.Database.CurrentTransaction != null
      || global::System.Transactions.Transaction.Current != null
    )
      return;

    try
    {
      var conn = db.Database.GetDbConnection();
      if (conn.State != ConnectionState.Open)
        await conn.OpenAsync();

      await using (var tryLock = conn.CreateCommand())
      {
        tryLock.CommandText =
          "SELECT pg_try_advisory_lock(hashtext('booking_stats_refresh'))";
        if (await tryLock.ExecuteScalarAsync() is not true)
          return; // someone else is refreshing; read the current view
      }

      try
      {
        await using var refresh = conn.CreateCommand();
        refresh.CommandText =
          $"REFRESH MATERIALIZED VIEW CONCURRENTLY {BookingStatsView.Name}";
        await refresh.ExecuteNonQueryAsync();
        statsRefreshedAtUtc = DateTime.UtcNow;
      }
      finally
      {
        await using var unlock = conn.CreateCommand();
        unlock.CommandText = "SELECT pg_advisory_unlock(hashtext('booking_stats_refresh'))";
        await unlock.ExecuteNonQueryAsync();
      }
    }
    catch (Exception e)
    {
      logger.LogWarning(e, "Failed to refresh {View}; serving stale stats", BookingStatsView.Name);
    }
  }

  public async Task<Result<IEnumerable<BookingStatRow>>> Stats(BookingStatsQuery statsQuery)
  {
    try
    {
      // Managed Postgres occasionally terminates established connections
      // during a handoff (57P01). A stats read is side-effect free, so retry it
      // on a fresh connection instead of turning that brief event into a 500.
      // Keep this local rather than enabling global EF retries: write paths use
      // ambient TransactionScope transactions and need different semantics.
      var retry = new NpgsqlRetryingExecutionStrategy(
        db,
        // one initial attempt plus two retries
        maxRetryCount: 2,
        maxRetryDelay: TimeSpan.FromSeconds(1),
        errorCodesToAdd: ["57P01", "57P02", "57P03"]
      );

      var rows = await retry.ExecuteAsync(async () =>
      {
        await RefreshStatsViewIfStale();

        var query = db.BookingStats.AsQueryable();
        if (statsQuery.After != null)
          query = query.Where(x => x.Date >= statsQuery.After);
        if (statsQuery.Before != null)
          query = query.Where(x => x.Date <= statsQuery.Before);

        // the view's grain keeps the travel date (for the range filter above);
        // the response aggregates it away, so re-group DB-side on everything
        // else and sum the precomputed counts
        return await query
          .GroupBy(x => new
          {
            x.DayOfWeek,
            x.Time,
            x.Direction,
            x.Priority,
            x.LeadBucket,
            x.DemandBucket,
            x.DeliveryBucket,
          })
          .Select(g => new
          {
            g.Key,
            Total = g.Sum(x => x.Total),
            Completed = g.Sum(x => x.Completed),
            Refunded = g.Sum(x => x.Refunded),
            Cancelled = g.Sum(x => x.Cancelled),
            Terminated = g.Sum(x => x.Terminated),
            Other = g.Sum(x => x.Other),
          })
          .ToArrayAsync();
      });

      return rows
        .Select(x => new BookingStatRow
        {
          DayOfWeek = (DayOfWeek)x.Key.DayOfWeek,
          Time = x.Key.Time,
          Direction = x.Key.Direction.ToTrainDirection(),
          Priority = x.Key.Priority,
          Bucket = x.Key.LeadBucket,
          DemandBucket = x.Key.DemandBucket,
          // '' is the view's NULL sentinel (keeps the unique index total)
          DeliveryBucket = x.Key.DeliveryBucket == "" ? null : x.Key.DeliveryBucket,
          Total = x.Total,
          Completed = x.Completed,
          Refunded = x.Refunded,
          Cancelled = x.Cancelled,
          Terminated = x.Terminated,
          Other = x.Other,
        })
        .ToResult();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to compute booking stats");
      return e;
    }
  }


  public async Task<Result<IEnumerable<BookingPrincipal>>> RefundList(DateOnly date, TimeOnly time)
  {
    try
    {
      logger.LogInformation(
        "Searching for tickets to refund at {@DateOnly} {@TimeOnly}",
        date,
        time
      );

      var query = db
        .Bookings.Where(x =>
          // the deadline time is the latest REQUESTED departure of a multi-slot booking (never the party pin)
          (x.Date < date || (x.Date == date && (x.LastSlotTime ?? x.Time) <= time))
          && x.Status == (int)BookStatus.Pending
        )
        .AsQueryable();

      var result = await query.ToArrayAsync();
      await this.LoadParties(result);

      return result.Select(x => x.ToPrincipal()).ToResult();
    }
    catch (Exception e)
    {
      logger.LogError(
        e,
        "Failed search for tickets to refund at {@DateOnly} {@TimeOnly}",
        date,
        time
      );
      return e;
    }
  }

  public void ForgetTracked() => db.ChangeTracker.Clear();

  public async Task<Result<Booking?>> Get(string? userId, Guid id)
  {
    try
    {
      logger.LogInformation("Retrieving Booking with Id '{Id}' under User '{UserId}'", id, userId);
      var booking = await db
        .Bookings.Where(x => x.Id == id && (userId == null || x.UserId == userId))
        .Include(x => x.Party)
        .Include(x => x.User)
        .Include(x => x.Transaction)
        .ThenInclude(x => x.Wallet)
        .FirstOrDefaultAsync();
      return booking?.ToDomain();
    }
    catch (Exception e)
    {
      logger.LogError(
        e,
        "Failed retrieving Booking with Id '{Id}' under User '{UserId}'",
        id,
        userId
      );
      return e;
    }
  }

  public Task<Result<BookingPrincipal>> Create(
    string userId,
    Guid transactionId,
    BookingRecord record,
    BookingPriceBreakdown? breakdown,
    PaymentMethod paymentMethod = PaymentMethod.Wallet
  ) => this.Create(userId, transactionId, record, breakdown, paymentMethod, BookStatus.Pending);

  public async Task<Result<BookingPrincipal>> Create(
    string userId,
    Guid transactionId,
    BookingRecord record,
    BookingPriceBreakdown? breakdown,
    PaymentMethod paymentMethod,
    BookStatus initialStatus
  )
  {
    try
    {
      // ids only: the record carries passenger name and passport data
      logger.LogInformation("Creating Booking under User '{UserId}' (transaction {TransactionId})", userId, transactionId);

      var data = new BookingData
      {
        UserId = userId,
        TransactionId = transactionId,
        PaymentMethod = (byte)paymentMethod,
        Status = (byte)initialStatus,
      };
      data = data.UpdateData(record);
      keyer?.Stamp(data);
      data.PriceBreakdown = breakdown?.ToData();

      // the per-user guard shared with erasure, in THIS transaction: a booking (with passenger data)
      // can never be created for a wiped user, nor commit alongside a wipe
      var live = await db.Database.ExecuteSqlRawAsync(
        "UPDATE \"Users\" SET \"Id\" = \"Id\" WHERE \"Id\" = {0} AND \"WipedAt\" IS NULL",
        userId
      );
      if (live != 1)
        return new EntityConflict(
          $"Failed to create Booking under User '{userId}': the account is no longer available",
          typeof(BookingPrincipal)
        ).ToException();

      if (BookingMultiSlotSafety.IsFeature(data))
      {
        // The quote's gate can predate a guard toggle/key rotation. Validate
        // admission against the current database identity inside this commit.
        var guard = await BookingMultiSlotSafety.LockGuardState(db);
        var readiness = await db.MultiSlotSafety.FromSqlRaw(
          "SELECT * FROM \"MultiSlotSafety\" WHERE \"Id\" = 1 FOR SHARE").AsNoTracking().SingleAsync();
        if (!guard.On || BookingMultiSlotSafety.EffectiveKey(data, guard) == null
          || readiness.PassportBackfillAt == null || readiness.TicketBackfillAt == null)
          return new BookingSubmitException(422, "multi_slot_unavailable", "The passenger protection gate changed; quote again");
        if (paymentMethod != PaymentMethod.Card || initialStatus == BookStatus.AwaitingPayment)
          return new BookingSubmitException(422, "payment_method_unavailable", "Feature bookings require the saved card");
        var timing = BookingPurchaseTiming.Validate(record, (safetyClock ?? TimeProvider.System).GetUtcNow());
        if (timing.IsFailure()) return timing.FailureOrDefault()!;
      }

      var r = db.Bookings.Add(data);
      if (BookingMultiSlotSafety.IsFeature(data))
        BookingCdcOutbox.Enqueue(db, data.Id, "create");
      await db.SaveChangesAsync();

      return r.Entity.ToPrincipal();
    }
    catch (UniqueConstraintException e)
    {
      logger.LogError(
        e,
        "Failed to create Booking under User '{UserId}' due to conflict with existing record",
        userId
      );

      return new EntityConflict(
        $"Failed to create Booking under User '{userId}' due to conflicting with existing record",
        typeof(BookingPrincipal)
      ).ToException();
    }
    catch (Exception e)
    {
      logger.LogError(
        e,
        "Failed to create Booking under User '{UserId}'",
        userId
      );
      return e;
    }
  }

  public async Task<Result<BookingPrincipal?>> Update(
    string? userId,
    Guid id,
    BookingStatus? status,
    BookingRecord? record,
    BookingComplete? complete
  )
  {
    try
    {
      logger.LogInformation(
        "Updating Booking '{Id}' under User '{UserId}' (record: {HasRecord}, status: {HasStatus}, complete: {HasComplete})",
        id,
        userId,
        record is not null,
        status is not null,
        complete is not null
      );
      // A NEW ticket reference (the PDF holds the passenger's data) is written only under the per-user
      // guard shared with erasure: nothing may point at a PDF after the wipe, nor commit alongside it.
      await using var own = global::System.Transactions.Transaction.Current == null && db.Database.CurrentTransaction == null
        ? await db.Database.BeginTransactionAsync()
        : null;
      var locked = await BookingMultiSlotSafety.Lock(db, id);
      if (locked == null || (userId != null && locked.UserId != userId))
        return (BookingPrincipal?)null;
      if (complete?.Ticket != null)
      {
        var live = await db.Database.ExecuteSqlRawAsync(
          "UPDATE \"Users\" SET \"Id\" = \"Id\" WHERE \"Id\" = (SELECT \"UserId\" FROM \"Bookings\" WHERE \"Id\" = {0}) AND \"WipedAt\" IS NULL",
          id
        );
        var exists = await db.Bookings.AsNoTracking().AnyAsync(x => x.Id == id);
        if (exists && live != 1)
          return new EntityConflict(
            $"Failed to attach a ticket to Booking '{id}': the account is no longer available",
            typeof(BookingPrincipal)
          ).ToException();
        // replacing a PDF: the OLD object is queued for deletion in this same transaction
        var old = await db.Bookings.AsNoTracking().Where(x => x.Id == id).Select(x => x.Ticket).FirstOrDefaultAsync();
        if (old != null && old != complete.Ticket)
          await TicketDeletionJobs.UpsertDue(db, old, DateTime.UtcNow);
      }
      var v1 = locked;

      if (BookingMultiSlotSafety.IsFeature(v1) && complete != null)
        complete = complete with
        { BookingNumber = complete.BookingNumber == null ? null : KtmbTicketIdentifier.Normalize(complete.BookingNumber),
          TicketNumber = complete.TicketNumber == null ? null : KtmbTicketIdentifier.Normalize(complete.TicketNumber) };

      if (BookingMultiSlotSafety.IsFeature(v1) && record != null
        && (record.Date != v1.Date || record.Direction.ToData() != v1.Direction || record.Time != v1.Time
          || (record.SlotOptions != null && !record.SlotOptions.SequenceEqual(v1.SlotOptions ?? [v1.Time]))
          || (record.PartyId != null && record.PartyId != v1.PartyId)))
        return MultiSlotBooking.Refuse("slots_immutable", "Requested trains cannot be changed after submission");

      if (BookingMultiSlotSafety.IsFeature(v1) && record != null
        && PassportKeyer.Normalize(record.Passenger.PassportNumber)
          != PassportKeyer.Normalize(v1.Passenger.PassportNumber))
        return MultiSlotBooking.Refuse("passenger_immutable", "Cancel and rebook to change the protected passenger");

      if (complete?.BookingNumber != null && complete.TicketNumber != null)
      {
        var owned = await BookingMultiSlotSafety.OwnTicket(db, v1, complete.BookingNumber,
          complete.TicketNumber, v1.BuyAttemptId);
        if (owned.IsFailure())
          return owned.FailureOrDefault()!;
      }

      if (record is not null)
      {
        v1 = v1.UpdateData(record);
        // Erasure is handled separately and retains its protection key. A
        // real passport update stamps the key and its identity atomically.
        if (!string.IsNullOrWhiteSpace(record.Passenger.PassportNumber) && keyer?.Configured == true)
          keyer.Stamp(v1);
      }
      if (status is not null)
        v1 = v1.UpdateData(status);
      if (complete is not null)
        v1 = v1.UpdateData(complete);

      var updated = db.Bookings.Update(v1);
      if (BookingMultiSlotSafety.IsFeature(v1))
        BookingCdcOutbox.Enqueue(db, v1.Id, "update");
      await db.SaveChangesAsync();
      if (BookingMultiSlotSafety.IsFeature(v1) && status != null)
      {
        await BookingMultiSlotSafety.RecomputePin(db, v1);
        await db.SaveChangesAsync();
      }
      if (own != null)
        await own.CommitAsync();
      return updated.Entity.ToPrincipal();
    }
    catch (UniqueConstraintException e)
    {
      logger.LogError(
        e,
        "Failed to create Booking '{Id}' under User '{UserId}' due to conflict with existing record",
        id,
        userId
      );
      return new EntityConflict(
        $"Failed to create Booking '{id}' under User '{userId}' due to conflicting with existing record",
        typeof(BookingPrincipal)
      ).ToException();
    }
    catch (Exception e)
    {
      logger.LogError(
        e,
        "Failed to update Booking '{Id}' under User '{UserId}'",
        id,
        userId
      );
      return e;
    }
  }

  // CARD-V1 section 1, the ONE pickable rule used by Reserve and the demand Count:
  //  - wallet booking: Pending (unchanged);
  //  - PayNow booking: Pending (it is only ever Pending once its order was paid; an unpaid one is AwaitingPayment);
  //  - card booking: Pending AND the user's current card is Active AND the
  //    booking has no charge in Authorizing / Unknown / Authorized.
  // A paused booking keeps its place: ordering is untouched, it is only skipped.
  private Expression<Func<BookingData, bool>> Pickable =>
    x =>
      x.PaymentMethod == (byte)PaymentMethod.Wallet
      || x.PaymentMethod == (byte)PaymentMethod.PayNow
      || (
        x.PaymentMethod == (byte)PaymentMethod.Card
        && db.SavedCards.Any(c => c.UserId == x.UserId && c.Status == 1)
        && !db.CardCharges.Any(c =>
          c.BookingId == x.Id && (c.State == 0 || c.State == 3 || c.State == 1 || c.State == 9)
        )
      );

  public Task<Result<BookingPrincipal?>> Reserve(TrainDirection direction, DateOnly date, TimeOnly time) =>
    this.Reserve(direction, date, time, [], false, null);

  public Task<Result<BookingPrincipal?>> Reserve(
    TrainDirection direction,
    DateOnly date,
    TimeOnly time,
    IReadOnlyCollection<Guid> exclude
  ) => this.Reserve(direction, date, time, exclude, false, null);

  public async Task<Result<BookingPrincipal?>> Reserve(
    TrainDirection direction,
    DateOnly date,
    TimeOnly time,
    IReadOnlyCollection<Guid> exclude,
    bool slotAware,
    DateTime? featureAfterSgt = null
  )
  {
    var skip = exclude.Take(50).ToArray();
    try
    {
      logger.LogInformation(
        "Reserve Booking '{direction}' '{Date}' '{Time}'",
        direction,
        date,
        time
      );

      // priority first (earliest boost wins; NULL PrioritizedAt = pre-audit
      // boost, falls back to CreatedAt), then oldest-first (Id tiebreak) —
      // must mirror BookingQueue.AheadOf, which QueuePosition uses to count
      // "ahead"
      var d = direction.ToData();
      var candidates = db.Bookings.Where(x => x.Direction == d && x.Date == date);
      candidates = slotAware
        // slot-aware buyer: whoever ACCEPTS this time (party pin, else options, else own time). A multi-slot / party
        // booking is offered only while this time is before its own closing cutoff; ordinary rows never are hidden
        ? FeatureOpen(date, time, featureAfterSgt)
          ? candidates.Where(BookingAccepts.Accepts(time))
          : candidates.Where(BookingAccepts.IsOrdinary).Where(x => x.Time == time)
        // old buyer (or slot-aware off): today's query, and a multi-slot / party booking is invisible
        : candidates.Where(BookingAccepts.IsOrdinary).Where(x => x.Time == time);
      var v1 = await candidates
        .Where(x => x.Status == (int)BookStatus.Pending && !skip.Contains(x.Id))
        .Where(this.Pickable)
        .OrderByDescending(x => x.Priority)
        .ThenBy(x => x.PrioritizedAt ?? x.CreatedAt)
        .ThenBy(x => x.CreatedAt)
        .ThenBy(x => x.Id)
        .FirstOrDefaultAsync();
      if (v1 != null)
        await this.LoadParties([v1]);
      return v1?.ToPrincipal();
    }
    catch (Exception e)
    {
      logger.LogError(
        e,
        "Failed to reserve Booking '{direction}' '{Date}' '{Time}'",
        direction,
        date,
        time
      );
      return e;
    }
  }

  // a feature option is open while its departure is STRICTLY after the cutoff (null = no cutoff)
  private static bool FeatureOpen(DateOnly date, TimeOnly time, DateTime? featureAfterSgt) =>
    featureAfterSgt == null || date.ToDateTime(time, DateTimeKind.Unspecified) > featureAfterSgt;

  // the pinned time of each booking's party, filled into the tracked rows (EF relationship fix-up) so ToPrincipal can
  // report acceptedTimes; a no-op (no query) when no row belongs to a party
  private async Task LoadParties(IReadOnlyCollection<BookingData> rows)
  {
    var ids = rows.Where(x => x.PartyId != null).Select(x => x.PartyId!.Value).Distinct().ToArray();
    if (ids.Length == 0)
      return;
    await db.BookingParties.Where(p => ids.Contains(p.Id)).ToArrayAsync();
  }

  public async Task<Result<int>> CountSlotPriority(
    TrainDirection direction,
    DateOnly date,
    TimeOnly time
  )
  {
    try
    {
      // same queued statuses as the queue itself — completed/cancelled
      // boosts free their slot up again; an unpaid PayNow booking holds its place until its order expires
      return await db.Bookings.CountAsync(x =>
        x.Direction == direction.ToData()
        && x.Date == date
        && x.Time == time
        && x.Priority
        && (
          x.Status == (byte)BookStatus.Pending
          || x.Status == (byte)BookStatus.Buying
          || x.Status == (byte)BookStatus.Recovering
          || x.Status == (byte)BookStatus.AwaitingPayment
        )
      );
    }
    catch (Exception e)
    {
      logger.LogError(
        e,
        "Failed to count slot priority '{direction}' '{Date}' '{Time}'",
        direction,
        date,
        time
      );
      return e;
    }
  }

  public async Task<Result<Unit>> LockSlots(string userId, IReadOnlyList<BookingRecord> records)
  {
    try
    {
      await BookingSlots.LockUserThenSlots(db, userId, records);
      return new Unit();
    }
    catch (Exception e)
    {
      logger.LogError("Failed to lock the booking slots ({Type})", e.GetType().Name);
      return e;
    }
  }

  public async Task<Result<bool>> AlreadyBookedCommitted(string userId, BookingRecord record)
  {
    try
    {
      return await BookingSlots.ActiveBookings(db, userId, record) > 0;
    }
    catch (Exception e)
    {
      logger.LogError("Failed to check for an active booking of the passenger ({Type})", e.GetType().Name);
      return e;
    }
  }

  public async Task<Result<int>> CountSlotPriorityCommitted(TrainDirection direction, DateOnly date, TimeOnly time)
  {
    try
    {
      return await BookingSlots.QueuedPriority(db, direction, date, time);
    }
    catch (Exception e)
    {
      logger.LogError("Failed to count the slot's priority bookings ({Type})", e.GetType().Name);
      return e;
    }
  }

  public async Task<Result<BookingPrincipal?>> Prioritize(
    string? userId,
    Guid id,
    decimal? fee,
    string? grantedBy
  )
  {
    try
    {
      logger.LogInformation(
        "Prioritizing Booking '{Id}' under User '{UserId}' with fee {Fee} granted by '{GrantedBy}'",
        id,
        userId,
        fee,
        grantedBy
      );
      var v1 = await db
        .Bookings.Where(x => x.Id == id && (userId == null || x.UserId == userId))
        .FirstOrDefaultAsync();
      if (v1 == null)
        return (BookingPrincipal?)null;

      v1.Priority = true;
      v1.PriorityFee = fee;
      v1.PrioritizedAt = DateTime.UtcNow;
      v1.PrioritizedBy = grantedBy;
      await db.SaveChangesAsync();
      return v1.ToPrincipal();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to prioritize Booking '{Id}' under User '{UserId}'", id, userId);
      return e;
    }
  }

  public async Task<Result<IEnumerable<BookingKtmbCostMissing>>> ListMissingKtmbCost(
    BookStatus status,
    int limit,
    int skip
  )
  {
    try
    {
      logger.LogInformation(
        "Listing '{Status}' bookings missing actual KTMB cost with limit {Limit} skip {Skip}",
        status,
        limit,
        skip
      );
      return await ListWorklist(KtmbBackfill.MissingFor(status), limit, skip);
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to list bookings missing actual KTMB cost");
      return e;
    }
  }

  public async Task<Result<IEnumerable<BookingKtmbCostMissing>>> ListMissingKtmbRefund(
    int limit,
    int skip
  )
  {
    try
    {
      logger.LogInformation(
        "Listing terminated bookings missing KTMB refund with limit {Limit} skip {Skip}",
        limit,
        skip
      );
      return await ListWorklist(KtmbBackfill.RefundMissing, limit, skip);
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to list terminated bookings missing KTMB refund");
      return e;
    }
  }

  private async Task<Result<IEnumerable<BookingKtmbCostMissing>>> ListWorklist(
    Expression<Func<BookingData, bool>> predicate,
    int limit,
    int skip
  )
  {
    // oldest fulfilment first so the backfill drains the historical tail;
    // Id keeps Skip/Take pagination stable across equal CompletedAt values
    var rows = await db
      .Bookings.Where(predicate)
      .OrderBy(x => x.CompletedAt)
      .ThenBy(x => x.Id)
      .Skip(skip)
      .Take(limit)
      .Select(x => new
      {
        x.Id,
        x.BookingNo,
        x.TicketNo,
        x.CompletedAt,
      })
      .ToArrayAsync();

    return rows
      .Select(x => new BookingKtmbCostMissing
      {
        Id = x.Id,
        BookingNo = x.BookingNo!,
        TicketNo = x.TicketNo!,
        CompletedAt = x.CompletedAt!.Value.ToInstant(),
      })
      .ToResult();
  }

  public async Task<Result<BookingPrincipal?>> IncrementRecoveryRetries(Guid id)
  {
    try
    {
      logger.LogInformation("Incrementing recovery retries for Booking '{Id}'", id);
      var v1 = await db.Bookings.Where(x => x.Id == id).FirstOrDefaultAsync();
      if (v1 == null)
        return (BookingPrincipal?)null;

      v1.RecoveryRetries += 1;
      await db.SaveChangesAsync();
      return v1.ToPrincipal();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to increment recovery retries for Booking '{Id}'", id);
      return e;
    }
  }

  public async Task<Result<Unit?>> Delete(string? userId, Guid id)
  {
    try
    {
      logger.LogInformation("Deleting Booking '{Id}' under User '{UserId}'", id, userId);
      var a = await db
        .Bookings.Where(x => x.Id == id && (userId == null || x.UserId == userId))
        .FirstOrDefaultAsync();
      if (a == null)
        return (Unit?)null;

      // Feature rows are the durable safety record of their possible ticket.
      // They end through cancellation/refund and stay available to the fence
      // sweep and late-evidence path.
      if (BookingMultiSlotSafety.IsFeature(a))
        return MultiSlotBooking.Refuse("feature_protected", "End this booking through cancellation or refund");

      db.Bookings.Remove(a);
      await db.SaveChangesAsync();
      await cdc.Add("delete");
      return new Unit();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to delete Bookings '{Id}' under User '{UserId}'", id, userId);
      return e;
    }
  }

  public async Task<Result<string[]>> ListTicketKeys(string userId)
  {
    try
    {
      logger.LogInformation("Listing ticket blob keys under User '{UserId}' (PDPA wipe)", userId);
      var keys = await db
        .Bookings.Where(x => x.UserId == userId && x.Ticket != null)
        .Select(x => x.Ticket!)
        .ToArrayAsync();
      return keys;
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to list ticket keys under User '{UserId}'", userId);
      return e;
    }
  }

  public async Task<Result<int>> WipePersonalData(string userId)
  {
    try
    {
      logger.LogInformation("Wiping personal data on Bookings under User '{UserId}'", userId);
      var rows = await db.Bookings.Where(x => x.UserId == userId).ToArrayAsync();
      // The ledger outlives an erasure, but older descriptions quote the passenger's name. Scrub by what
      // the rows ARE, never by matching names (no dependence on the booking snapshot or a name length):
      // every ledger row linked to one of this user's bookings, and every booking-request / priority-fee
      // row of the user's wallets (the only generators that ever wrote a name), loses its free text.
      await db.Database.ExecuteSqlRawAsync(
        "UPDATE \"Transactions\" SET \"Description\" = {0} "
          + "WHERE \"Id\" IN (SELECT \"TransactionId\" FROM \"Bookings\" WHERE \"UserId\" = {1}) "
          + "OR (\"TransactionType\" IN (0, 15, 16) AND \"WalletId\" IN (SELECT \"Id\" FROM \"Wallets\" WHERE \"UserId\" = {1}))",
        "[passenger details erased]",
        userId
      );
      foreach (var b in rows)
      {
        // blank the embedded passenger snapshot; the booking row itself
        // (BookingNo, TicketNo, amounts, KTMB costs/refunds) is a financial
        // record and stays
        b.Passenger.FullName = "";
        b.Passenger.Gender = 0;
        b.Passenger.PassportExpiry = default;
        b.Passenger.PassportNumber = "";
        // the blob object is removed by the wipe flow; drop the reference
        b.Ticket = null;
      }

      await db.SaveChangesAsync();
      await cdc.Add("wipe");
      return rows.Length;
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to wipe personal data on Bookings under User '{UserId}'", userId);
      return e;
    }
  }

  public Task<Result<IEnumerable<BookingCount>>> Count(
    DateOnly date,
    TimeOnly time,
    DateOnly? filterDate,
    TrainDirection? filterDirection
  ) => this.Count(date, time, filterDate, filterDirection, null);

  public async Task<Result<IEnumerable<BookingCount>>> Count(
    DateOnly date,
    TimeOnly time,
    DateOnly? filterDate,
    TrainDirection? filterDirection,
    DateTime? featureAfterSgt
  )
  {
    try
    {
      logger.LogInformation("Get booking count from {Date} and {Time}...", date, time);

      // ordinary rows: today's query exactly (a multi-slot / party booking is counted below, never here)
      var query = db
        .Bookings.Where(x =>
          (x.Date > date || (x.Date == date && x.Time >= time))
          && x.Status == (int)BookStatus.Pending
        )
        .Where(BookingAccepts.IsOrdinary)
        .Where(this.Pickable)
        .AsQueryable();

      if (filterDate != null)
        query = query.Where(x => x.Date == filterDate);
      if (filterDirection != null)
      {
        var fd = filterDirection?.ToData();
        query = query.Where(x => x.Direction == fd);
      }

      var polls = await query
        .GroupBy(x => new
        {
          x.Date,
          x.Time,
          x.Direction,
        })
        .Select(group => new BookingCount
        {
          Date = group.Key.Date,
          Time = group.Key.Time,
          Direction = group.Key.Direction.ToTrainDirection(),
          // total stays for old argon clients; new clients read the split
          TicketsNeeded = group.Count(),
          Priority = group.Count(x => x.Priority),
          Normal = group.Count(x => !x.Priority),
        })
        .ToArrayAsync();

      // pending multi-slot / party rows (same Pickable): +1 on each effective option that is still before its own
      // cutoff. Read as rows and expanded here (there are few), then merged into ONE row per (direction, date, time):
      // tin's CDC overwrites a repeated key
      var feature = db
        .Bookings.Where(x => x.Date >= date && x.Status == (int)BookStatus.Pending)
        .Where(BookingAccepts.IsFeature)
        .Where(this.Pickable);
      if (filterDate != null)
        feature = feature.Where(x => x.Date == filterDate);
      if (filterDirection != null)
      {
        var fd = filterDirection?.ToData();
        feature = feature.Where(x => x.Direction == fd);
      }

      var rows = await feature
        .Select(x => new
        {
          x.Date,
          x.Direction,
          x.Time,
          x.SlotOptions,
          Pin = x.PartyId != null ? x.Party!.PinnedTime : (TimeOnly?)null,
          x.Priority,
        })
        .ToArrayAsync();
      if (rows.Length == 0)
        return polls;

      var merged = polls.ToDictionary(c => (c.Direction, c.Date, c.Time));
      foreach (var r in rows)
      foreach (var option in BookingSlotRules.EffectiveOptions(r.Time, r.SlotOptions, r.Pin))
      {
        var open =
          featureAfterSgt != null
            ? r.Date.ToDateTime(option, DateTimeKind.Unspecified) > featureAfterSgt
            : r.Date > date || (r.Date == date && option >= time);
        if (!open)
          continue;
        (TrainDirection Direction, DateOnly Date, TimeOnly Time) key = (r.Direction.ToTrainDirection(), r.Date, option);
        merged.TryGetValue(key, out var have);
        var priority = (have?.Priority ?? 0) + (r.Priority ? 1 : 0);
        var normal = (have?.Normal ?? 0) + (r.Priority ? 0 : 1);
        merged[key] = new BookingCount
        {
          Date = key.Date,
          Time = key.Time,
          Direction = key.Direction,
          TicketsNeeded = priority + normal,
          Priority = priority,
          Normal = normal,
        };
      }

      return merged
        .Values.OrderBy(c => c.Date)
        .ThenBy(c => c.Time)
        .ThenBy(c => c.Direction)
        .ToArray();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to poll Booking Count from {@FromDate} {@FromTime}", date, time);
      return e;
    }
  }
}
