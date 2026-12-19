using CSharp_Result;
using Domain.Timings;

namespace Domain.Booking;

public interface IBookingRepository
{
  // Feature writes commit their CDC invalidation in the same transaction.
  // Redis publication belongs to the outbox worker, never the response path.
  // These reads acquire the shared transition locks before reading mutable
  // state. A non-database repository has no concurrency boundary to acquire.
  Task<Result<Booking?>> GetForTransition(string? userId, Guid id) => this.Get(userId, id);

  Task<Result<Unit>> CheckBuying(Guid id, TimeOnly? time, DateTimeOffset now) =>
    Task.FromResult(new Unit().ToResult());

  Task<Result<BookingPrincipal?>> StartBuying(Guid id, TimeOnly? time, Guid attemptId) =>
    this.Update(null, id, new BookingStatus { Status = BookStatus.Buying, CompletedAt = null }, null, null);

  Task<Result<Unit>> RecomputeParty(Guid id) => Task.FromResult(new Unit().ToResult());

  Task<Result<bool>> RecomputePartyChanged(Guid id) =>
    this.RecomputeParty(id).Then(_ => false, Errors.MapNone);

  Task<Result<BookingPrincipal?>> WritePayFence(Guid id, Guid attemptId, Guid payToken, DateTimeOffset now) =>
    Task.FromResult<Result<BookingPrincipal?>>(new NotSupportedException());

  Task<Result<Unit>> ClearPayFence(Guid id, Guid attemptId, Guid payToken) =>
    Task.FromResult<Result<Unit>>(new NotSupportedException());

  Task<Result<Unit>> CheckFeatureCompletion(Guid id, TimeOnly? train, string bookingNo,
    string ticketNo, Guid? attemptId, Guid? payToken, bool machine) => Task.FromResult(new Unit().ToResult());

  Task<Result<BookingAttemptEvidence>> RecordAttemptEvidence(Guid id, Guid attemptId,
    Guid? payToken, BookingAttemptEvidenceRequest request) =>
    Task.FromResult<Result<BookingAttemptEvidence>>(new NotSupportedException());

  Task<Result<IReadOnlyList<BookingAttemptEvidence>>> AttemptEvidence(Guid id, Guid attemptId) =>
    Task.FromResult<Result<IReadOnlyList<BookingAttemptEvidence>>>(Array.Empty<BookingAttemptEvidence>());

  // Append-only payment-check audit trail (feature rows). Defaults keep a repository without a database working.
  Task<Result<BookingPaymentCheck>> RecordPaymentCheck(Guid id, Guid attemptId, BookingPaymentCheckRequest request) =>
    Task.FromResult<Result<BookingPaymentCheck>>(new NotSupportedException());

  Task<Result<IReadOnlyList<BookingPaymentCheck>>> PaymentChecks(Guid id, Guid? attemptId) =>
    Task.FromResult<Result<IReadOnlyList<BookingPaymentCheck>>>(Array.Empty<BookingPaymentCheck>());

  // Under the row lock: no attempt evidence of any kind, the train not within the departure buffer, a valid proof; then the audit row and the cleared fence.
  Task<Result<Unit>> ResolveKtmbNotPaid(Guid id, Guid attemptId, Guid payToken, KtmbNotPaidProof proof,
    TimeSpan departureBuffer, TimeSpan maxAge) =>
    Task.FromResult<Result<Unit>>(new NotSupportedException());

  // drop whatever the unit of work has cached, so the next read sees the database again (a retried transaction
  // must not decide on the previous attempt's snapshot); a repository without a cache has nothing to drop
  void ForgetTracked() { }

  Task<Result<IEnumerable<BookingPrincipal>>> Search(BookingSearch search);

  // total matches for the same filters, ignoring Limit/Skip — lets the UI
  // paginate with real page numbers
  Task<Result<int>> SearchCount(BookingSearch search);

  // null when the booking does not exist (or is not visible to userId)
  Task<Result<BookingQueuePosition?>> QueuePosition(string? userId, Guid id);

  Task<Result<IEnumerable<BookingStatRow>>> Stats(BookingStatsQuery query);

  Task<Result<IEnumerable<BookingPrincipal>>> RefundList(DateOnly date, TimeOnly time);

  Task<Result<Booking?>> Get(string? userId, Guid id);

  // breakdown = the price composition captured at purchase; null for flows
  // that have no quote to persist (older callers, duplicated bookings)
  Task<Result<BookingPrincipal>> Create(
    string userId,
    Guid transactionId,
    BookingRecord record,
    BookingPriceBreakdown? breakdown,
    PaymentMethod paymentMethod = PaymentMethod.Wallet
  );

  // the same, created in a given status: a PayNow booking starts AwaitingPayment (outside the queue). Only the real
  // repository can do that; a fake refuses anything but Pending.
  Task<Result<BookingPrincipal>> Create(
    string userId,
    Guid transactionId,
    BookingRecord record,
    BookingPriceBreakdown? breakdown,
    PaymentMethod paymentMethod,
    BookStatus initialStatus
  ) =>
    initialStatus == BookStatus.Pending
      ? this.Create(userId, transactionId, record, breakdown, paymentMethod)
      : Task.FromResult((Result<BookingPrincipal>)new NotSupportedException("Create in a status other than Pending"));

  Task<Result<BookingPrincipal?>> Update(
    string? userId,
    Guid id,
    BookingStatus? status,
    BookingRecord? record,
    BookingComplete? complete
  );

  Task<Result<BookingPrincipal?>> Reserve(TrainDirection direction, DateOnly date, TimeOnly Time);

