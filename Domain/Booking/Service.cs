using CSharp_Result;
using Domain.Exceptions;
using Domain.Timings;
using Domain.Transaction;
using Domain.User;
using Domain.Wallet;
using Microsoft.Extensions.Logging;

namespace Domain.Booking;

public partial class BookingService(
  IBookingRepository repo,
  IBookingStorage fileRepo,
  IWalletRepository walletRepo,
  ITransactionRepository transactionRepo,
  ITransactionManager transaction,
  ITransactionGenerator transactionGenerator,
  IFeeCalculator feeCalculator,
  IBookingTerminatorRepository terminatorRepository,
  IBookingCdcRepository cdcRepository,
  IBookingNotificationService notificationService,
  IPrioritySettingsRepository prioritySettingsRepo,
  IPriorityAccessRepository priorityAccessRepo,
  IUserRepository userRepo,
  ILogger<BookingService> logger,
  TimeProvider? timeProvider = null,
  Domain.Card.ICardBuyer? cardBuyer = null,
  Domain.User.ITicketDeletionJobs? ticketJobs = null,
  Domain.Card.ICardSettlement? settlement = null,
  Domain.Card.ICardRefunds? cardRefunds = null,
  IBookingCancellationOutbox? cancellations = null,
  Domain.PayNow.IPayNowRefundLedger? payNowRefunds = null,
  Domain.PayNow.IPayNowRefundRepository? payNowRefundRows = null
) : IBookingService, IBookingCreateCore
{
  private TimeProvider Clock { get; } = timeProvider ?? TimeProvider.System;

  public Task<Result<IEnumerable<BookingPrincipal>>> Search(BookingSearch search)
  {
    return repo.Search(search);
  }

  public Task<Result<int>> SearchCount(BookingSearch search)
  {
    return repo.SearchCount(search);
  }

  public Task<Result<BookingQueuePosition?>> QueuePosition(string? userId, Guid id)
  {
    return repo.QueuePosition(userId, id);
  }

  public Task<Result<IEnumerable<BookingStatRow>>> Stats(BookingStatsQuery query)
  {
    return repo.Stats(query);
  }

  public Task<Result<IEnumerable<BookingPrincipal>>> ListRefunds(DateTime referenceTime)
  {
    var singapore = TimeZoneInfo.FindSystemTimeZoneById("Singapore");
    var now = TimeZoneInfo.ConvertTimeFromUtc(referenceTime, singapore);
    var dateNow = DateOnly.FromDateTime(now);
    var timeNow = TimeOnly.FromDateTime(now);

    logger.LogInformation("Get bookings before {Date} {Time}", dateNow, timeNow);

    return repo.RefundList(dateNow, timeNow);
  }

  public Task<Result<Booking?>> Get(string? userId, Guid id)
  {
    return repo.Get(userId, id);
  }

  // When user creates a booking
  public Task<Result<BookingPrincipal>> Create(
    string userId,
    decimal cost,
    BookingRecord record,
    BookingPriceBreakdown? breakdown = null,
    PaymentMethod paymentMethod = PaymentMethod.Wallet
  )
  {
    var timing = BookingPurchaseTiming.Validate(record, this.Clock.GetUtcNow());
    if (timing.IsFailure())
      return Task.FromResult((Result<BookingPrincipal>)timing.FailureOrDefault()!);
    // the per-user lock can be refused by a concurrent writer of the same account (40001): run again on a fresh snapshot
    return this.RetrySerialization(() => transaction.Start(() => this.CreateCore(userId, cost, record, breakdown, paymentMethod)))
      .DoAwait(DoType.Ignore, _ => cdcRepository.Add("create"));
  }

  // The shared guard of every queue writer: the user's row, THEN the slot (one lock order everywhere, so a legacy purchase
  // and a batch submit of the same account can never wait on each other), then refuse a passenger this account already
  // holds an active booking of on this train. The cutoff is checked again once the locks are held: the wait may have
  // crossed it.
  private async Task<Result<Unit>> GuardSlot(string userId, BookingRecord record)
  {
    var locked = await repo.LockSlots(userId, [record]);
    if (locked.IsFailure())
      return locked.FailureOrDefault()!;
    var taken = await repo.AlreadyBookedCommitted(userId, record);
    if (taken.IsFailure())
      return taken.FailureOrDefault()!;
    if (taken.SuccessOrDefault())
      return new BookingSubmitException(409, "already_booked", "You already have a booking for this passenger on this train");
    return BookingPurchaseTiming.Validate(record, this.Clock.GetUtcNow()).Then(_ => new Unit(), Errors.MapNone);
  }

  private async Task<Result<T>> GuardSlotThen<T>(string userId, BookingRecord record, T value)
  {
    var guard = await this.GuardSlot(userId, record);
    return guard.IsFailure() ? guard.FailureOrDefault()! : value;
  }

  // Caller owns the transaction and the post-commit CDC event.
  public Task<Result<BookingPrincipal>> CreateCore(
    string userId,
    decimal cost,
    BookingRecord record,
    BookingPriceBreakdown? breakdown,
    PaymentMethod paymentMethod
  )
  {
    return walletRepo
      .GetByUserId(userId)
      .NullToError(userId)
      // The user/wallet lookup can cross the exact cutoff. Re-read the
      // clock inside the transaction immediately before BookStart so a
      // newly expired request cannot reserve any money.
      .Then(w =>
        BookingPurchaseTiming
          .Validate(record, this.Clock.GetUtcNow())
          .Then(_ => w, Errors.MapNone)
      )
      // the slot lock + duplicate guard every queue writer shares (the cutoff above is the last thing checked first)
      .ThenAwait(w => this.GuardSlotThen(userId, record, w))
      // a card / PayNow booking moves NO wallet money: the card is charged only when a seat is secured, a PayNow
      // order is paid up front outside the wallet
      .ThenAwait(x =>
        paymentMethod != PaymentMethod.Wallet
          ? Task.FromResult(x.Principal.ToResult())
          : walletRepo.BookStart(x.Principal.Id, cost).NullToError(userId)
      )
      .ThenAwait(w =>
        transactionRepo.Create(
          w.Id,
          paymentMethod switch
          {
            PaymentMethod.Card => transactionGenerator.CreateCardBooking(cost, record),
            PaymentMethod.PayNow => transactionGenerator.CreatePayNowBooking(cost, record),
            _ => transactionGenerator.CreateBooking(cost, record),
          }
        )
      )
      // a PayNow booking waits outside the queue until its order is paid
      .ThenAwait(x =>
        repo.Create(
          userId,
          x.Id,
          record,
          breakdown,
          paymentMethod,
          paymentMethod == PaymentMethod.PayNow ? BookStatus.AwaitingPayment : BookStatus.Pending
        )
      );
  }

  // updating a booking, should only be allowed by admin
  public Task<Result<BookingPrincipal?>> Update(string? userId, Guid id, BookingRecord record)
  {
    return repo.Update(userId, id, null, record, null)
      .DoAwait(DoType.Ignore, _ => cdcRepository.Add("update"));
  }

  // This is an attempt to get what should be reserved next. This is a "Get".
  public Task<Result<BookingPrincipal?>> Reserve(
    TrainDirection direction,
    DateOnly date,
    TimeOnly time
  )
  {
    return repo.Reserve(direction, date, time);
  }

  public Task<Result<BookingPrincipal?>> Reserve(
    TrainDirection direction,
    DateOnly date,
    TimeOnly time,
    IReadOnlyCollection<Guid> exclude
  )
  {
    return repo.Reserve(direction, date, time, exclude);
  }

  // slotAware: also the multi-slot / party bookings that accept this time, but only while the time is before its
  // closing cutoff (applied in the repository predicate to feature bookings only; ordinary bookings never hidden)
  public Task<Result<BookingPrincipal?>> Reserve(
    TrainDirection direction,
    DateOnly date,
    TimeOnly time,
    IReadOnlyCollection<Guid> exclude,
    bool slotAware
  )
  {
    return repo.Reserve(direction, date, time, exclude, slotAware, BookingSlotRules.OpenAfterSingapore(this.Clock.GetUtcNow()));
  }

  // This marks the ticket in the buying status. Guarded and wrapped in a
  // transaction like the recovery transitions: the buyer only ever drives a
  // 'Pending' booking into 'Buying', so a blind write here (from a stale
  // tin/admin caller) could otherwise overwrite a terminal/recovered/completed
  // booking back into 'Buying' — stranding a collected ticket outside every
  // automation path (Sweep lists only 'Recovering', RefundList touches only
  // 'Pending'). The status read + write run inside the RepeatableRead
  // transaction so the guard cannot go stale against a concurrent transition,
  // and the 'BookingNumber == null' guard refuses a booking that already
  // captured a ticket (reserve collected)
  public Task<Result<BookingPrincipal?>> Buying(Guid id) => this.Buying(id, null);

  public async Task<Result<BookingPrincipal?>> Buying(Guid id, TimeOnly? time)
  {
    // CARD-V1 section 2.5: explicit dispatch on the booking's payment method. A failed
    // lookup is an error (never a silent fall-through to the wallet path), and a card
    // booking is only ever bought by the card buyer.
    var peek = await repo.Get(null, id);
    if (peek.IsFailure())
      return peek.FailureOrDefault()!;
    if (peek.SuccessOrDefault() is not { } peeked)
      return new NotFoundException(typeof(BookingPrincipal), id.ToString());
    switch (peeked.Principal.PaymentMethod)
    {
      case PaymentMethod.Card:
        if (cardBuyer == null)
          return new InvalidBookingOperationException(
            "Card bookings cannot be bought: the card payment path is not available",
            peeked.Principal.Status.Status,
            BookingOperations.Buy
          );
        return await cardBuyer.Buy(id, time);
      // a PayNow booking was paid up front: buying it is the same guarded status move as a wallet booking (the
      // money moves happen at end states, which PayNow skips)
      case PaymentMethod.Wallet:
      case PaymentMethod.PayNow:
        break;
      default:
        return new InvalidBookingOperationException(
          "Unknown payment method",
          peeked.Principal.Status.Status,
          BookingOperations.Buy
        );
    }

    return await transaction.StartReadCommitted(
      () =>
        repo.GetForTransition(null, id)
          .NullToError(id.ToString())
          .DoAwait(DoType.MapErrors, _ => repo.CheckBuying(id, time, this.Clock.GetUtcNow()))
          .DoAwait(
            DoType.MapErrors,
            b =>
            {
              if (
                b.Principal.Status.Status == BookStatus.Pending
                && b.Principal.Complete.BookingNumber == null
              )
                return Task.FromResult((Result<int>)0);
              var r = new InvalidBookingOperationException(
                "Buying requires an uncaptured booking in 'Pending' Status",
                b.Principal.Status.Status,
                BookingOperations.Buy
              );
              return Task.FromResult((Result<int>)r);
            }
          )
          .ThenAwait(_ => repo.StartBuying(id, time, Guid.NewGuid()))
    ).DoAwait(DoType.Ignore, b => this.FeatureCdc(b));
  }

  // Revert moves a stuck Buying booking back to Pending so it re-enters the
  // demand pool for another attempt (e.g. after a transient KTMB failure like
  // an insufficient wallet balance, where no ticket was ever bought). The guard
  // and the status write run in ONE transaction and only fire when the booking
  // is still Buying AND uncaptured (BookingNumber == null): this makes it atomic
  // — it can never clobber a booking that completed concurrently, nor revert one
  // that already captured a KTMB ticket into re-buying (the corruption + double
  // -buy hazards the old unguarded reverter caused). Status-only: no money moves
  // (both Pending and Buying hold the amount in BookingReserve).
  //
  // force = false (automation, e.g. helium's reverter cron): additionally
  // requires the booking to have sat in Buying for more than StuckThreshold,
  // so the cron can never race the buyer's live purchase window. Bookings
  // predating the LastBuyingAt column (null stamp) are refused — never guess.
  // force = true (admin UI): no age check, and RequireManualIntervention is
  // also accepted; a human has judged the booking safe to re-expose.
  public static readonly TimeSpan StuckThreshold = TimeSpan.FromMinutes(5);

  public Task<Result<BookingPrincipal?>> Revert(Guid id, bool force, Guid? attemptId = null, bool attemptRequired = false)
  {
    // card booking: the open authorisation is CLAIMED for voiding (this exact charge) in the same transaction,
    // then cancelled at the gateway after the commit
    Domain.Card.CardCharge? toVoid = null;
    return transaction.StartReadCommitted(
      () =>
        repo.GetForTransition(null, id)
          .NullToError(id.ToString())
          .DoAwait(DoType.MapErrors, b => this.GuardFence(b))
          .DoAwait(
            DoType.MapErrors,
            b =>
            {
              var status = b.Principal.Status.Status;
              var uncaptured = b.Principal.Complete.BookingNumber == null;
              var allowed = force
                ? (status == BookStatus.Buying || status == BookStatus.RequireManualIntervention)
                  && uncaptured
                : status == BookStatus.Buying
                  && uncaptured
                  && b.Principal.Status.LastBuyingAt != null
                  && DateTimeOffset.UtcNow - b.Principal.Status.LastBuyingAt > StuckThreshold;
              if (allowed)
                return Task.FromResult((Result<int>)0);
              var r = new InvalidBookingOperationException(
                force
                  ? "Revert requires an uncaptured booking in 'Buying' or 'RequireManualIntervention' Status"
                  : "Revert (non-force) requires an uncaptured booking stuck in 'Buying' Status for more than 5 minutes",
                b.Principal.Status.Status,
                BookingOperations.Revert
              );
              return Task.FromResult((Result<int>)r);
            }
          )
          .DoAwait(DoType.MapErrors, b =>
              MultiSlotBooking.IsFeature(b.Principal) && !force && !attemptRequired && attemptId == null
              ? Task.FromResult<Result<int>>(0) // the guarded, unfenced helium cron exception
              : this.CheckAttempt(b, attemptId, attemptRequired))
          .DoAwait(DoType.MapErrors, b => this.BeginCardVoid(b, c => toVoid = c))
          .ThenAwait(_ =>
            repo.Update(
              null,
              id,
              new BookingStatus() { Status = BookStatus.Pending, CompletedAt = null },
              null,
              null
            )
          )
    )
      // the attempt ended without a ticket: cancel the open card authorisation (after the commit)
      .DoAwait(DoType.Ignore, _ => this.VoidAfterCommit(toVoid))
      .DoAwait(DoType.Ignore, b => this.FeatureCdc(b));
  }

  // RecoverRevert recycles a 'Recovering' booking back to 'Pending' so it
  // re-enters the demand pool for another purchase attempt, counting the
  // attempt in RecoveryRetries. Status-only: no money moves (both Recovering
  // and Pending hold the amount in BookingReserve). The guard, the counter
  // increment and the status write run in ONE transaction so a concurrent
  // transition (or a concurrent RecoverRevert) can never lose an increment or
  // clobber a booking that completed meanwhile. Once the policy's budget is
  // spent — MaxRetries recycles, MaxWindow since the FIRST Recovering entry, or
  // departure closer than MinDepartureLead — the recycle is refused with
  // RecoveryRetriesExhaustedException (a distinguishable failure, not a
  // transition): the booking stays parked in 'Recovering' and the recoverer
  // ends it as Duplicate. A successful recycle fires CDC so tin's demand counts
  // see the booking as Pending again right away (otherwise the reserver only
  // learns about it on some unrelated booking event).
  public Task<Result<BookingPrincipal?>> RecoverRevert(Guid id, RecoveryPolicy policy, Guid? attemptId = null, bool attemptRequired = false)
  {
    // card booking: the open authorisation is CLAIMED for voiding (this exact charge) in the same transaction,
    // then cancelled at the gateway after the commit
    Domain.Card.CardCharge? toVoid = null;
    return transaction
      .StartReadCommitted(
      () =>
        repo.GetForTransition(null, id)
          .NullToError(id.ToString())
          .DoAwait(DoType.MapErrors, b => this.GuardFence(b))
          .DoAwait(DoType.MapErrors, b => this.CheckAttempt(b, attemptId, attemptRequired))
          .DoAwait(
            DoType.MapErrors,
            b =>
            {
              if (
                b.Principal.Status.Status != BookStatus.Recovering
                || b.Principal.Complete.BookingNumber != null
              )
              {
                var r = new InvalidBookingOperationException(
                  "Recover-revert requires an uncaptured booking in 'Recovering' Status",
                  b.Principal.Status.Status,
                  BookingOperations.RecoverRevert
                );
                return Task.FromResult((Result<int>)r);
              }

              var reason = policy.Exhausted(b.Principal, this.Clock.GetUtcNow(), countRetries: true);
              if (reason != null)
              {
                var r = new RecoveryRetriesExhaustedException(
                  id.ToString(),
                  b.Principal.RecoveryRetries,
                  policy.MaxRetries,
                  reason.Value
                );
                return Task.FromResult((Result<int>)r);
              }

              return Task.FromResult((Result<int>)0);
            }
          )
          .DoAwait(DoType.MapErrors, b => this.BeginCardVoid(b, c => toVoid = c))
          .ThenAwait(_ => repo.IncrementRecoveryRetries(id))
          .NullToError(id.ToString())
          .ThenAwait(_ =>
            repo.Update(
              null,
              id,
              new BookingStatus() { Status = BookStatus.Pending, CompletedAt = null },
              null,
              null
            )
          )
      )
      .DoAwait(DoType.Ignore, _ => cdcRepository.Add("update"))
      .DoAwait(DoType.Ignore, _ => this.VoidAfterCommit(toVoid));
  }

  // ExpireRecovery ends every RECYCLED booking (parked in Recovering at least
  // once, now back in Pending waiting for a seat) whose recovery window or
  // departure lead has run out, as Duplicate — the same refund the recoverer's
  // markDuplicate takes for an exhausted Recovering booking. Without it a
  // recycled booking that never finds a seat sits in Pending until the
  // post-departure refund. The retry cap is NOT applied: the last allowed
  // recycle may still be bought until the clock runs out. Each booking is
  // re-checked inside its own Duplicate transaction, so one the reserver picks
  // up meanwhile (Pending -> Buying) is skipped, never refunded under it.
  // Every candidate is visited (paged), never just the first page: the search
  // orders by travel date descending, so a capped single page would starve
  // the most urgent (soonest-departing) bookings. Returns the bookings it ended.
  public async Task<Result<IEnumerable<BookingPrincipal>>> ExpireRecovery(RecoveryPolicy policy, IReadOnlySet<Guid>? excluded = null)
  {
    var expired = new List<BookingPrincipal>();
    // rows that stay in the Pending+Recycled set (not yet exhausted, or
    // refused); an ended row leaves the set, so it must not advance the skip
    var kept = 0;
    for (var pageNo = 0; pageNo < ExpireMaxPages; pageNo++)
    {
      var pageR = await repo.Search(
        new BookingSearch
        {
          Status = BookStatus.Pending,
          Recycled = true,
          Limit = this.ExpirePageSize,
          Skip = kept,
        }
      );
      if (!pageR.IsSuccess())
        return pageR.FailureOrDefault();
      var page = pageR.SuccessOrDefault().ToArray();

      foreach (var c in page)
      {
        if (excluded?.Contains(c.Id) != true && await this.TryExpire(c, policy) is { } p)
          expired.Add(p);
        else
          kept++;
      }
      if (page.Length < this.ExpirePageSize)
        break;
    }
    return expired;
  }

  // page size of the ExpireRecovery walk (overridable for tests)
  public int ExpirePageSize { get; init; } = 500;

  private const int ExpireMaxPages = 100;

  // ends one recycled Pending booking as Duplicate if its budget ran out;
  // null when it still has budget or the guarded transition was refused
  private async Task<BookingPrincipal?> TryExpire(BookingPrincipal c, RecoveryPolicy policy)
  {
    if (policy.Exhausted(c, this.Clock.GetUtcNow(), countRetries: false) == null)
      return null;

    var r = await this.DuplicateWhen(
      c.Id,
      b =>
        b.Principal.Status.Status == BookStatus.Pending
        && b.Principal.Complete.BookingNumber == null
        && b.Principal.Status.FirstRecoveringAt != null
        && policy.Exhausted(b.Principal, this.Clock.GetUtcNow(), countRetries: false) != null,
      "Expiring recovery requires an uncaptured recycled booking in 'Pending' Status past its recovery window",
      MultiSlotBooking.IsFeature(c) ? c.BuyAttemptId : null,
      MultiSlotBooking.IsFeature(c)
    );
    if (r.IsSuccess() && r.SuccessOrDefault() is { } p)
    {
      logger.LogInformation(
        "Recovery window over for recycled Booking '{Id}', ended as Duplicate",
        c.Id
      );
      return p;
    }
    logger.LogWarning(
      r.FailureOrDefault(),
      "Skipped recovery expiry for Booking '{Id}' (state changed under us?)",
      c.Id
    );
    return null;
  }

  // This parks a buying booking whose purchase hit a KTMB conflict (e.g.
  // duplicate passport) until the recoverer resolves it. Wrapped in a
  // transaction so the guard read cannot go stale against a concurrent
  // transition (a blind write here could overwrite a terminal status)
  public Task<Result<BookingPrincipal?>> Recovering(Guid id, Guid? attemptId = null, bool attemptRequired = false)
  {
    return transaction.StartReadCommitted(
      () =>
        repo.GetForTransition(null, id)
          .NullToError(id.ToString())
          .DoAwait(
            DoType.MapErrors,
            b =>
            {
              if (b.Principal.Status.Status == BookStatus.Buying)
                return Task.FromResult((Result<int>)0);
              var r = new InvalidBookingOperationException(
                "Recovering requires booking to be in 'Buying' Status",
                b.Principal.Status.Status,
                BookingOperations.Recover
              );
              return Task.FromResult((Result<int>)r);
            }
          )
          .DoAwait(DoType.MapErrors, b => this.CheckAttempt(b, attemptId, attemptRequired))
          .ThenAwait(_ =>
            repo.Update(
              null,
              id,
              new BookingStatus() { Status = BookStatus.Recovering, CompletedAt = null },
              null,
              null
            )
          )
    );
  }

  // This parks a booking that automation must never touch (e.g. ledger moved
  // but status inconsistent); a human resolves it out-of-band. Wrapped in a
  // transaction so the guard read cannot go stale against a concurrent
  // transition (a blind write here could resurrect a refunded booking into
  // a refund-eligible state and double-refund the pooled reserve)
  public async Task<Result<BookingPrincipal?>> ManualIntervention(
    Guid id,
    Guid? attemptId = null,
    bool attemptRequired = false,
    BookStatus? expectedStatus = null
  )
  {
    // The transaction reads the booking BEFORE it takes the per-user lock, so a recycle that commits in between makes
    // PostgreSQL refuse the lock (40001). That is not a failure: run again, and the fresh snapshot then decides
    // (a status that moved on is the 409 stale_status).
    var result = await this.ManualInterventionOnce(id, attemptId, attemptRequired, expectedStatus);
    for (var retry = 0; retry < 3 && result.IsFailure() && IsSerializationFailure(result.FailureOrDefault()); retry++)
    {
      repo.ForgetTracked();
      result = await this.ManualInterventionOnce(id, attemptId, attemptRequired, expectedStatus);
    }
    return result;
  }

  // The transaction reads before it takes the per-user lock, so a concurrent writer that commits in between makes
  // PostgreSQL refuse the lock (40001). That is not a failure: run again on a fresh snapshot. Still refused after a few
  // tries = busy: a retryable 503 (never the raw database error).
  private async Task<Result<T>> RetrySerialization<T>(Func<Task<Result<T>>> run)
  {
    var result = await run();
    for (var retry = 0; retry < 3 && result.IsFailure() && IsSerializationFailure(result.FailureOrDefault()); retry++)
    {
      repo.ForgetTracked();
      result = await run();
    }
    return result.IsFailure() && IsSerializationFailure(result.FailureOrDefault())
      ? new Domain.Card.CardOperationException(
        Domain.Card.CardFailureKind.Unavailable,
        Domain.Card.CardCodes.DependencyUnavailable,
        "The system is busy: try again shortly"
      )
      : result;
  }

  private static bool IsSerializationFailure(Exception? e)
  {
    for (var x = e; x != null; x = x.InnerException)
      if (x is System.Data.Common.DbException { SqlState: "40001" })
        return true;
    return false;
  }

  private Task<Result<BookingPrincipal?>> ManualInterventionOnce(
    Guid id,
    Guid? attemptId,
    bool attemptRequired,
    BookStatus? expectedStatus
  )
  {
    TimeOnly? previousPin = null;
    return transaction.StartReadCommitted(
      () =>
        repo.GetForTransition(null, id)
          .NullToError(id.ToString())
          .DoAwait(
            DoType.MapErrors,
            b =>
            {
              var status = b.Principal.Status.Status;
              // decided for another status: always the 409 (even when the booking has since reached an end state)
              if (expectedStatus != null && status != expectedStatus)
                return Task.FromResult((Result<int>)StaleStatus());
              if (
                status
                is not (
                  BookStatus.Completed
                  or BookStatus.Cancelled
                  or BookStatus.Refunded
                  or BookStatus.Terminated
                  or BookStatus.Duplicate
                  // an unpaid PayNow booking was never queued: its order expires or is paid, nothing to park
                  or BookStatus.AwaitingPayment
                )
              )
                return Task.FromResult((Result<int>)0);
              var r = new InvalidBookingOperationException(
                "Manual intervention requires booking to be in a non-terminal Status",
                status,
                BookingOperations.ManualIntervention
              );
              return Task.FromResult((Result<int>)r);
            }
          )
          .DoAwait(DoType.MapErrors, b => this.CheckAttempt(b, attemptId, attemptRequired))
          // the status tin decided this for: re-read AFTER the per-user lock CheckAttempt took (card bookings), in
          // this same transaction, so a booking that moved on meanwhile is a 409 and nothing is parked
          .DoAwait(DoType.MapErrors, _ => this.CheckExpectedStatus(id, expectedStatus))
          .ThenAwait(b =>
          {
            previousPin = b.Principal.PartyPinnedTime;
            return repo.Update(
              null,
              id,
              new BookingStatus() { Status = BookStatus.RequireManualIntervention, CompletedAt = null },
              null,
              null
            );
          })
          // Error if Null
          .NullToError(id.ToString())
          // Re-retrieve full booking (with user) for the notification
          .ThenAwait(x => repo.Get(null, x.Id))
      )
      .NullToError(id.ToString())
      .DoAwait(DoType.Ignore, x => MultiSlotBooking.IsFeature(x.Principal)
        && x.Principal.PartyPinnedTime != previousPin
          ? cdcRepository.Add("pin") : Task.FromResult(new Unit().ToResult()))
      .DoAwait(DoType.Ignore, x => notificationService.NotifyBookingManualIntervention(x)
        .Match(s =>
          {
            logger.LogInformation("Notify booking manual intervention successfully");
            return s;
          },
          exception =>
          {
            logger.LogError(exception, "Failed to notify booking manual intervention");
            return new Unit();
          }), Errors.MapNone)
      .Then(BookingPrincipal? (x) => x.Principal, Errors.MapNone);
  }

  // This marks the ticket in the bought status, need to move $$
  // CompleteNoCollect is a deliberate ADMIN BYPASS for resolving older/corrupted
  // RequireManualIntervention bookings: it delivers an admin-supplied ticket and
  // marks the booking Completed but does NO BookEnd and writes NO ledger row, so
  // the held BookingReserve is left untouched — the ledger is knowingly left
  // inconsistent and is reconciled MANUALLY afterwards (per the operator's
  // decision; see the money-flow note below).
  //
  // KNOWN CAVEAT (accepted): a Completed booking normally implies its reserve was
  // collected, and Terminate assumes that. A CompleteNoCollect booking violates
  // that invariant (reserve still held), so a subsequent Terminate on it would
  // fabricate a refund + strand the reserve. This is tolerated because it is an
  // admin-only bypass for edge/corrupted bookings whose ledger is patched by hand;
  // do NOT extend this method to normal flows.
  //
  // Unlike the other guards it intentionally does NOT require BookingNumber==null:
  // the corrupted bookings this fixes may already carry a (stale) captured ticket,
  // and since no money moves there is no double-collect risk in overwriting it.
  // Guarded to the RequireManualIntervention parking state only.
  public Task<Result<BookingPrincipal?>> CompleteNoCollect(Guid id,
    string bookingNo,
    string ticketNo,
    Stream file)
  {
    return this.StoreTicket(file)
      .ThenAwait(fileId => this.TxDropBlob(fileId, 
          () =>
            repo.GetForTransition(null, id)
              .NullToError(id.ToString())
              // a card booking is completed through Complete (it captures the money); this bypass is wallet-only
              .DoAwait(DoType.MapErrors, b => Task.FromResult<Result<int>>(MultiSlotBooking.IsFeature(b.Principal)
                ? MultiSlotBooking.Refuse("payment_method_unavailable",
                  "Multi-slot and party bookings require verified completion with card settlement") : 0))
              .DoAwait(DoType.MapErrors, b => WalletOnly(b, BookingOperations.CompleteNoCollect))
              .DoAwait(
                DoType.MapErrors,
                b =>
                {
                  if (b.Principal.Status.Status == BookStatus.RequireManualIntervention)
                    return Task.FromResult((Result<int>)0);
                  var r = new InvalidBookingOperationException(
                    "Complete-without-collect requires a booking in 'RequireManualIntervention' Status",
                    b.Principal.Status.Status,
                    BookingOperations.CompleteNoCollect
                  );
                  return Task.FromResult((Result<int>)r);
                }
              )
              // deliberately NO BookEnd and NO transaction row: the reserve stays
              // held for manual settlement (per the admin's chosen resolution)
              .ThenAwait(_ =>
                repo.Update(
                  null,
                  id,
                  new BookingStatus
                  {
                    Status = BookStatus.Completed,
                    CompletedAt = this.Clock.GetUtcNow(),
                  },
                  null,
                  new BookingComplete
                  {
                    Ticket = fileId,
                    BookingNumber = bookingNo,
                    TicketNumber = ticketNo,
                  }
                )
              )
              .NullToError(id.ToString())
              .ThenAwait(x => repo.Get(null, x.Id))
        )
      )
      .NullToError(id.ToString())
      .DoAwait(DoType.Ignore, _ => cdcRepository.Add("reserve"))
      .DoAwait(DoType.Ignore, x => notificationService.NotifyBookingCompleted(x)
          .Match(s => s,
            exception =>
            {
              logger.LogError(exception, "Failed to notify booking completed (no-collect)");
              return new Unit();
            }), Errors.MapNone)
      .Then(BookingPrincipal? (x) => x.Principal, Errors.MapNone);
  }

  public Task<Result<BookingPrincipal?>> Complete(Guid id,
    string bookingNo,
    string ticketNo,
    Stream file,
    BookingKtmbCost? ktmbCost = null,
    Guid? attemptId = null,
    bool attemptRequired = false)
    => this.CompleteTicket(id, bookingNo, ticketNo, file, ktmbCost, attemptId, attemptRequired, null, null);

  public async Task<Result<BookingPrincipal?>> CompleteForAttempt(Guid id, string bookingNo, string ticketNo,
    Stream file, BookingKtmbCost? ktmbCost, Guid? attemptId, bool attemptRequired, TimeOnly? train, Guid? payToken)
  {
    // Evidence is its own committed transaction. A stale or terminal completion
    // must leave the ticket observation intact while changing no booking/charge.
    var peek = await repo.Get(null, id);
    if (peek.IsFailure())
      return peek.FailureOrDefault()!;
    if (peek.SuccessOrDefault() is { } b && MultiSlotBooking.IsFeature(b.Principal)
      && attemptId is { } attempt && train is { } ticketTime)
    {
      var evidence = await this.RecordAttemptEvidence(id, attempt, payToken,
        new BookingAttemptEvidenceRequest(ticketTime, bookingNo, ticketNo,
          attemptRequired && payToken != null ? "verified" : "observed"));
      if (evidence.IsFailure())
        return evidence.FailureOrDefault()!;
    }
    return await this.CompleteTicket(id, bookingNo, ticketNo, file, ktmbCost, attemptId, attemptRequired, train, payToken);
  }

  private Task<Result<BookingPrincipal?>> CompleteTicket(Guid id, string bookingNo, string ticketNo,
    Stream file, BookingKtmbCost? ktmbCost, Guid? attemptId, bool attemptRequired, TimeOnly? train, Guid? payToken)
  {
    // card booking: the charge of THIS buy attempt flips to Capturing in this transaction; the gateway call is after
    // commit. A replacement attempt's hold found instead is claimed for voiding (never captured for this ticket).
    Domain.Card.CardCharge? toCapture = null;
    Domain.Card.CardCharge? toVoidLate = null;
    var walletBooking = false;
    return this.StoreTicket(file)
      .ThenAwait(fileId => this.TxDropBlob(fileId, 
          () =>
            // get booking
            repo.GetForTransition(null, id)
              // error if null
              .NullToError(id.ToString())
              .DoAwait(DoType.MapErrors, b => MultiSlotBooking.IsFeature(b.Principal) && attemptRequired
                ? this.CheckAttempt(b, attemptId, true) : Task.FromResult<Result<int>>(0))
              // block completing from terminal/parked states or a booking that
              // already captured a ticket: the reserve is pooled per-wallet, so a
              // second collect would silently take other bookings' holds
              .DoAwait(
                DoType.MapErrors,
                b =>
                {
                  if (
                    b.Principal.Status.Status
                      is BookStatus.Pending
                        or BookStatus.Buying
                        or BookStatus.Recovering
                        or BookStatus.RequireManualIntervention
                    && b.Principal.Complete.BookingNumber == null
                  )
                    return Task.FromResult((Result<int>)0);
                  var r = new InvalidBookingOperationException(
                    "Completion requires an uncompleted booking in 'Pending', 'Buying', 'Recovering' or 'RequireManualIntervention' Status",
                    b.Principal.Status.Status,
                    BookingOperations.Complete
                  );
                  return Task.FromResult((Result<int>)r);
                }
              )
              .DoAwait(DoType.MapErrors, _ => repo.CheckFeatureCompletion(id, train,
                bookingNo, ticketNo, attemptId, payToken, attemptRequired))
              // move the money: a card booking moves NO wallet money; its authorisation becomes Capturing
              // in this same transaction (under the per-user lock), so "ticket delivered" and "capture owed" commit together
              .DoAwait(
                DoType.MapErrors,
                b =>
                  (walletBooking = IsWallet(b)) == false
                    // a PayNow booking was paid up front: delivering the ticket moves no money
                    ? IsCard(b)
                      ? this.BeginCardCapture(b, MultiSlotBooking.IsFeature(b.Principal)
                        ? b.Principal.BuyAttemptId : attemptId, attemptRequired, c => toCapture = c, v => toVoidLate = v)
                      : Task.FromResult((Result<int>)0)
                    // the user row BEFORE the wallet row, like the purchase and prioritize: the ticket attach below
                    // takes the user row too, and Wallets-then-Users here would deadlock with them (40P01)
                    : repo
                      .LockUser(b.Principal.UserId)
                      .ThenAwait(_ =>
                        walletRepo
                          .BookEnd(b.Wallet.Id, 0, b.Transaction.Record.Amount)
                          .NullToError(b.Wallet.Id.ToString())
                      )
                      .Then(_ => 0, Errors.MapNone)
              )
              // Create transaction from original transaction and booking
              .ThenAwait(b =>
                !IsWallet(b)
                  ? Task.FromResult(b.Transaction.ToResult())
                  : transactionRepo.Create(
                    b.Wallet.Id,
                    transactionGenerator.CompleteBooking(b.Transaction.Record, b.Principal.Record)
                  )
              )
              // Update booking
              .ThenAwait(x =>
                repo.Update(
                  null,
                  id,
                  new BookingStatus
                  {
                    Status = BookStatus.Completed,
                    CompletedAt = this.Clock.GetUtcNow(),
                  },
                  null,
                  new BookingComplete
                  {
                    Ticket = fileId,
                    BookingNumber = bookingNo,
                    TicketNumber = ticketNo,
                    // what tin actually paid KTMB, when the caller knows it
                    // (old clients omit it — the backfill records it later)
                    KtmbAmount = ktmbCost?.Amount,
                    KtmbCurrency = ktmbCost?.Currency,
                  }
                )
              )
              // Error if Null
              .NullToError(id.ToString())
              // Re-retrieve full booking
              .ThenAwait(x => repo.Get(null, x.Id)),
          () => walletBooking
        )
      )
      .NullToError(id.ToString())
      // after the commit: the gateway capture (idempotent request id; the worker finishes it after a crash)
      .DoAwait(DoType.Ignore, async _ =>
      {
        if (toCapture != null && settlement != null)
          await settlement.Capture(toCapture);
        if (toVoidLate != null && settlement != null)
          await settlement.Void(toVoidLate);
        return new Unit().ToResult();
      })
      .DoAwait(DoType.Ignore, _ => cdcRepository.Add("reserve"))
      .DoAwait(DoType.Ignore, x => notificationService.NotifyBookingCompleted(x)
          .Match(s => s,
            exception =>
            {
              logger.LogError(exception, "Failed to notify booking completed");
              return new Unit();
            }), Errors.MapNone)
      .Then(BookingPrincipal? (x) => x.Principal, Errors.MapNone);

  }

  // The tin backfill: record what was ACTUALLY paid to KTMB for an already-
  // Completed booking. Idempotent by design — the amount is a fact about the
  // KTMB purchase, so once recorded the existing values are returned as-is
  // and a retried backfill can never rewrite history. The guard read and the
  // write run in ONE transaction so a concurrent recording cannot interleave
  // between check and write.
  public Task<Result<BookingKtmbCost?>> RecordKtmbActualCost(Guid id, BookingKtmbCost cost)
  {
    return transaction.StartReadCommitted(
      () =>
        repo.GetForTransition(null, id)
          .ThenAwait(b =>
          {
            if (b == null)
              return Task.FromResult((Result<BookingKtmbCost?>)(BookingKtmbCost?)null);

            var existing = b.Principal.Complete;
            // already recorded: report the stored values as success without
            // overwriting (KtmbCurrency is always set alongside KtmbAmount)
            if (existing.KtmbAmount != null)
              return Task.FromResult(
                (Result<BookingKtmbCost?>)
                  new BookingKtmbCost
                  {
                    Amount = existing.KtmbAmount.Value,
                    Currency = existing.KtmbCurrency!,
                  }
              );

            // an actual paid amount only exists once the ticket was bought —
            // the worklist pages Completed and Terminated bookings (a
            // terminated booking WAS bought before KTMB refunded it), so
            // anything else is a caller error, not a backfill
            if (b.Principal.Status.Status is not (BookStatus.Completed or BookStatus.Terminated))
            {
              var r = new InvalidBookingOperationException(
                "Recording the actual KTMB cost requires a booking in 'Completed' or 'Terminated' Status",
                b.Principal.Status.Status,
                BookingOperations.RecordKtmbCost
              );
              return Task.FromResult((Result<BookingKtmbCost?>)r);
            }

            return repo.Update(
                null,
                id,
                null,
                null,
                existing with { KtmbAmount = cost.Amount, KtmbCurrency = cost.Currency }
              )
              .NullToError(id.ToString())
              .Then(BookingKtmbCost? (_) => cost, Errors.MapNone);
          })
    );
  }

  public Task<Result<IEnumerable<BookingKtmbCostMissing>>> ListMissingKtmbActualCost(
    BookStatus status,
    int limit,
    int skip
  )
  {
    return repo.ListMissingKtmbCost(status, limit, skip);
  }

  // Capture what KTMB ACTUALLY refunded when the booking was terminated
  // (tin's terminator sends the exact amount from KTMB's GetRefundPolicy; the
  // backfill records it for historical terminations). Unlike the actual-cost
  // capture this is an UPSERT — the refund is re-derivable from KTMB, so a
  // repeated capture simply overwrites the stored values. No status guard:
  // the wire contract pins 200 on success / 404 on unknown booking only, and
  // the terminator may capture while the termination is still settling. The
  // read and the write run in ONE transaction, mirroring the cost capture.
  public Task<Result<BookingKtmbRefund?>> RecordKtmbRefund(Guid id, BookingKtmbRefund refund)
  {
    // NEVER moves a card refund: a refund-policy QUOTE (or a backfill of an old termination) is not proof that KTMB
    // cancelled the ticket. Only ConfirmKtmbCancellation does that.
    return transaction.StartReadCommitted(
      () =>
        repo.GetForTransition(null, id)
          .ThenAwait(b =>
          {
            if (b == null)
              return Task.FromResult((Result<BookingKtmbRefund?>)(BookingKtmbRefund?)null);

            return repo.Update(
                null,
                id,
                null,
                null,
                b.Principal.Complete with
                {
                  KtmbRefundAmount = refund.Amount,
                  KtmbRefundCurrency = refund.Currency,
                }
              )
              .NullToError(id.ToString())
              .Then(_ => (BookingKtmbRefund?)refund, Errors.MapNone);
          })
      );
  }

  // tin's terminator reports that KTMB CONFIRMED the cancellation of this Terminated booking's ticket. For a card
  // booking this is the durable proof that makes the refund to the card payable (Due -> Requested, in one
  // transaction under the per-user lock); the gateway refund is sent after the commit and the worker finishes it
  // after a crash. Idempotent: a repeat (any attempt id) changes nothing and answers where the refund is.
  // null = no such booking. The amount KTMB refunded is a separate, optional upsert (RecordKtmbRefund).
  public async Task<Result<KtmbCancellationConfirmation?>> ConfirmKtmbCancellation(Guid id, string attemptId)
  {
    Domain.Card.CardRefund? request = null;
    var pinChanged = false;
    var result = await this.RetrySerialization(() =>
    {
      request = null;
      pinChanged = false;
      return transaction.StartReadCommitted(
        () =>
          repo.GetForTransition(null, id)
            .ThenAwait<Booking?, KtmbCancellationConfirmation?>(async b =>
            {
              // distinguishable from a missing route: a domain problem body with a stable code (404), and a wrong state
              // is a retryable 409 for tin (the producer commits Terminated before it enqueues, so it is only ever early)
              if (b == null)
                return new Domain.Card.CardOperationException(
                  Domain.Card.CardFailureKind.NotFound,
                  Domain.Card.CardCodes.BookingNotFound,
                  "Booking not found"
                );
              if (b.Principal.Status.Status != BookStatus.Terminated)
                return new Domain.Card.CardOperationException(
                  Domain.Card.CardFailureKind.Conflict,
                  Domain.Card.CardCodes.BookingNotTerminated,
                  "A KTMB cancellation can only be confirmed for a Terminated booking"
                );
              // the cancellation request is answered: the outbox stops publishing it
              if (cancellations != null)
              {
                var confirmed = await cancellations.Confirm(id);
                if (confirmed.IsFailure())
                  return confirmed.FailureOrDefault()!;
              }
              // a PayNow booking: KTMB's confirmation makes its PayNow refund payable (the sender pays it out)
              if (IsPayNow(b) && payNowRefundRows != null)
              {
                var payable = await payNowRefundRows.MakePayable(id, this.Clock.GetUtcNow().UtcDateTime);
                if (payable.IsFailure())
                  return payable.FailureOrDefault()!;
                return new KtmbCancellationConfirmation { RefundStatus = payable.Get()?.Status.ToString() };
              }
              var pin = await repo.RecomputePartyChanged(id);
              if (pin.IsFailure())
                return pin.FailureOrDefault()!;
              pinChanged = pin.Get();
              if (!IsCard(b) || cardRefunds == null)
                return new KtmbCancellationConfirmation { RefundStatus = null };
              var started = await cardRefunds.StartRequest(id, attemptId);
              if (started.IsFailure())
                return started.FailureOrDefault()!;
              request = started.SuccessOrDefault();
              var now = request ?? (await cardRefunds.ForBooking(id)).SuccessOrDefault();
              return new KtmbCancellationConfirmation { RefundStatus = now?.Status.ToString() };
            })
      );
    });
    if (result.IsSuccess() && pinChanged)
      await cdcRepository.Add("pin");
    // after the commit: the gateway refund (idempotent request id; the worker finishes it after a crash)
    if (result.IsSuccess() && request != null && cardRefunds != null)
      await cardRefunds.Send(request);
    return result;
  }

  public Task<Result<IEnumerable<BookingKtmbCostMissing>>> ListMissingKtmbRefund(
    int limit,
    int skip
  )
  {
    return repo.ListMissingKtmbRefund(limit, skip);
  }

  // The cleanup intent is made durable BEFORE the PDF is published: the final key is
  // allocated, the (grace-delayed) deletion job is recorded, and only then is the object
  // uploaded. A crash at any point therefore leaves either nothing or an object with a
  // durable job that deletes it unless a booking references it. If the intent cannot be
  // recorded, nothing is uploaded.
  private async Task<Result<string>> StoreTicket(Stream file) =>
    ticketJobs is null
      ? await fileRepo.Save(file)
      : await fileRepo.Save(file, key => ticketJobs.EnqueueOrphanCandidate(key, TimeSpan.FromMinutes(15)));

  // when the booking write is refused (erased account, lost race) the new object must not
  // linger unreferenced: with a job queue the durable job deletes it after the grace period
  // unless a booking references it by then; without one it is deleted right away
  private async Task<Result<T>> TxDropBlob<T>(string fileId, Func<Task<Result<T>>> work, Func<bool>? retryable = null)
  {
    var r = await transaction.StartReadCommitted(work);
    // a 40001 from the per-user lock is retried on a fresh snapshot, but only where re-running is a pure repeat (a wallet
    // completion): a card completion races a revert for the authorisation, and a rerun after the revert would "deliver"
    // without a capturable payment
    if (r.IsFailure() && IsSerializationFailure(r.FailureOrDefault()) && (retryable?.Invoke() ?? false))
      r = await this.RetrySerialization(() => transaction.StartReadCommitted(work));
    if (r.IsFailure() && ticketJobs is null)
      await fileRepo.Remove(fileId);
    return r;
  }

  // AttachTicket repairs the ticket artefacts of an already-Completed booking
  // (e.g. the upload was lost and the stored Ticket key dangles, or the ticket
  // was completed with the wrong file). Money moved when the booking completed,
  // so this is strictly status-preserving: NO BookEnd, NO ledger row, NO status
  // change — only the Completed row's ticket fields are touched.
  //
  // The file is saved (and its persistence verified by the storage layer)
  // BEFORE the transaction opens, exactly like Complete, so a failed upload can
  // never commit a dangling reference. Overwriting an existing non-null Ticket
  // reference is allowed — that IS the dangling-ref repair. The KTMB
  // identifiers are different: they are facts about the captured reservation,
  // so a provided bookingNo/ticketNo may only backfill a missing (null) value;
  // conflicting with an existing non-null value is refused rather than silently
  // rewriting reservation identity.
  public Task<Result<BookingPrincipal?>> AttachTicket(
    Guid id,
    string? bookingNo,
    string? ticketNo,
    Stream file,
    Func<BookingPrincipal, Task<Result<Unit>>>? inTransaction = null
  )
  {
    return this.StoreTicket(file)
      .ThenAwait(fileId => this.TxDropBlob(fileId, 
          () =>
            repo.GetForTransition(null, id)
              .NullToError(id.ToString())
              .DoAwait(
                DoType.MapErrors,
                b =>
                {
                  if (b.Principal.Status.Status != BookStatus.Completed)
                  {
                    var r = new InvalidBookingOperationException(
                      "Attaching a ticket requires a booking in 'Completed' Status",
                      b.Principal.Status.Status,
                      BookingOperations.AttachTicket
                    );
                    return Task.FromResult((Result<int>)r);
                  }

                  var existing = b.Principal.Complete;
                  var bookingNoConflicts =
                    bookingNo != null
                    && existing.BookingNumber != null
                    && bookingNo != existing.BookingNumber;
                  var ticketNoConflicts =
                    ticketNo != null
                    && existing.TicketNumber != null
                    && ticketNo != existing.TicketNumber;
                  if (bookingNoConflicts || ticketNoConflicts)
                  {
                    var r = new InvalidBookingOperationException(
                      "Attaching a ticket may only backfill missing booking/ticket numbers; it cannot overwrite existing ones with different values",
                      b.Principal.Status.Status,
                      BookingOperations.AttachTicket
                    );
                    return Task.FromResult((Result<int>)r);
                  }

                  return Task.FromResult((Result<int>)0);
                }
              )
              // no money movement and no status write: repair the ticket
              // reference and backfill any missing identifiers only (a
              // recorded actual KTMB cost is preserved untouched)
              .ThenAwait(b =>
                repo.Update(
                  null,
                  id,
                  null,
                  null,
                  b.Principal.Complete with
                  {
                    Ticket = fileId,
                    BookingNumber = b.Principal.Complete.BookingNumber ?? bookingNo,
                    TicketNumber = b.Principal.Complete.TicketNumber ?? ticketNo,
                  }
                )
              )
              // the caller's audit row, appended in this same transaction
              .ThenAwait(async updated =>
              {
                if (inTransaction == null || updated == null)
                  return (Result<BookingPrincipal?>)updated;
                var hooked = await inTransaction(updated);
                return hooked.IsFailure() ? hooked.FailureOrDefault()! : updated;
              })
        )
      )
      .DoAwait(DoType.Ignore, _ => cdcRepository.Add("update"));
  }

  // Cheap single-booking probe for the admin UI: does this booking carry a
  // ticket reference at all, and does that reference resolve to a real stored
  // object. Never serves the object — pairs with AttachTicket to find and fix
  // dangling references.
  public Task<Result<BookingTicketHealth?>> TicketHealth(Guid id)
  {
    return repo.Get(null, id)
      .ThenAwait(b =>
      {
        if (b == null)
          return Task.FromResult((Result<BookingTicketHealth?>)(BookingTicketHealth?)null);
        var key = b.Principal.Complete.Ticket;
        if (key == null)
          return Task.FromResult(
            (Result<BookingTicketHealth?>)
              new BookingTicketHealth { HasRef = false, RefValid = false }
          );
        return fileRepo
          .Exists(key)
          .Then(
            BookingTicketHealth? (exists) =>
              new BookingTicketHealth { HasRef = true, RefValid = exists },
            Errors.MapNone
          );
      });
  }

  // When user cancels the tickets before booking succeeded
  public Task<Result<BookingPrincipal?>> Cancel(string? userId, Guid id)
    => this.Cancel(userId, id, false);

  public Task<Result<BookingPrincipal?>> Cancel(string? userId, Guid id, bool acceptLoss)
  {
    // card booking: the open authorisation is CLAIMED for voiding (this exact charge) in the same transaction,
    // then cancelled at the gateway after the commit
    Domain.Card.CardCharge? toVoid = null;
    return transaction
      .StartReadCommitted(
        () =>
          repo
          // get booking
          .GetForTransition(userId, id)
            // error if null
            .NullToError(id.ToString())
            .DoAwait(DoType.MapErrors, b => this.GuardFence(b, acceptLoss))
            // block cancelling if status is NOT pending
            .DoAwait(
              DoType.MapErrors,
              b =>
              {
                if (
                  b.Principal.Status.Status == BookStatus.Pending
                  || (
                    b.Principal.Status.Status == BookStatus.RequireManualIntervention
                    && b.Principal.Complete.BookingNumber == null
                  )
                )
                  return Task.FromResult((Result<int>)0);
                var r = new InvalidBookingOperationException(
                  "Cancellation requires an uncaptured booking in 'Pending' or 'RequireManualIntervention' Status",
                  b.Principal.Status.Status,
                  BookingOperations.Cancel
                );
                return Task.FromResult((Result<int>)r);
              }
            )
            .DoAwait(DoType.MapErrors, b => this.BeginCardVoid(b, c => toVoid = c))
            // move the money
            .DoAwait(
              DoType.MapErrors,
              b =>
                // a queued card booking was never charged: nothing to release (D7)
                !IsWallet(b)
                  ? Task.FromResult(b.Wallet.ToResult())
                  : walletRepo
                    .BookEnd(b.Wallet.Id, b.Transaction.Record.Amount, 0)
                    .NullToError(b.Wallet.Id.ToString())
            )
            // Create transaction
            .DoAwait(
              DoType.MapErrors,
              b =>
                !IsWallet(b)
                  ? Task.FromResult(b.Transaction.ToResult())
                  : transactionRepo.Create(
                    b.Wallet.Id,
                    transactionGenerator.CancelBooking(b.Transaction.Record, b.Principal.Record)
                  )
            )
            // return the priority fee: the user backed out before delivery,
            // so the paid-for queue jump was never consumed
            .DoAwait(DoType.MapErrors, this.RefundPriorityFeeIfAny)
            // a PayNow booking paid up front: it is owed everything it paid (ticket + priority fee)
            .DoAwait(DoType.MapErrors, b => this.OwePayNow(b, null, Domain.PayNow.PayNowRefundReason.Cancelled))
            // update the booking
            .ThenAwait(x =>
              repo.Update(
                userId,
                id,
                new BookingStatus { Status = BookStatus.Cancelled, CompletedAt = this.Clock.GetUtcNow() },
                null,
                null
              )
            )
            // Error if Null
            .NullToError(id.ToString())
            // Re-retrieve full booking
            .ThenAwait(x => repo.Get(null, x.Id))
      )
      .NullToError(id.ToString())
      .DoAwait(DoType.Ignore, _ => this.VoidAfterCommit(toVoid))
      .DoAwait(DoType.Ignore, _ => cdcRepository.Add("reserve"))
      .DoAwait(DoType.Ignore, x => notificationService.NotifyBookingCancelled(x)
        .Match(s =>
          {
            logger.LogInformation("Notify booking cancelled successfully");
            return s;
          },
          exception =>
          {
            logger.LogError(exception, "Failed to notify booking cancelled");
            return new Unit();
          }), Errors.MapNone)
      .Then(BookingPrincipal? (x) => x.Principal, Errors.MapNone);
  }

  // When the recoverer confirms the user already holds this ticket via another
  // channel: full refund (same money flow as Cancel), terminal 'Duplicate' status
  public Task<Result<BookingPrincipal?>> Duplicate(Guid id, Guid? attemptId = null, bool attemptRequired = false) =>
    this.DuplicateWhen(
      id,
      b =>
        b.Principal.Status.Status
          is BookStatus.Recovering
            or BookStatus.RequireManualIntervention
        && b.Principal.Complete.BookingNumber == null,
      "Marking duplicate requires an uncompleted booking in 'Recovering' or 'RequireManualIntervention' Status",
      attemptId,
      attemptRequired
    );

  // the Duplicate money flow behind a caller-supplied guard, evaluated inside
  // the transaction against the freshly read booking
  private Task<Result<BookingPrincipal?>> DuplicateWhen(
    Guid id,
    Func<Booking, bool> allowed,
    string refusal,
    Guid? attemptId = null,
    bool attemptRequired = false
  )
  {
    // card booking: the open authorisation is CLAIMED for voiding (this exact charge) in the same transaction,
    // then cancelled at the gateway after the commit
    Domain.Card.CardCharge? toVoid = null;
    return transaction
      .StartReadCommitted(
        () =>
          repo
          // get booking
          .GetForTransition(null, id)
            // error if null
            .NullToError(id.ToString())
            .DoAwait(DoType.MapErrors, b => this.GuardFence(b))
            // block marking duplicate unless recovering (automated) or parked for
            // manual intervention (human-approved refund); a booking that already
            // captured a ticket has collected its reserve and must never be refunded
            .DoAwait(
              DoType.MapErrors,
              b =>
              {
                if (allowed(b))
                  return Task.FromResult((Result<int>)0);
                var r = new InvalidBookingOperationException(
                  refusal,
                  b.Principal.Status.Status,
                  BookingOperations.Duplicate
                );
                return Task.FromResult((Result<int>)r);
              }
            )
            .DoAwait(DoType.MapErrors, b => this.CheckAttempt(b, attemptId, attemptRequired))
            .DoAwait(DoType.MapErrors, b => this.BeginCardVoid(b, c => toVoid = c))
            // move the money
            .DoAwait(
              DoType.MapErrors,
              b =>
                !IsWallet(b)
                  ? Task.FromResult(b.Wallet.ToResult())
                  : walletRepo
                    .BookEnd(b.Wallet.Id, b.Transaction.Record.Amount, 0)
                    .NullToError(b.Wallet.Id.ToString())
            )
            // Create transaction
            .DoAwait(
              DoType.MapErrors,
              b =>
                !IsWallet(b)
                  ? Task.FromResult(b.Transaction.ToResult())
                  : transactionRepo.Create(
                    b.Wallet.Id,
                    transactionGenerator.DuplicateBooking(b.Transaction.Record, b.Principal.Record)
                  )
            )
            // return the priority fee: no ticket was delivered by us, so the
            // paid-for queue jump was never consumed — same policy as Refund
            // and Cancel (Duplicate is terminal; keeping the fee would be a
            // silent, unledgered retention)
            .DoAwait(DoType.MapErrors, this.RefundPriorityFeeIfAny)
            // a PayNow booking paid up front: it is owed everything it paid (ticket + priority fee)
            .DoAwait(DoType.MapErrors, b => this.OwePayNow(b, null, Domain.PayNow.PayNowRefundReason.Duplicate))
            // update the booking
            .ThenAwait(x =>
              repo.Update(
                null,
                id,
                new BookingStatus { Status = BookStatus.Duplicate, CompletedAt = this.Clock.GetUtcNow() },
                null,
                null
              )
            )
            // Error if Null
            .NullToError(id.ToString())
            // Re-retrieve full booking
            .ThenAwait(x => repo.Get(null, x.Id))
      )
      .NullToError(id.ToString())
      .DoAwait(DoType.Ignore, _ => cdcRepository.Add("reserve"))
      .DoAwait(DoType.Ignore, _ => this.VoidAfterCommit(toVoid))
      .DoAwait(DoType.Ignore, x => notificationService.NotifyBookingDuplicate(x)
        .Match(s =>
          {
            logger.LogInformation("Notify booking duplicate successfully");
            return s;
          },
          exception =>
          {
            logger.LogError(exception, "Failed to notify booking duplicate");
            return new Unit();
          }), Errors.MapNone)
      .Then(BookingPrincipal? (x) => x.Principal, Errors.MapNone);
  }

  // When users cancel the tickets after booking succeeded
  public Task<Result<BookingPrincipal>> Terminate(string? userId, Guid id, DateTime referenceTime)
  {
    // card booking: the refund due (total - termination fee) is recorded in THIS transaction
    Domain.Card.CardRefund? due = null;
    return this.RetrySerialization(() =>
      {
        due = null;
        return transaction.StartReadCommitted(
        () =>
          repo
          // get booking
          .GetForTransition(userId, id)
            // error if null
            .NullToError(id.ToString())
            // block terminating if status is NOT complete
            .DoAwait(
              DoType.MapErrors,
              b =>
              {
                if (b.Principal.Status.Status == BookStatus.Completed)
                  return Task.FromResult((Result<int>)0);
                var r = new InvalidBookingOperationException(
                  "Termination require booking to be in 'Completed' Status",
                  b.Principal.Status.Status,
                  BookingOperations.Terminate
                );
                return Task.FromResult((Result<int>)r);
              }
            )
            // block terminating if ticket is 30 min before departure
            .DoAwait(
              DoType.MapErrors,
              b =>
              {
                var tz = TimeZoneInfo.FindSystemTimeZoneById("Asia/Singapore");
                var t = b.Principal.Record.Date.ToZonedDateTime(b.Principal.Record.Time, tz);
                if (referenceTime < t)
                  return Task.FromResult((Result<int>)0);
                var r = new InvalidBookingOperationException(
                  $"Cannot terminate booking past buffer time before departure",
                  b.Principal.Status.Status,
                  BookingOperations.Terminate
                );
                return Task.FromResult((Result<int>)r);
              }
            )
            // the fee engine decides the termination penalty; the refund is
            // the remainder — computed ONCE so the wallet movement and the
            // ledger description always agree
            .ThenAwait(b =>
              feeCalculator
                .Compute(FeeType.Termination, b.Transaction.Record.Amount)
                .Then(
                  fee => (Booking: b, Fee: fee, Refund: b.Transaction.Record.Amount - fee),
                  Errors.MapNone
                )
            )
            // move the money: a card booking refunds to the CARD after KTMB confirms (nothing to the wallet)
            .DoAwait(
              DoType.MapErrors,
              t =>
                IsCard(t.Booking)
                  ? this.RecordCardRefundDue(t.Booking, t.Refund, r => due = r)
                // a PayNow booking is owed the same amount by PayNow transfer, sent once KTMB confirms the cancel
                : IsPayNow(t.Booking)
                  ? this.OwePayNow(t.Booking, t.Refund, Domain.PayNow.PayNowRefundReason.Terminated)
                  : walletRepo
                    .Deposit(t.Booking.Wallet.Id, t.Refund)
                    .NullToError(t.Booking.Wallet.Id.ToString())
                    .Then(_ => 0, Errors.MapNone)
            )
            // card booking: the cancellation request is committed WITH the status change, so a crash before tin hears
            // of it can never strand a Terminated booking (the worker publishes it again until tin confirms)
            .DoAwait(
              DoType.MapErrors,
              async t =>
              {
                if (IsWallet(t.Booking) || cancellations == null)
                  return (Result<int>)0;
                var recorded = await cancellations.Record(id);
                return recorded.IsFailure() ? recorded.FailureOrDefault()! : 0;
              }
            )
            // Create transaction
            .DoAwait(
              DoType.MapErrors,
              t =>
                !IsWallet(t.Booking)
                  ? Task.FromResult(t.Booking.Transaction.ToResult())
                  : transactionRepo.Create(
                    t.Booking.Wallet.Id,
                    transactionGenerator.TerminateBooking(t.Booking.Principal.Record, t.Refund, t.Fee)
                  )
            )
            // update the booking
            .ThenAwait(x =>
              repo.Update(
                userId,
                id,
                new BookingStatus { Status = BookStatus.Terminated, CompletedAt = this.Clock.GetUtcNow() },
                null,
                null
              )
            )
            // Error if Null
            .NullToError(id.ToString())
            // Re-retrieve full booking
            .ThenAwait(x => repo.Get(null, x.Id))
        );
      })
      .NullToError(id.ToString())
      // terminate the booking in KTMB through tin (a card booking's request is also durable: see the outbox)
      .DoAwait(DoType.Ignore, b => this.PublishCancellation(b))
      .DoAwait(DoType.Ignore, _ => cdcRepository.Add("reserve"))
      .DoAwait(
        DoType.Ignore,
        async b =>
        {
          if (IsCard(b))
          {
            if (due != null && cardRefunds != null)
              await cardRefunds.NotifyTerminated(b, due);
            return new Unit().ToResult();
          }
          // a PayNow booking hears from the refund instead (the PayNow refund email names the amount sent)
          if (IsPayNow(b))
            return new Unit().ToResult();
          return await notificationService.NotifyBookingTerminated(b);
        },
        Errors.MapNone
      )
      .Then(x => x.Principal, Errors.MapNone);
  }

  // after the commit: ask tin to cancel the ticket. For a card booking a failure here loses nothing (the outbox row is
  // already committed and the worker publishes it again); a wallet booking keeps the original behaviour.
  private async Task<Result<Unit>> PublishCancellation(Booking b)
  {
    var termination = new BookingTermination(b.Principal.Complete.BookingNumber!, b.Principal.Complete.TicketNumber!, b.Principal.Id);
    if (IsWallet(b) || cancellations == null)
      return await terminatorRepository.Terminate(termination);
    try
    {
      var sent = await terminatorRepository.Terminate(termination);
      if (sent.IsSuccess())
        await cancellations.Published(b.Principal.Id);
      else
        logger.LogError("The cancellation of booking {BookingId} could not be queued for tin ({Type}); the worker retries", b.Principal.Id, sent.FailureOrDefault()?.GetType().Name);
    }
    catch (Exception e)
    {
      logger.LogError("The cancellation of booking {BookingId} could not be queued for tin ({Type}); the worker retries", b.Principal.Id, e.GetType().Name);
    }
    return new Unit();
  }

  // the worker: publish again every cancellation tin has not confirmed (it dedupes by booking)
  public async Task<int> RepublishCancellations(DateTime olderThan, int limit = 50)
  {
    if (cancellations == null)
      return 0;
    var due = await cancellations.ListDue(olderThan, limit);
    if (due.IsFailure())
      return 0;
    var n = 0;
    foreach (var id in due.SuccessOrDefault()!)
    {
      try
      {
        var got = await repo.Get(null, id);
        if (got.IsFailure() || got.SuccessOrDefault() is not { } b || b.Principal.Status.Status != BookStatus.Terminated
          || b.Principal.Complete.BookingNumber == null || b.Principal.Complete.TicketNumber == null)
        {
          // nothing to cancel (no ticket was ever captured / not Terminated): do not look again soon
          await cancellations.Published(id);
          continue;
        }
        var sent = await terminatorRepository.Terminate(
          new BookingTermination(b.Principal.Complete.BookingNumber, b.Principal.Complete.TicketNumber, b.Principal.Id)
        );
        await cancellations.Published(id);
        if (sent.IsSuccess())
          n++;
      }
      catch (Exception e)
      {
        logger.LogError("Publishing the cancellation of booking {BookingId} failed ({Type})", id, e.GetType().Name);
        await cancellations.Published(id);
      }
    }
    return n;
  }

  // When the system cancels the tickets after failed
  public Task<Result<BookingPrincipal>> Refund(Guid id) => this.Refund(id, false);

  public Task<Result<BookingPrincipal>> Refund(Guid id, bool acceptLoss, Guid? attemptId = null,
    bool attemptRequired = false)
  {
    // card booking: the open authorisation is CLAIMED for voiding (this exact charge) in the same transaction,
    // then cancelled at the gateway after the commit
    Domain.Card.CardCharge? toVoid = null;
    return transaction
      .StartReadCommitted(
        () =>
          repo
          // get booking
          .GetForTransition(null, id)
            // error if null
            .NullToError(id.ToString())
            .DoAwait(DoType.MapErrors, b => this.GuardFence(b, acceptLoss))
            .DoAwait(DoType.MapErrors, b => this.GuardRefundDeadline(b, acceptLoss))
            // A deadline sweep names no attempt. The locked Pending status,
            // passed immutable deadline and fence guard already prevent a
            // sweep from touching any active purchase; explicit ids stay strict.
            .DoAwait(DoType.MapErrors, b => MultiSlotBooking.IsFeature(b.Principal) && attemptId != null
              ? this.CheckAttempt(b, attemptId, true) : Task.FromResult<Result<int>>(0))
            // block terminating if status is NOT complete
            .DoAwait(
              DoType.MapErrors,
              b =>
              {
                if (b.Principal.Status.Status == BookStatus.Pending
                  || (MultiSlotBooking.IsFeature(b.Principal) && acceptLoss
                    && b.Principal.Status.Status == BookStatus.RequireManualIntervention
                    && b.Principal.Complete.BookingNumber == null))
                  return Task.FromResult((Result<int>)0);
                var r = new InvalidBookingOperationException(
                  "Refund require booking to be in 'Pending' Status",
                  b.Principal.Status.Status,
                  BookingOperations.Refund
                );
                return Task.FromResult((Result<int>)r);
              }
            )
            .DoAwait(DoType.MapErrors, b => this.BeginCardVoid(b, c => toVoid = c))
            // move the money back to user
            .DoAwait(
              DoType.MapErrors,
              b =>
                !IsWallet(b)
                  ? Task.FromResult(b.Wallet.ToResult())
                  : walletRepo
                    .BookEnd(b.Wallet.Id, b.Transaction.Record.Amount, 0)
                    .NullToError(b.Wallet.Id.ToString())
            )
            // Create transaction
            .DoAwait(
              DoType.MapErrors,
              b =>
                !IsWallet(b)
                  ? Task.FromResult(b.Transaction.ToResult())
                  : transactionRepo.Create(
                    b.Wallet.Id,
                    transactionGenerator.RefundBooking(b.Transaction.Record, b.Principal.Record)
                  )
            )
            // return the priority fee: zinc failed to secure the ticket, so
            // the paid-for queue jump delivered nothing
            .DoAwait(DoType.MapErrors, this.RefundPriorityFeeIfAny)
            // a PayNow booking paid up front: it is owed everything it paid (ticket + priority fee)
            .DoAwait(DoType.MapErrors, b => this.OwePayNow(b, null, Domain.PayNow.PayNowRefundReason.Refunded))
            // update the booking
            .ThenAwait(x =>
              repo.Update(
                null,
                id,
                new BookingStatus { Status = BookStatus.Refunded, CompletedAt = this.Clock.GetUtcNow() },
                null,
                null
              )
            )
            // Error if Null
            .NullToError(id.ToString())
            // Re-retrieve full booking
            .ThenAwait(x => repo.Get(null, x.Id))
      )
      .NullToError(id.ToString())
      .DoAwait(DoType.Ignore, _ => cdcRepository.Add("refund"))
      .DoAwait(DoType.Ignore, _ => this.VoidAfterCommit(toVoid))
      .DoAwait(DoType.Ignore, notificationService.NotifyBookingRefunded)
      .Then(x => x.Principal, Errors.MapNone);
  }

  public Task<Result<Unit?>> Delete(string? userId, Guid id)
  {
    return repo.Delete(userId, id).DoAwait(DoType.Ignore, _ => cdcRepository.Add("reserve"));
  }

  public Task<Result<IEnumerable<BookingCount>>> Count()
  {
    var singapore = TimeZoneInfo.FindSystemTimeZoneById("Singapore");
    var now = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, singapore);
    var dateNow = DateOnly.FromDateTime(now);
    var timeNow = TimeOnly.FromDateTime(now);

    logger.LogInformation("Get booking count after {Date} {Time}", dateNow, timeNow);

    return repo.Count(dateNow, timeNow, null, null, BookingSlotRules.OpenAfterSingapore(this.Clock.GetUtcNow()));
  }

  public Task<Result<IEnumerable<BookingCount>>> Count(BookingCountSearch query)
  {
    var singapore = TimeZoneInfo.FindSystemTimeZoneById("Singapore");
    var now = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, singapore);
    var dateNow = DateOnly.FromDateTime(now);
    var timeNow = TimeOnly.FromDateTime(now);

    logger.LogInformation("Get booking count after {Date} {Time}", dateNow, timeNow);

    return repo.Count(dateNow, timeNow, query.Date, query.Direction, BookingSlotRules.OpenAfterSingapore(this.Clock.GetUtcNow()));
  }

  private static bool IsCard(Booking b) => b.Principal.PaymentMethod == PaymentMethod.Card;

  private static bool IsPayNow(Booking b) => b.Principal.PaymentMethod == PaymentMethod.PayNow;

  // only a wallet booking ever moves wallet money (card: charged at seat time; PayNow: paid up front)
  private static bool IsWallet(Booking b) => b.Principal.PaymentMethod == PaymentMethod.Wallet;

  // what a PayNow booking's order paid for it: the ticket plus the priority fee chosen at checkout
  // Records the PayNow refund a booking is owed, in the caller's transaction (no-op for any other booking; one per
  // booking). amount null = EVERYTHING this booking paid (its whole-cent share of the charge); a number = a part
  // (termination), rounded down to cents and capped at the share. Fails closed: a PayNow booking can never end
  // without its refund being recorded.
  private async Task<Result<int>> OwePayNow(Booking b, decimal? amount, Domain.PayNow.PayNowRefundReason reason)
  {
    if (!IsPayNow(b) || amount <= 0)
      return 0;
    if (payNowRefunds == null)
      return new InvalidBookingOperationException(
        "PayNow refunds are not available",
        b.Principal.Status.Status,
        BookingOperations.Refund
      );
    var owed = await payNowRefunds.Owe(b.Principal.Id, amount, reason);
    return owed.IsFailure() ? owed.FailureOrDefault()! : 0;
  }

  // a robot transition says which buy attempt it was decided for (card bookings; wallet ignores it). Decided
  // inside the booking transaction under the per-user lock: a stale item for an old attempt can never move or
  // recycle a newer attempt's live hold.
  private async Task<Result<int>> CheckAttempt(Booking b, Guid? attemptId, bool required)
  {
    if (MultiSlotBooking.IsFeature(b.Principal) && (required || attemptId != null))
      return MultiSlotBooking.CheckAttempt(b.Principal, attemptId);
    if (!IsCard(b) || settlement == null)
      return 0;
    if (attemptId == null)
      return required
        ? new Domain.Card.CardOperationException(
          Domain.Card.CardFailureKind.Conflict,
          Domain.Card.CardCodes.AttemptRequired,
          "This card booking transition requires the buy attempt id (attemptId)"
        )
        : 0;
    var current = await settlement.CurrentAttempt(b.Principal.Id);
    if (current.IsFailure())
      return current.FailureOrDefault()!;
    if (current.SuccessOrDefault()?.Id != attemptId)
      return new Domain.Card.CardOperationException(
        Domain.Card.CardFailureKind.Conflict,
        Domain.Card.CardCodes.StaleAttempt,
        "The booking has moved on to another buy attempt"
      );
    return 0;
  }

  private async Task<Result<int>> CheckExpectedStatus(Guid id, BookStatus? expected)
  {
    if (expected == null)
      return 0;
    var now = await repo.Get(null, id);
    if (now.IsFailure())
      return now.FailureOrDefault()!;
    var status = now.SuccessOrDefault()?.Principal.Status.Status;
    if (status == expected)
      return 0;
    return StaleStatus();
  }

  private static Domain.Card.CardOperationException StaleStatus() =>
    new(
      Domain.Card.CardFailureKind.Conflict,
      Domain.Card.CardCodes.StaleStatus,
      "The booking is no longer in the status this transition was decided for"
    );

  public async Task<Result<BookingPrincipal?>> MachineGet(Guid id)
  {
    var got = await repo.Get(null, id);
    if (got.IsFailure())
      return got.FailureOrDefault()!;
    var b = got.SuccessOrDefault();
    if (b == null)
      return (BookingPrincipal?)null;
    if (MultiSlotBooking.IsFeature(b.Principal) || !IsCard(b) || settlement == null)
      return b.Principal;
    var cur = await settlement.CurrentAttempt(id);
    if (cur.IsFailure())
      return cur.FailureOrDefault()!;
    var c = cur.SuccessOrDefault();
    var uncertain = c is { State: Domain.Card.CardChargeState.Authorizing or Domain.Card.CardChargeState.Unknown };
    return b.Principal with
    {
      PaymentAttemptId = c?.Id,
      PaymentAttemptUncertain = c == null ? null : uncertain,
      // when the attempt began: the earliest the gateway outcome could have become unknown (never restarts)
      PaymentAttemptUncertainAt = uncertain ? DateTime.SpecifyKind(c!.CreatedAt, DateTimeKind.Utc) : null,
    };
  }

  // inside the booking transaction: the charge becomes Capturing; a card booking without an authorised
  // charge still completes (the ticket is delivered) and is logged for the admin to chase
  private async Task<Result<int>> BeginCardCapture(
    Booking b,
    Guid? attemptId,
    bool attemptRequired,
    Action<Domain.Card.CardCharge?> keepCapture,
    Action<Domain.Card.CardCharge?> keepVoid
  )
  {
    if (settlement == null)
      return new InvalidBookingOperationException(
        "Card bookings cannot be completed: the card payment path is not available",
        b.Principal.Status.Status,
        BookingOperations.Complete
      );
    // the robot must say which buy attempt the ticket was bought for
    if (attemptRequired && attemptId == null)
      return new Domain.Card.CardOperationException(
        Domain.Card.CardFailureKind.Conflict,
        Domain.Card.CardCodes.AttemptRequired,
        "Completing a card booking requires the buy attempt id (attemptId) returned by buying"
      );
    // a completion that names no attempt must never capture whichever hold happens to be live: the ticket's attempt
    // cannot be proven, and a late ticket from attempt A would capture attempt B's authorisation (parked or not).
    // With no live charge there is nothing to capture; with one, the attempt (see the admin charge list) is required.
    if (attemptId == null)
    {
      var current = await settlement.CurrentAttempt(b.Principal.Id);
      if (current.IsFailure())
        return current.FailureOrDefault()!;
      if (current.SuccessOrDefault() != null)
        return new Domain.Card.CardOperationException(
          Domain.Card.CardFailureKind.Conflict,
          Domain.Card.CardCodes.AttemptRequired,
          "Completing a card booking that has a live payment attempt requires the attempt id (attemptId)"
        );
    }
    var started = await settlement.BeginCompletion(b.Principal.Id, attemptId);
    if (started.IsFailure())
      return started.FailureOrDefault()!;
    var claim = started.SuccessOrDefault()!;
    if (claim.Capture == null)
      logger.LogError(
        "Card booking {BookingId} delivered without a capturable payment (attempt {AttemptId}); recorded for collection",
        b.Principal.Id,
        attemptId
      );
    keepCapture(claim.Capture);
    keepVoid(claim.Void);
    return 0;
  }

  // inside the Terminate transaction: record the refund due; a card booking whose payment was not
  // captured cannot be refunded yet (the customer retries once it is)
  private async Task<Result<int>> RecordCardRefundDue(Booking b, decimal amount, Action<Domain.Card.CardRefund?> keep)
  {
    if (cardRefunds == null)
      return new InvalidBookingOperationException(
        "Card bookings cannot be terminated: the card payment path is not available",
        b.Principal.Status.Status,
        BookingOperations.Terminate
      );
    if (amount <= 0)
    {
      logger.LogWarning("Card booking {BookingId} terminated with nothing to refund", b.Principal.Id);
      return 0;
    }
    var r = await cardRefunds.RecordDue(b.Principal.Id, amount);
    if (r.IsFailure())
      return r.FailureOrDefault()!;
    if (r.SuccessOrDefault() is not { } row)
      return new InvalidBookingOperationException(
        "Termination of a card booking requires its payment to be captured",
        b.Principal.Status.Status,
        BookingOperations.Terminate
      );
    keep(row);
    return 0;
  }

  // inside the exit transaction (under the per-user lock): claim THIS booking's authorised charge for voiding,
  // so a capture can never take the same authorisation and a replacement attempt is never voided by mistake
  private async Task<Result<int>> BeginCardVoid(Booking b, Action<Domain.Card.CardCharge?> keep)
  {
    if (!IsCard(b) || settlement == null)
      return 0;
    if (MultiSlotBooking.IsFeature(b.Principal))
    {
      var current = await settlement.CurrentAttempt(b.Principal.Id);
      if (current.IsFailure())
        return current.FailureOrDefault()!;
      // Pending cancellation can race the card buyer's Open transaction,
      // before the new charge has been adopted as a buy attempt. End it now;
      // authorization adoption then loses its status guard and voids its hold.
      if (b.Principal.Status.Status != BookStatus.Pending
        && current.Get() is { } charge && charge.Id != b.Principal.BuyAttemptId)
        return MultiSlotBooking.Refuse("stale", "A different attempt owns the card authorisation");
    }
    var claimed = await settlement.BeginVoid(b.Principal.Id);
    if (claimed.IsFailure())
      return claimed.FailureOrDefault()!;
    keep(claimed.SuccessOrDefault());
    return 0;
  }

  // after the commit: cancel the claimed authorisation (the worker retries a void the gateway did not confirm)
  private async Task<Result<Unit>> VoidAfterCommit(Domain.Card.CardCharge? claimed)
  {
    if (claimed != null && settlement != null)
      await settlement.Void(claimed);
    return new Unit();
  }

  // Card bookings do not move wallet money. The wallet-only bypasses (Terminate until the card
  // refund lands, CompleteNoCollect for good) refuse a card booking instead of silently
  // corrupting the wallet reserve.
  private static Task<Result<int>> WalletOnly(Booking b, string operation)
  {
    if (IsWallet(b))
      return Task.FromResult((Result<int>)0);
    return Task.FromResult(
      (Result<int>)
        new InvalidBookingOperationException(
          IsPayNow(b) ? "This operation is not available for PayNow bookings yet" : "This operation is not available for card bookings yet",
          b.Principal.Status.Status,
          operation
        )
    );
  }

  // Returns the priority-fee snapshot to Usable with a ledger row. Runs inside
  // the caller's Refund/Cancel transaction, right after the booking-amount
  // refund, so fee and amount always move together. Terminated/Completed keep
  // the fee: the queue jump was consumed (a ticket was secured).
  private Task<Result<int>> RefundPriorityFeeIfAny(Booking b)
  {
    // a card booking never paid the fee from the wallet: it is charged with the seat; a PayNow booking paid it in
    // its order, and gets it back with the booking's PayNow refund
    if (!IsWallet(b))
      return Task.FromResult((Result<int>)0);
    if (!b.Principal.Priority || b.Principal.PriorityFee is not > 0)
      return Task.FromResult((Result<int>)0);
    var fee = b.Principal.PriorityFee.Value;
    return walletRepo
      .Deposit(b.Wallet.Id, fee)
      .NullToError(b.Wallet.Id.ToString())
      .ThenAwait(_ =>
        transactionRepo.Create(
          b.Wallet.Id,
          transactionGenerator.RefundPriorityFee(fee, b.Principal.Record)
        )
      )
      .Then(_ => 0, Errors.MapNone);
  }

  // Eligibility against the unified policy chain: the first rule whose
  // conditions match decides access, fee (flat or % of the ticket) and the
  // timeslot's slot cap; no matching rule = deny.
  //
  // Targeting roles = the TARGET user's roles ∪ their admin-granted
  // ExtraRoles, the same union pricing uses (PurchasePricingRoles): when the
  // caller IS the target their JWT roles are authoritative
  // (callerTokenRoles != null); when checked on behalf of someone else (the
  // prioritize guard on an admin-assisted call) that user's JWT is absent, so
  // fall back to the persisted Logto-synced Roles mirror.
  public Task<Result<PriorityEligibility>> PriorityEligibility(
    string userId,
    string[]? callerTokenRoles = null,
    (TrainDirection Direction, DateOnly Date, TimeOnly Time)? slot = null
  )
  {
    // no booking in scope. With a slot (the purchase page, before any booking
    // exists): hour-bounded rules apply against the slot's departure and the
    // matched rule's slot cap is counted. Without one: hour-bounded rules are
    // skipped and slot caps cannot be counted. Either way there is no charged
    // ticket amount yet, so a percent fee cannot be computed (Fee = null)
    return this.PriorityContext(userId, callerTokenRoles)
      .ThenAwait(t =>
      {
        var hours = slot == null ? (decimal?)null : this.HoursToDeparture(slot.Value.Date, slot.Value.Time);
        var match = PriorityRules.Match(t.s.Policies, this.NowSgt(), hours, userId, t.roles);
        if (match is not { Allow: true })
          return Task.FromResult(
            (Result<PriorityEligibility>)new PriorityEligibility
            {
              Eligible = false,
              Fee = null,
              Free = false,
              PolicyName = match?.Name,
            }
          );
        var fee = PriorityRules.Fee(match, null);
        if (match.SlotCap == null || slot == null)
          return Task.FromResult(
            (Result<PriorityEligibility>)new PriorityEligibility
            {
              Eligible = true,
              Fee = fee,
              Free = fee == 0m,
              SlotCap = match.SlotCap,
              PolicyName = match.Name,
            }
          );
        return repo.CountSlotPriority(slot.Value.Direction, slot.Value.Date, slot.Value.Time)
          .Then(
            c =>
            {
              var slotsLeft = Math.Max(0, match.SlotCap.Value - c);
              return new PriorityEligibility
              {
                // a full priority queue blocks everyone, however eligible
                Eligible = slotsLeft > 0,
                Fee = fee,
                Free = fee == 0m,
                SlotCap = match.SlotCap,
                SlotsLeft = slotsLeft,
                PolicyName = match.Name,
              };
            },
            Errors.MapNone
          );
      });
  }

  // booking-scoped eligibility: hour-bounded rules apply (hours until the
  // timeslot departs), percent fees compute off the booking's charged ticket
  // amount, and the matched rule's slot cap is counted; null when the booking
  // does not exist (or is not visible to userId)
  public Task<Result<PriorityEligibility?>> BookingPriorityEligibility(
    string? userId,
    Guid id,
    string[]? callerTokenRoles = null
  )
  {
    return repo.Get(userId, id)
      .ThenAwait(b =>
      {
        if (b == null)
          return Task.FromResult((Result<PriorityEligibility?>)(PriorityEligibility?)null);
        return this.PriorityContext(b.Principal.UserId, callerTokenRoles)
          .ThenAwait(t => this.EvaluateForBooking(t.s, t.roles, b))
          .Then(PriorityEligibility? (e) => e, Errors.MapNone);
      });
  }

  // settings + the pricing roles targeting matches on (JWT roles when the
  // caller is the target, else the persisted mirror)
  private Task<Result<(PrioritySettingsRecord s, string[] roles)>> PriorityContext(
    string userId,
    string[]? callerTokenRoles
  )
  {
    return prioritySettingsRepo
      .GetCurrent()
      .ThenAwait(s =>
      {
        // no rule targets anyone specific: skip the user lookup, roles are
        // never consulted
        if (s.Policies.All(p => p.Target == null))
          return Task.FromResult((Result<(PrioritySettingsRecord s, string[] roles)>)(s, []));
        return userRepo
          .GetById(userId)
          .Then(
            (PrioritySettingsRecord s, string[] roles) (u) =>
              (
                s,
                PurchasePricingRoles.For(
                  callerTokenRoles != null,
                  callerTokenRoles ?? [],
                  u?.Principal.Record
                )
              ),
            Errors.MapNone
          );
      });
  }

  private TimeOnly NowSgt()
  {
    var singapore = TimeZoneInfo.FindSystemTimeZoneById("Singapore");
    return TimeOnly.FromDateTime(
      TimeZoneInfo.ConvertTimeFromUtc(this.Clock.GetUtcNow().UtcDateTime, singapore)
    );
  }

  // hours until the timeslot departs, in SGT (negative once departed)
  private decimal HoursToDeparture(BookingRecord r) => this.HoursToDeparture(r.Date, r.Time);

  private decimal HoursToDeparture(DateOnly date, TimeOnly time)
  {
    var singapore = TimeZoneInfo.FindSystemTimeZoneById("Singapore");
    var nowSgt = TimeZoneInfo.ConvertTimeFromUtc(this.Clock.GetUtcNow().UtcDateTime, singapore);
    return (decimal)(date.ToDateTime(time) - nowSgt).TotalHours;
  }

  // the single booking-scoped evaluation shared by the eligibility endpoint
  // and the prioritize guard: match the chain, price the fee off the
  // booking's charged ticket amount, count the matched rule's slot cap
  // committed = under the slot lock (prioritize): the cap is counted from what the other writers COMMITTED
  private Task<Result<PriorityEligibility>> EvaluateForBooking(
    PrioritySettingsRecord s,
    string[] roles,
    Booking b,
    bool committed = false
  )
  {
    var rec = b.Principal.Record;
    var match = PriorityRules.Match(
      s.Policies,
      this.NowSgt(),
      this.HoursToDeparture(rec),
      b.Principal.UserId,
      roles
    );
    if (match is not { Allow: true })
      return Task.FromResult(
        (Result<PriorityEligibility>)new PriorityEligibility
        {
          Eligible = false,
          Fee = null,
          Free = false,
          PolicyName = match?.Name,
        }
      );

    var fee = PriorityRules.Fee(match, Math.Abs(b.Transaction.Record.Amount));
    if (match.SlotCap == null)
      return Task.FromResult(
        (Result<PriorityEligibility>)new PriorityEligibility
        {
          Eligible = true,
          Fee = fee,
          Free = fee == 0m,
          PolicyName = match.Name,
        }
      );

    return (committed
        ? repo.CountSlotPriorityCommitted(rec.Direction, rec.Date, rec.Time)
        : repo.CountSlotPriority(rec.Direction, rec.Date, rec.Time))
      .Then(
        c =>
        {
          var slotsLeft = Math.Max(0, match.SlotCap.Value - c);
          return new PriorityEligibility
          {
            // a full priority queue blocks everyone, however eligible
            Eligible = slotsLeft > 0,
            Fee = fee,
            Free = fee == 0m,
            SlotCap = match.SlotCap,
            SlotsLeft = slotsLeft,
            PolicyName = match.Name,
          };
        },
        Errors.MapNone
      );
  }

  // Moves a booking to the front of its timeslot's purchase queue. Guarded
  // (Pending only, not already priority, owner eligible) and wrapped in ONE
  // RepeatableRead transaction so the guard read, the fee collection from
  // Usable, the ledger row and the priority flag can never diverge — an
  // insufficient balance rolls everything back and surfaces as its own error.
  public Task<Result<BookingPrincipal?>> Prioritize(
    string? userId,
    Guid id,
    string? callerSub = null,
    bool allowWalletDebit = true,
    string? expectedPriorityFee = null
  ) =>
    // the user row + slot locks can be refused by a concurrent writer (40001): run again on a fresh snapshot
    this.RetrySerialization(() => this.PrioritizeOnce(userId, id, callerSub, allowWalletDebit, expectedPriorityFee));

  private Task<Result<BookingPrincipal?>> PrioritizeOnce(
    string? userId,
    Guid id,
    string? callerSub,
    bool allowWalletDebit,
    string? expectedPriorityFee
  )
  {
    return transaction
      .Start(
        () =>
          repo.Get(userId, id)
            .NullToError(id.ToString())
            .DoAwait(DoType.MapErrors, b => Task.FromResult<Result<int>>(MultiSlotBooking.IsFeature(b.Principal)
              ? MultiSlotBooking.Refuse("priority_unavailable", "Priority is unavailable for multi-slot or party bookings")
              : 0))
            // guard: only a Pending, not-yet-priority booking may jump
            .DoAwait(
              DoType.MapErrors,
              b =>
              {
                if (b.Principal.Status.Status == BookStatus.Pending && !b.Principal.Priority)
                  return Task.FromResult((Result<int>)0);
                var r = new InvalidBookingOperationException(
                  b.Principal.Priority
                    ? "Prioritize requires a booking that is not already priority"
                    : "Prioritize requires a booking in 'Pending' Status",
                  b.Principal.Status.Status,
                  BookingOperations.Prioritize
                );
                return Task.FromResult((Result<int>)r);
              }
            )
            // the slot lock shared with the purchase and the separate-bookings submit: the cap is then counted
            // from what they committed, so a prioritize and a submit can never both take the last place
            .DoAwait(DoType.MapErrors, b => repo.LockSlots(b.Principal.UserId, [b.Principal.Record]).Then(_ => 0, Errors.MapNone))
            // guard: the booking's owner must be eligible right now — the
            // full booking-scoped evaluation: policy chain (with hours to
            // this timeslot's departure), free/access targeting on the
            // owner's pricing roles (their JWT is absent here, so the
            // persisted Roles mirror is used) and the per-timeslot slot cap
            .ThenAwait(b =>
              this.PriorityContext(b.Principal.UserId, null)
                .ThenAwait(t => this.EvaluateForBooking(t.s, t.roles, b, committed: true))
                .ThenAwait(e =>
                {
                  if (e.Eligible)
                    return Task.FromResult((Result<(Booking b, PriorityEligibility e)>)(b, e));
                  var r = new InvalidBookingOperationException(
                    e.SlotsLeft == 0
                      ? "Prioritize requires a free priority slot — this timeslot's priority queue is full"
                      : "Prioritize requires a priority policy that allows the booking's owner right now",
                    b.Principal.Status.Status,
                    BookingOperations.Prioritize
                  );
                  return Task.FromResult((Result<(Booking b, PriorityEligibility e)>)r);
                })
            )
            // guard: the fee the server would take must be the fee the customer approved. A free boost that
            // became paid (the policy changed after the screen was shown) is refused here, before the card
            // snapshot or the wallet debit, so it cannot be charged unseen
            .DoAwait(
              DoType.MapErrors,
              t =>
                Task.FromResult(
                  // a PAID boost of a card booking must name the fee the customer approved: it is charged to the card
                  // later, so an unchecked fee could be one the customer never saw
                  IsCard(t.b) && !t.e.Free && t.e.Fee > 0 && expectedPriorityFee == null
                    ? (Result<int>)new BookingPriceChangedException(
                      "",
                      BookingPriceQuote.Create(t.e.Fee.Value),
                      "The fee of a paid boost must be confirmed (expectedPriorityFee). Quote it and confirm again."
                    )
                  : BookingPriceQuote
                    .Validate(t.e.Free ? 0m : (t.e.Fee ?? 0m), expectedPriorityFee)
                    .Then(_ => 0, Errors.MapNone)
                )
            )
            // collect the fee from Usable + ledger row (a zero or free fee
            // books neither — a "SGD 0.00 charged" row would contradict the
            // fee being disabled/waived). On the booking-scoped path an
            // eligible answer always carries a concrete fee.
            .DoAwait(
              DoType.MapErrors,
              t =>
                IsCard(t.b)
                  ? Task.FromResult((Result<int>)0)
                // a PayNow booking was paid in full up front: a later PAID boost has nothing to charge (a free one is fine)
                : IsPayNow(t.b) && t.e.Fee > 0
                  ? Task.FromResult(
                    (Result<int>)new InvalidBookingOperationException(
                      "A paid boost is not available for a PayNow booking: choose priority when you pay",
                      t.b.Principal.Status.Status,
                      BookingOperations.Prioritize
                    )
                  )
                : t.e.Fee > 0 && !allowWalletDebit
                  ? Task.FromResult(
                    (Result<int>)new NotFoundException("Feature disabled", typeof(Booking), id.ToString())
                  )
                : t.e.Fee > 0
                  ? walletRepo
                    .Collect(t.b.Wallet.Id, t.e.Fee.Value)
                    .NullToError(t.b.Wallet.Id.ToString())
                    .ThenAwait(_ =>
                      transactionRepo.Create(
                        t.b.Wallet.Id,
                        transactionGenerator.PriorityFeeCharge(t.e.Fee.Value, t.b.Principal.Record)
                      )
                    )
                    .Then(_ => 0, Errors.MapNone)
                  : Task.FromResult((Result<int>)0)
            )
            // flag the booking + snapshot the charged fee for the refund
            // path; a FREE boost snapshots null (nothing was charged, so
            // there is nothing to refund — the refund path must stay silent).
            // grantedBy = the caller's sub only when they are NOT the owner
            // (an admin boosting someone else's booking) — boost-ledger
            // attribution; a self-boost (free or paid) stays unattributed
            .ThenAwait(t =>
              repo.Prioritize(
                userId,
                id,
                t.e.Free ? null : t.e.Fee,
                callerSub != null && callerSub != t.b.Principal.UserId ? callerSub : null
              )
            )
            .NullToError(id.ToString())
      )
      .DoAwait(DoType.Ignore, _ => cdcRepository.Add("update"))
      .Then(BookingPrincipal? (x) => x, Errors.MapNone);
  }
}
