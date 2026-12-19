using CSharp_Result;
using Domain.Timings;

namespace Domain.Booking;

public interface IBookingService
{
  Task<Result<IEnumerable<BookingPrincipal>>> Search(BookingSearch search);

  Task<Result<int>> SearchCount(BookingSearch search);

  Task<Result<BookingQueuePosition?>> QueuePosition(string? userId, Guid id);

  Task<Result<IEnumerable<BookingStatRow>>> Stats(BookingStatsQuery query);

  Task<Result<IEnumerable<BookingPrincipal>>> ListRefunds(DateTime referenceTime);

  Task<Result<Booking?>> Get(string? userId, Guid id);

  // breakdown = the price composition behind cost, persisted for component
  // analytics (null when the caller has no materialized quote)
  Task<Result<BookingPrincipal>> Create(
    string userId,
    decimal cost,
    BookingRecord record,
    BookingPriceBreakdown? breakdown = null,
    PaymentMethod paymentMethod = PaymentMethod.Wallet
  );

  Task<Result<BookingPrincipal?>> Update(string? userId, Guid id, BookingRecord record);

  Task<Result<BookingPrincipal?>> Reserve(TrainDirection direction, DateOnly date, TimeOnly time);

  Task<Result<BookingPrincipal?>> Reserve(
    TrainDirection direction,
    DateOnly date,
    TimeOnly time,
    IReadOnlyCollection<Guid> exclude
  ) => this.Reserve(direction, date, time);

  // slotAware=true: also the multi-slot / party bookings that accept this time (see IBookingRepository.Reserve); the
  // feature cutoff is applied here, so a time past its closing buffer never offers a feature booking
  Task<Result<BookingPrincipal?>> Reserve(
    TrainDirection direction,
    DateOnly date,
    TimeOnly time,
    IReadOnlyCollection<Guid> exclude,
    bool slotAware
  ) => this.Reserve(direction, date, time, exclude);

  Task<Result<BookingPrincipal?>> Buying(Guid id);

  Task<Result<BookingPrincipal?>> Buying(Guid id, TimeOnly? time) => this.Buying(id);

  Task<Result<BookingPrincipal?>> Paying(Guid id, Guid attemptId, Guid payToken) =>
    Task.FromResult<Result<BookingPrincipal?>>(new NotSupportedException());

  Task<Result<BookingPrincipal?>> PayNotSent(Guid id, Guid attemptId, Guid payToken) =>
    Task.FromResult<Result<BookingPrincipal?>>(new NotSupportedException());

  Task<Result<BookingAttemptEvidence>> RecordAttemptEvidence(Guid id, Guid attemptId, Guid? payToken,
    BookingAttemptEvidenceRequest request) =>
    Task.FromResult<Result<BookingAttemptEvidence>>(new NotSupportedException());

  Task<Result<IReadOnlyList<BookingAttemptEvidence>>> AttemptEvidence(Guid id, Guid attemptId) =>
    Task.FromResult<Result<IReadOnlyList<BookingAttemptEvidence>>>(Array.Empty<BookingAttemptEvidence>());

  Task<Result<BookingPaymentCheck>> RecordPaymentCheck(Guid id, Guid attemptId, BookingPaymentCheckRequest request) =>
    Task.FromResult<Result<BookingPaymentCheck>>(new NotSupportedException());

  Task<Result<IReadOnlyList<BookingPaymentCheck>>> PaymentChecks(Guid id, Guid? attemptId) =>
    Task.FromResult<Result<IReadOnlyList<BookingPaymentCheck>>>(Array.Empty<BookingPaymentCheck>());

  Task<Result<BookingPrincipal?>> KtmbNotPaid(Guid id, Guid attemptId, Guid payToken, KtmbNotPaidProof proof,
    TimeSpan departureBuffer, TimeSpan maxAge) =>
    Task.FromResult<Result<BookingPrincipal?>>(new NotSupportedException());

  Task<Result<BookingPrincipal?>> Recovering(Guid id, Guid? attemptId = null, bool attemptRequired = false);

  Task<Result<BookingPrincipal?>> Duplicate(Guid id, Guid? attemptId = null, bool attemptRequired = false);

  Task<Result<BookingPrincipal?>> ManualIntervention(
    Guid id,
    Guid? attemptId = null,
    bool attemptRequired = false,
    BookStatus? expectedStatus = null
  );

  Task<Result<BookingPrincipal?>> Revert(Guid id, bool force, Guid? attemptId = null, bool attemptRequired = false);

  // machine read: the booking with its current buy attempt (card) and whether that attempt is unresolved
  Task<Result<BookingPrincipal?>> MachineGet(Guid id);

  // recycle a 'Recovering' booking back to 'Pending' for another purchase
  // attempt, counting the attempt; refuses with
  // RecoveryRetriesExhaustedException once the policy's budget (retries,
  // window since the first Recovering, departure lead) is spent
  Task<Result<BookingPrincipal?>> RecoverRevert(Guid id, RecoveryPolicy policy, Guid? attemptId = null, bool attemptRequired = false);

  // end recycled Pending bookings whose recovery window / departure lead ran
  // out as Duplicate (refund); returns the bookings it ended
  Task<Result<IEnumerable<BookingPrincipal>>> ExpireRecovery(RecoveryPolicy policy, IReadOnlySet<Guid>? excluded = null);

  // repair the ticket artefacts of an already-Completed booking: replace the
  // ticket file reference and backfill missing identifiers — no money moves,
  // no status change
  Task<Result<BookingPrincipal?>> AttachTicket(
    Guid id,
    string? bookingNo,
    string? ticketNo,
    Stream file,
    // runs INSIDE the repair transaction after the booking was updated (the
    // staff audit row is appended there, so a success row exists only for a
    // repair that committed); a failure rolls the repair back
    Func<BookingPrincipal, Task<Result<Unit>>>? inTransaction = null
  );