  // Reserve, skipping bookings already offered for this seat (a card booking whose purchase was declined or
  // never sent must not be handed out again for the same seat while another pending booking exists).
  Task<Result<BookingPrincipal?>> Reserve(
    TrainDirection direction,
    DateOnly date,
    TimeOnly time,
    IReadOnlyCollection<Guid> exclude
  ) => this.Reserve(direction, date, time);

  // slotAware=false: ordinary bookings only (a multi-slot or party booking is invisible, so an old buyer never claims
  // one). slotAware=true: every booking that ACCEPTS this time (party pin, else its options, else its own time).
  // featureAfterSgt (Singapore wall clock = now + closing buffer): a multi-slot / party booking is offered only while
  // this time's departure is strictly after it; ordinary bookings are never affected (null = no cutoff).
  Task<Result<BookingPrincipal?>> Reserve(
    TrainDirection direction,
    DateOnly date,
    TimeOnly time,
    IReadOnlyCollection<Guid> exclude,
    bool slotAware,
    DateTime? featureAfterSgt = null
  ) => this.Reserve(direction, date, time, exclude);

  // priority bookings currently queued (Pending/Buying/Recovering) in the
  // timeslot — the numerator SlotCap is checked against
  Task<Result<int>> CountSlotPriority(TrainDirection direction, DateOnly date, TimeOnly time);

  // The guards every writer of the purchase queue shares (legacy purchase, separate bookings, prioritize). ONE lock
  // order everywhere: the user's row FIRST, then the slots (sorted), both held to the end of the caller's transaction.
  // The reads below then see what the previous holder COMMITTED, even from a RepeatableRead snapshot. Defaults suit
  // repositories without a database.
  Task<Result<Unit>> LockSlots(string userId, IReadOnlyList<BookingRecord> records) => Task.FromResult(new Unit().ToResult());

  // the user's row alone, for a writer that is about to touch the wallet: the user row ALWAYS comes before the wallet
  // row (purchase, prioritize and completion alike), so no two of them can wait on each other
  Task<Result<Unit>> LockUser(string userId) => this.LockSlots(userId, []);

  // an active booking of this passport on this train owned by THIS account (never another account's)
  Task<Result<bool>> AlreadyBookedCommitted(string userId, BookingRecord record) => Task.FromResult(false.ToResult());

  Task<Result<int>> CountSlotPriorityCommitted(TrainDirection direction, DateOnly date, TimeOnly time) =>
    this.CountSlotPriority(direction, date, time);

  // marks the booking priority (into the queue's priority group, which is
  // ordered by boost time — PrioritizedAt), snapshots the fee
  // charged (null = FREE boost, nothing charged so nothing to refund), stamps
  // PrioritizedAt and — when someone other than the owner (an admin) invoked
  // it — the granter's sub for boost-ledger attribution; null result when the
  // booking does not exist (or is not visible to userId)
  Task<Result<BookingPrincipal?>> Prioritize(
    string? userId,
    Guid id,
    decimal? fee,
    string? grantedBy
  );

  // the tin backfill worklist: bookings of the given status (Completed, or
  // Terminated for terminated-then-refunded history) that captured a KTMB
  // reservation (BookingNo + TicketNo present) but have no actual paid
  // amount recorded yet, oldest CompletedAt first (Id as the stable tiebreak)
  Task<Result<IEnumerable<BookingKtmbCostMissing>>> ListMissingKtmbCost(
    BookStatus status,
    int limit,
    int skip
  );

  // the tin refund-backfill worklist: Terminated bookings with a recorded
  // actual KTMB cost but no captured KTMB refund yet, oldest CompletedAt
  // first (Id as the stable tiebreak)
  Task<Result<IEnumerable<BookingKtmbCostMissing>>> ListMissingKtmbRefund(int limit, int skip);

  // bumps the recovery retry counter by one; null when the booking does not
  // exist. Runs inside the caller's RecoverRevert transaction so the counter
  // and the status transition always move together.
  Task<Result<BookingPrincipal?>> IncrementRecoveryRetries(Guid id);

  Task<Result<Unit?>> Delete(string? userId, Guid id);

  // PDPA account wipe: the ticket blob keys referenced by this user's
  // bookings (tickets are PDFs carrying passenger name/passport) — collected
  // before the scrub so the objects can be removed from blob storage
  Task<Result<string[]>> ListTicketKeys(string userId);

  // PDPA account wipe: scrubs passenger-identifying content from ALL of this
  // user's bookings — blanks the embedded passenger snapshot (FullName,
  // PassportNumber, PassportExpiry, Gender) and nulls the Ticket blob
  // reference — while keeping the rows themselves (BookingNo, TicketNo,
  // amounts, KTMB costs/refunds are revenue records). Returns the number of
  // bookings scrubbed.
  Task<Result<int>> WipePersonalData(string userId);

  Task<Result<IEnumerable<BookingCount>>> Count(
    DateOnly date,
    TimeOnly time,
    DateOnly? filterDate,
    TrainDirection? filterDirection
  );

  // Count plus the pending multi-slot / party bookings: each is counted once per effective option whose departure is
  // strictly after featureAfterSgt (Singapore wall clock = now + the closing buffer), merged into ONE row per
  // (direction, date, time) with the ordinary count. Ordinary bookings keep the plain query above exactly.
  Task<Result<IEnumerable<BookingCount>>> Count(
    DateOnly date,
    TimeOnly time,
    DateOnly? filterDate,
    TrainDirection? filterDirection,
    DateTime? featureAfterSgt
  ) => this.Count(date, time, filterDate, filterDirection);
}
