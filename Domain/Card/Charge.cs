using CSharp_Result;
using Domain.Booking;

namespace Domain.Card;

// CARD-V1 section 1: one row per authorisation attempt of a card booking
public enum CardChargeState : byte
{
  Authorizing = 0,
  Authorized = 1,
  Declined = 2,
  Unknown = 3,
  Voided = 4,
  Capturing = 5,
  Captured = 6,
  CaptureFailed = 7,
  Refunded = 8,

  // claimed for cancelling at the gateway (exclusive with Capturing); the worker retries until confirmed
  Voiding = 9,
}

public record CardCharge
{
  public required Guid Id { get; init; }
  public required Guid BookingId { get; init; }
  public required Guid SavedCardId { get; init; }
  public required string UserId { get; init; }

  // the booking's frozen total (price + priority fee), SGD
  public required decimal Amount { get; init; }
  public string? IntentId { get; init; }
  public required CardChargeState State { get; init; }
  public string? DeclineCode { get; init; }
  public string? DeclineMessage { get; init; }
  public decimal CapturedAmount { get; init; }
  public DateTime? DeclineEmailSentAt { get; init; }

  // CaptureFailed only: the gateway hold is still open and its release is tracked / retried
  public bool ReleasePending { get; init; }
  public required DateTime CreatedAt { get; init; }
  public required DateTime UpdatedAt { get; init; }

  // gateway request / merchant order id of the authorisation (CARD-V1 section 2.5)
  public string OrderId => $"ssa_{this.Id:N}";
}

public static class CardChargeStates
{
  // the states in which a booking is NOT pickable and may not be authorised again
  public static readonly CardChargeState[] Open =
  [
    CardChargeState.Authorizing,
    CardChargeState.Unknown,
    CardChargeState.Authorized,
    CardChargeState.Voiding,
  ];

  // at most one row per booking in these states (unique partial index)
  public static readonly CardChargeState[] Live =
  [
    CardChargeState.Authorizing,
    CardChargeState.Unknown,
    CardChargeState.Authorized,
    CardChargeState.Capturing,
    CardChargeState.Captured,
    CardChargeState.Voiding,
  ];
}

public interface ICardChargeRepository
{
  // inserts an Authorizing charge; null when the booking already has a live one
  Task<Result<CardCharge?>> OpenAuthorizing(
    Guid bookingId,
    Guid savedCardId,
    string userId,
    decimal amount
  );

  Task<Result<CardCharge?>> Get(Guid id);

  // the booking's charge that is live right now, if any
  Task<Result<CardCharge?>> GetLiveForBooking(Guid bookingId);

  // the booking's current (live) charge, read under the per-user lock so a guard decided from it cannot race
  // a concurrent buy / void of the same user
  Task<Result<CardCharge?>> GetCurrentLocked(Guid bookingId);

  // guarded: moves the charge only while it is in `from`; false = it was not
  Task<Result<bool>> Transition(
    Guid id,
    CardChargeState from,
    CardChargeState to,
    string? intentId = null,
    string? declineCode = null,
    string? declineMessage = null
  );

  // ONE database transaction: the booking goes Pending -> Buying (guarded on the CURRENT
  // database state: still Pending, no ticket captured, card booking) AND the charge goes
  // Authorizing -> Authorized. false = either guard lost (e.g. a concurrent cancel won)
  // and NOTHING was written: the caller must void the gateway hold.
  Task<Result<bool>> AuthorizeAndStartBuying(Guid chargeId, Guid bookingId, string intentId);

  Task<Result<bool>> AuthorizeAndStartBuying(Guid chargeId, Guid bookingId, string intentId, TimeOnly? time) =>
    this.AuthorizeAndStartBuying(chargeId, bookingId, intentId);

  // Charges that need a final answer: Unknown ones, and Authorized holds whose booking is NOT
  // buying / recovering / parked (those belong to the capture path or an operator and are filtered out BEFORE the limit).
  // An Authorized hold on a COMPLETED booking is a stray (a replacement attempt that authorised after the ticket was
  // delivered; the booking's own hold is Capturing), so it is listed and voided.
  // Only rows older than `olderThan` and whose back-off (NextAttemptAt) is due; oldest-due first.
  Task<Result<IReadOnlyList<UnresolvedCharge>>> ListUnresolved(DateTime olderThan, int limit);