  // cheap single-booking probe: does the booking carry a ticket reference,
  // and does that reference resolve to a real stored object
  Task<Result<BookingTicketHealth?>> TicketHealth(Guid id);

  // ktmbCost = what tin actually paid KTMB for the ticket (optional — old
  // tin clients don't send it; the backfill records it after the fact)
  Task<Result<BookingPrincipal?>> Complete(Guid id,
    string bookingNo,
    string ticketNo,
    Stream ticketFile,
    BookingKtmbCost? ktmbCost = null,
    // card bookings: the buy attempt (charge id) the ticket was bought for; attemptRequired = the robot route
    Guid? attemptId = null,
    bool attemptRequired = false);

  Task<Result<BookingPrincipal?>> CompleteForAttempt(Guid id, string bookingNo, string ticketNo,
    Stream ticketFile, BookingKtmbCost? ktmbCost, Guid? attemptId, bool attemptRequired,
    TimeOnly? train, Guid? payToken) =>
    this.Complete(id, bookingNo, ticketNo, ticketFile, ktmbCost, attemptId, attemptRequired);

  // record the actual KTMB-paid cost of an already-Completed booking (the
  // tin backfill). Idempotent: once recorded the existing values are
  // returned as-is, never overwritten; null when the booking does not exist
  Task<Result<BookingKtmbCost?>> RecordKtmbActualCost(Guid id, BookingKtmbCost cost);

  // the tin backfill worklist: bookings of the given status (Completed or
  // Terminated) with KTMB identifiers but no actual cost yet, oldest
  // CompletedAt first
  Task<Result<IEnumerable<BookingKtmbCostMissing>>> ListMissingKtmbActualCost(
    BookStatus status,
    int limit,
    int skip
  );

  // record the actual KTMB termination refund of a booking (tin's terminator
  // capture + the historical backfill). Upsert: a repeated capture overwrites
  // the stored values; null when the booking does not exist
  Task<Result<BookingKtmbRefund?>> RecordKtmbRefund(Guid id, BookingKtmbRefund refund);

  // tin's terminator: KTMB CONFIRMED the cancellation of this Terminated booking. Makes a card booking's refund
  // payable (Due -> Requested) and sends it. Idempotent; null = no such booking; 409 unless the booking is Terminated
  Task<Result<KtmbCancellationConfirmation?>> ConfirmKtmbCancellation(Guid id, string attemptId);

  // the worker: publish to tin again every KTMB cancellation request it has not confirmed yet; returns how many
  Task<int> RepublishCancellations(DateTime olderThan, int limit = 50);

  // the tin refund-backfill worklist: Terminated bookings with a recorded
  // actual KTMB cost but no captured KTMB refund yet, oldest CompletedAt first
  Task<Result<IEnumerable<BookingKtmbCostMissing>>> ListMissingKtmbRefund(int limit, int skip);

  Task<Result<BookingPrincipal?>> CompleteNoCollect(Guid id,
    string bookingNo,
    string ticketNo,
    Stream ticketFile);

  Task<Result<BookingPrincipal?>> Cancel(string? userId, Guid id);

  Task<Result<BookingPrincipal?>> Cancel(string? userId, Guid id, bool acceptLoss) => this.Cancel(userId, id);

  Task<Result<BookingPrincipal>> Terminate(string? userId, Guid id, DateTime referenceTime);

  Task<Result<BookingPrincipal>> Refund(Guid id);

  Task<Result<BookingPrincipal>> Refund(Guid id, bool acceptLoss, Guid? attemptId = null,
    bool attemptRequired = false) => this.Refund(id);

  Task<Result<Unit?>> Delete(string? userId, Guid id);

  Task<Result<IEnumerable<BookingCount>>> Count();

  Task<Result<IEnumerable<BookingCount>>> Count(BookingCountSearch query);

  // may this user prioritize a booking right now, at what fee, and is the
  // boost free for them; callerTokenRoles = the target user's own JWT roles
  // when they are the caller (null = fall back to the persisted Roles mirror).
  // slot = the timeslot about to be purchased (no booking exists yet): hour-
  // bounded policies apply against its departure and its slot cap is counted.
  // No slot: hour-bounded policies are skipped, SlotsLeft null. Either way a
  // percent fee cannot be computed without a charged ticket (Fee = null).
  Task<Result<PriorityEligibility>> PriorityEligibility(
    string userId,
    string[]? callerTokenRoles = null,
    (TrainDirection Direction, DateOnly Date, TimeOnly Time)? slot = null
  );

  // booking-scoped flavor: hour-bounded policies apply (hours to the
  // timeslot's departure) and the per-timeslot slot cap is counted; null
  // when the booking does not exist (or is not visible to userId)
  Task<Result<PriorityEligibility?>> BookingPriorityEligibility(
    string? userId,
    Guid id,
    string[]? callerTokenRoles = null
  );

  // charge the priority fee and move the booking into its queue's priority
  // group (ahead of every non-priority booking; boost time orders the group);
  // callerSub = the invoking user's sub, persisted as the granter when it is
  // not the booking owner (admin-granted boost attribution)
  // allowWalletDebit=false (wallet payments switched off, non-admin caller)
  // refuses a PAID boost with NotFoundException; a free boost is unaffected
  Task<Result<BookingPrincipal?>> Prioritize(
    string? userId,
    Guid id,
    string? callerSub = null,
    bool allowWalletDebit = true,
    // canonical fee the customer approved ("0" for a free boost); null = unchecked (old clients).
    // A different server fee is rejected with BookingPriceChangedException before anything is collected
    string? expectedPriorityFee = null
  );
}