  // could not be settled this time: retry later (exponential, capped), so it cannot starve the rest
  // expectedState: only back off the charge while it is STILL in that state (a sweep that read it Authorized must not
  // overwrite the retry time of the capture worker that has since taken it)
  Task<Result<Unit>> Backoff(Guid chargeId, CardChargeState? expectedState = null);

  // crash safety: a charge stuck in Authorizing since before `cutoff` (the process died
  // between the gateway call and the result) becomes Unknown, for reconciliation. Returns how many.
  Task<Result<int>> PromoteStaleAuthorizing(DateTime cutoff);

  // INSIDE the caller's transaction, under the per-user lock: the booking's Authorized charge becomes
  // Capturing. null = it has none (nothing authorised, or already voided).
  Task<Result<CardCharge?>> StartCapture(Guid bookingId, Guid? attemptId);

  // INSIDE the caller's transaction, under the per-user lock: a ticket was delivered with no capturable
  // authorisation. Records an unpaid-ticket row (CaptureFailed, "late_ticket_unpaid") on the D4 worklist, copying
  // the card and amount of the attempt (or the booking's latest charge). null = nothing to copy from.
  Task<Result<CardCharge?>> RecordUnpaid(Guid bookingId, Guid? attemptId);

  // guarded: Capturing -> Captured with the amount the gateway captured
  // A capture that took LESS than the charge also records the residual as a CaptureFailed row ("capture_shortfall") in the
  // same transaction, so the debt is on the D4 collection worklist.
  Task<Result<bool>> MarkCaptured(Guid id, decimal amount);

  // guarded: Capturing -> CaptureFailed (the ticket was delivered; an admin chases payment). releasePending:
  // the gateway hold is still open, so its release is tracked and retried on its own.
  Task<Result<bool>> MarkCaptureFailed(Guid id, string? code, bool releasePending);

  // INSIDE the caller's transaction, under the per-user lock: the booking's Authorized charge becomes
  // Voiding (claimed for cancelling; exclusive with Capturing). null = nothing authorised to void.
  Task<Result<CardCharge?>> StartVoid(Guid bookingId);

  // its own short transaction, under the per-user lock, for THIS charge id: from -> Voiding. With
  // bookingMustBeIdle the booking must not be Buying / Recovering / RequireManualIntervention (the capture path or an operator owns it). A Completed booking has no capturable Authorized hold, so a stray one is claimable.
  Task<Result<bool>> ClaimVoid(Guid chargeId, CardChargeState from, string? intentId, bool bookingMustBeIdle);

  // guarded: Voiding -> Voided (only after the gateway CONFIRMED the cancel)
  Task<Result<bool>> MarkVoided(Guid id);

  Task<Result<IReadOnlyList<CardCharge>>> ListVoiding(DateTime olderThan, int limit);

  // CaptureFailed charges whose gateway hold still has to be released
  Task<Result<IReadOnlyList<CardCharge>>> ListReleasePending(DateTime olderThan, int limit);

  Task<Result<bool>> MarkReleased(Guid id);

  // admin: write off a CaptureFailed charge whose hold is released (CaptureFailed -> Voided)
  Task<Result<bool>> Resolve(Guid id);

  // the charge with its booking's status, for webhook / reconcile decisions
  Task<Result<UnresolvedCharge?>> GetWithBookingStatus(Guid id);

  // Capturing charges older than `olderThan` whose back-off is due
  Task<Result<IReadOnlyList<CardCharge>>> ListCapturing(DateTime olderThan, int limit);

  // admin worklists (Unknown, CaptureFailed, ...)
  Task<Result<IReadOnlyList<CardCharge>>> ListByState(CardChargeState state, int limit);

  // at most one declined email per user per window: claims the send for this
  // charge in ONE guarded statement; false = one was sent recently (or already claimed)
  Task<Result<bool>> ClaimDeclineEmail(Guid chargeId, string userId, DateTime since);
}

public record CardAuthRequest
{
  public required string ChargeOrderId { get; init; }
  public required string CustomerId { get; init; }
  public required string ConsentId { get; init; }
  public required decimal Amount { get; init; }
  public required Guid BookingId { get; init; }
  public required Guid ChargeId { get; init; }
  public required string UserId { get; init; }
  public required TimeSpan Timeout { get; init; }
}

public enum CardAuthKind
{
  // REQUIRES_CAPTURE for the full amount
  Authorized,

  // the issuer / gateway said no (hard decline, soft decline, partial)
  Declined,

  // timeout / 5xx / unclear: the gateway may have acted
  Unknown,

  // we never reached the gateway, or it rejected our request outright: nothing authorised
  NotSent,
}

public record CardAuthOutcome
{
  public required CardAuthKind Kind { get; init; }
  public string? IntentId { get; init; }
  public string? Code { get; init; }
  public string? Message { get; init; }

  // true when an authorisation may exist at the gateway and must be cancelled
  public bool MustVoid { get; init; }
}

// the gateway as card buying sees it
// one refund as the gateway lists it. Failed ones are kept in the list (they pay nothing)
// Final = the provider says it is settled (a pending one can still fail later)
public record ProviderRefund(string Id, string? RequestId, decimal Amount, string Currency, bool Failed, bool Final);

public interface ICardPaymentGateway
{
  // create + confirm the intent with the saved consent (merchant-initiated,
  // auto_capture=false) inside request.Timeout; never throws
  Task<CardAuthOutcome> Authorize(CardAuthRequest request);

  // capture the authorisation ("ssk_{chargeId}", idempotent); never throws
  Task<CaptureOutcome> Capture(CardCharge charge);

  // refund a captured charge ("ssr_{refundId}", idempotent); never throws
  Task<RefundOutcome> Refund(CardRefund refund);

  // what the gateway says about a refund it already accepted
  Task<RefundOutcome> GetRefund(string gatewayRefundId);

  // the total of every refund of this payment that did NOT fail (whoever issued it); null = cannot be read now
  Task<decimal?> RefundedSoFar(string intentId);

  // every refund the gateway holds against this payment, whoever issued it (a dashboard refund included); null = the
  // listing cannot be read now
  Task<IReadOnlyList<ProviderRefund>?> RefundsOf(string intentId);

  // cancel an authorisation ("ssv_{chargeId}"); true when the gateway confirms it is cancelled
  Task<bool> Void(Guid chargeId, string intentId);

  // what the gateway says about an intent; null = the gateway has no such intent
  Task<Result<GatewayIntent?>> Inspect(string intentId);

  // for a charge whose intent id was never recorded: look it up by our order id
  Task<Result<GatewayIntent?>> FindByOrder(string chargeOrderId);

  // for a charge the gateway has NO record of: re-issue the (idempotent) create with the same request
  // id, then cancel it, and return true only when the intent is CONFIRMED cancelled. An empty lookup
  // alone is never proof that nothing is held.
  Task<bool> SettleOrder(CardCharge charge, string customerId);
}

// "I have updated my card" email content
public record CardDeclinedNotice
{
  public required Booking.Booking Booking { get; init; }
  public required SavedCard Card { get; init; }

  // null when this card already used its one reactivation (D2): the email then
  // carries only "Add a new card"
  public string? ReactivationToken { get; init; }

  // never print the bearer token
  protected virtual bool PrintMembers(global::System.Text.StringBuilder builder)
  {
    builder.Append("BookingId = ").Append(this.Booking.Principal.Id);
    builder.Append(", CardId = ").Append(this.Card.Id);
    builder.Append(", HasReactivationToken = ").Append(this.ReactivationToken != null);
    return true;
  }
}

public interface ICardNotificationService
{
  Task<Result<Unit>> NotifyCardDeclined(CardDeclinedNotice notice);

  // a card booking was terminated: "Refund of S$X will go to your card ••4242 once KTMB confirms"
  Task<Result<Unit>> NotifyCardTerminated(CardRefundNotice notice);

  // the gateway accepted the refund: "usually 5-10 business days"
  Task<Result<Unit>> NotifyCardRefundSent(CardRefundNotice notice);
}
