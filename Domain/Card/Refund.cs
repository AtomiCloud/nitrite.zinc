using CSharp_Result;
using Microsoft.Extensions.Logging;

namespace Domain.Card;

// CARD-V1 section 2.6. One refund per booking (unique BookingId). Due is the amount recorded when the
// ticket is terminated (total - termination fee, D6); Requested is set when KTMB confirmed its own
// refund (tin posts ktmb-refund) and the gateway refund is now owed.
public enum CardRefundStatus
{
  Due = 0,
  Requested = 1,
  Accepted = 2,
  Settled = 3,
  Failed = 4,
}

public record CardRefund
{
  public required Guid Id { get; init; }
  public required Guid CardChargeId { get; init; }
  public required Guid BookingId { get; init; }
  public required string UserId { get; init; }
  public required decimal Amount { get; init; }
  public required CardRefundStatus Status { get; init; }

  // the captured intent this refund is made against
  public string? IntentId { get; init; }
  public Guid SavedCardId { get; init; }
  public string? AirwallexRefundId { get; init; }

  // acquirer reference number: the card network's handle on the refund
  public string? Arn { get; init; }
  public string? FailureReason { get; init; }
  public DateTime? EmailSentAt { get; init; }
  public int Attempts { get; init; }
  public DateTime CreatedAt { get; init; }
  public DateTime UpdatedAt { get; init; }

  // idempotency key at the gateway ("ssr_{refundId}")
  public string RequestId => $"ssr_{this.Id:N}";
}

public enum RefundKind
{
  // the gateway has the refund (any non-failed status)
  Created,

  // the gateway definitively refused it
  Refused,

  // unclear: retried with the same request id
  Unknown,
}

public record RefundOutcome
{
  public required RefundKind Kind { get; init; }
  public string? RefundId { get; init; }
  public CardRefundStatus Status { get; init; } = CardRefundStatus.Accepted;
  public string? Arn { get; init; }

  // a short code of ours, never the gateway's own text
  public string? Reason { get; init; }

  // what the gateway says this refund is, so a caller can check it is OURS before it believes the status
  public string? PaymentIntentId { get; init; }
  public decimal? Amount { get; init; }
  public string? Currency { get; init; }
  public string? RequestId { get; init; }
}

public interface ICardRefundRepository
{
  // INSIDE the caller's transaction, under the per-user lock: record the refund due for a booking whose
  // charge is Captured. Idempotent (an existing row is returned). null = no Captured charge.
  Task<Result<CardRefund?>> RecordDue(Guid bookingId, decimal amount);

  // INSIDE the caller's transaction, under the per-user lock: Due -> Requested. null = nothing due
  // (not a card booking, already requested, or nothing was recorded).
  Task<Result<CardRefund?>> StartRequest(Guid bookingId);

  Task<Result<CardRefund?>> Get(Guid id);

  Task<Result<CardRefund?>> GetForBooking(Guid bookingId);

  // forward-only, guarded, one statement: Requested -> Accepted | Settled | Failed, Accepted -> Settled | Failed.
  // Returns the row after the move, null when nothing moved (already there, or a stale / backwards event).
  Task<Result<CardRefund?>> Apply(Guid id, CardRefundStatus to, string? gatewayRefundId, string? arn, string? reason);

  // admin: Failed -> Requested (attempts reset). false = it was not Failed.
  Task<Result<bool>> Reopen(Guid id);

  // true for exactly one caller (the one that may send the "refund sent" email)
  Task<Result<bool>> ClaimEmail(Guid id);

  // Requested refunds not touched since `olderThan` whose back-off is due
  Task<Result<IReadOnlyList<CardRefund>>> ListOpen(DateTime olderThan, int limit);

  Task<Result<IReadOnlyList<CardRefund>>> ListByStatus(CardRefundStatus status, int limit);

  // one more unclear attempt: pushes the next try out; returns the new attempt count
  Task<Result<int>> Backoff(Guid id);
}

public record CardRefundNotice
{
  public required Booking.Booking Booking { get; init; }
  public SavedCard? Card { get; init; }
  public required decimal Amount { get; init; }

  protected virtual bool PrintMembers(global::System.Text.StringBuilder builder)
  {
    builder.Append("BookingId = ").Append(this.Booking.Principal.Id);
    builder.Append(", Amount = ").Append(this.Amount);
    return true;
  }
}

public interface ICardRefunds
{
  Task<Result<CardRefund?>> RecordDue(Guid bookingId, decimal amount);

  Task<Result<CardRefund?>> StartRequest(Guid bookingId);

  // AFTER the commit; never throws
  Task Send(CardRefund refund);

  // a refund.* webhook for an "ssr_" request id; false = unknown / stale (acknowledge anyway)
  Task<bool> OnEvent(string requestId, string? gatewayRefundId, string status, string? arn);

  // the worker: finish Requested refunds a crash or an outage left open
  Task<int> RetryOpen(DateTime olderThan, int limit = 50);

  // admin: Failed -> Requested and send again
  Task<Result<bool>> AdminRetry(Guid id);

  Task<Result<IReadOnlyList<CardRefund>>> List(CardRefundStatus status, int limit);

  // the termination email for a card booking ("Refund of S$X will go to your card ••4242")
  Task NotifyTerminated(Booking.Booking booking, CardRefund refund);
}

public class CardRefundService(
  ICardRefundRepository refunds,
  ICardChargeRepository charges,
  ICardPaymentGateway gateway,
  ICardRepository cards,
  Booking.IBookingRepository bookings,
  ICardNotificationService mail,
  ILogger<CardRefundService> logger
) : ICardRefunds
{
  // an unclear create is retried this many times, then parked as Failed for the admin
  public const int MaxAttempts = 8;

  public Task<Result<CardRefund?>> RecordDue(Guid bookingId, decimal amount) => refunds.RecordDue(bookingId, amount);

  public Task<Result<CardRefund?>> StartRequest(Guid bookingId) => refunds.StartRequest(bookingId);

  public Task<Result<IReadOnlyList<CardRefund>>> List(CardRefundStatus status, int limit) =>
    refunds.ListByStatus(status, limit);

  // the gateway's answer settles OUR refund only when it is about our intent, amount and currency (and, when it says
  // so, our request id): anything else is somebody else's refund and proves nothing about ours
  public static bool IsOurs(CardRefund r, RefundOutcome o) =>
    !string.IsNullOrWhiteSpace(o.RefundId)
    && r.IntentId != null
    && o.PaymentIntentId == r.IntentId
    && o.Amount == r.Amount
    && o.Currency == "SGD"
    && (o.RequestId == null || o.RequestId == r.RequestId);

  public async Task Send(CardRefund refund)
  {
    try
    {
      if (refund.Status != CardRefundStatus.Requested)
        return;
      var o = await gateway.Refund(refund);
      switch (o.Kind)
      {
        case RefundKind.Created when !IsOurs(refund, o):
          logger.LogError("Refund {RefundId}: the gateway answered with a refund that is not ours; treated as unclear", refund.Id);
          await this.Unclear(refund);
          break;
        case RefundKind.Created:
          await this.Moved(await refunds.Apply(refund.Id, o.Status, o.RefundId, o.Arn, null));
          break;
        case RefundKind.Refused when o.RefundId != null && !IsOurs(refund, o):
          logger.LogError("Refund {RefundId}: the gateway answered with a refund that is not ours; treated as unclear", refund.Id);
          await this.Unclear(refund);
          break;
        case RefundKind.Refused:
          logger.LogError("Refund {RefundId} (booking {BookingId}) was refused: {Reason}", refund.Id, refund.BookingId, o.Reason);
          await refunds.Apply(refund.Id, CardRefundStatus.Failed, null, null, o.Reason);
          break;
        default:
          await this.Unclear(refund);
          break;
      }
    }
    catch (Exception e)
    {
      logger.LogError("Sending refund {RefundId} failed unexpectedly ({Type}); the worker retries", refund.Id, e.GetType().Name);
    }
  }

  private async Task Unclear(CardRefund refund)
  {
    var n = await refunds.Backoff(refund.Id);
    if (n.IsSuccess() && n.SuccessOrDefault() >= MaxAttempts)
    {
      logger.LogError("Refund {RefundId} (booking {BookingId}) could not be created after {Attempts} attempts", refund.Id, refund.BookingId, MaxAttempts);
      await refunds.Apply(refund.Id, CardRefundStatus.Failed, null, null, "gateway_unreachable");
    }
    else
      logger.LogWarning("Refund {RefundId} is unclear at the gateway; the worker retries", refund.Id);
  }

  // after a successful move: the customer hears about it once
  private async Task Moved(Result<CardRefund?> moved)
  {
    if (moved.IsFailure() || moved.SuccessOrDefault() is not { Status: CardRefundStatus.Accepted or CardRefundStatus.Settled } r)
      return;
    var claimed = await refunds.ClaimEmail(r.Id);
    if (claimed.IsFailure() || !claimed.SuccessOrDefault())
      return;
    var b = await bookings.Get(null, r.BookingId);
    if (b.IsFailure() || b.SuccessOrDefault() is not { } booking)
      return;
    var card = (await cards.GetById(r.SavedCardId)).SuccessOrDefault();
    var sent = await mail.NotifyCardRefundSent(new CardRefundNotice { Booking = booking, Card = card, Amount = r.Amount });
    if (sent.IsFailure())
      logger.LogError("Could not send the refund-sent email for refund {RefundId} ({Type})", r.Id, sent.FailureOrDefault()?.GetType().Name);
  }

  // The event only says WHICH refund to look at: the status that is applied is what the gateway answers when asked
  // about that refund id, and only when the answer is ours (intent, amount, currency, request id).
  public async Task<bool> OnEvent(string requestId, string? gatewayRefundId, string status, string? arn)
  {
    if (!requestId.StartsWith("ssr_", StringComparison.Ordinal) || !Guid.TryParseExact(requestId[4..], "N", out var id))
      return false;
    if (string.IsNullOrWhiteSpace(gatewayRefundId) || Map(status) == null)
      return false;
    var row = await refunds.Get(id);
    if (row.IsFailure() || row.SuccessOrDefault() is not { } ours)
      return false;
    if (ours.AirwallexRefundId != null && ours.AirwallexRefundId != gatewayRefundId)
    {
      logger.LogError("Refund {RefundId}: an event for another gateway refund id was ignored", id);
      return false;
    }
    var seen = await gateway.GetRefund(gatewayRefundId);
    if (seen.Kind == RefundKind.Unknown)
      return false;
    if (seen.RefundId != gatewayRefundId || !IsOurs(ours, seen))
    {
      logger.LogError("Refund {RefundId}: an event whose refund is not ours (intent, amount or currency) was ignored", id);
      return false;
    }
    var to = seen.Kind == RefundKind.Refused ? CardRefundStatus.Failed : seen.Status;
    var moved = await refunds.Apply(id, to, gatewayRefundId, seen.Arn ?? arn, to == CardRefundStatus.Failed ? "gateway_failed" : null);
    if (moved.IsFailure())
      return false;
    if (to == CardRefundStatus.Failed && moved.SuccessOrDefault() != null)
      logger.LogError("Refund {RefundId} ended as failed at the gateway", id);
    await this.Moved(moved);
    return moved.SuccessOrDefault() != null;
  }

  // gateway status -> ours; null = a status we do not act on
  public static CardRefundStatus? Map(string status)
  {
    var s = status.ToUpperInvariant();
    if (s is "SETTLED" or "SUCCEEDED")
      return CardRefundStatus.Settled;
    if (s is "FAILED" or "CANCELLED")
      return CardRefundStatus.Failed;
    if (s is "RECEIVED" or "ACCEPTED" or "PROCESSING" or "PENDING")
      return CardRefundStatus.Accepted;
    return null;
  }

  public async Task<int> RetryOpen(DateTime olderThan, int limit = 50)
  {
    var list = await refunds.ListOpen(olderThan, limit);
    if (list.IsFailure())
    {
      logger.LogError("Could not list open refunds ({Type})", list.FailureOrDefault()?.GetType().Name);
      return 0;
    }
    var n = 0;
    foreach (var r in list.SuccessOrDefault()!)
    {
      if (r.AirwallexRefundId != null)
      {
        var seen = await gateway.GetRefund(r.AirwallexRefundId);
        if (seen.Kind == RefundKind.Unknown || seen.RefundId != r.AirwallexRefundId || !IsOurs(r, seen))
          await refunds.Backoff(r.Id);
        else if (seen.Kind == RefundKind.Created)
          await this.Moved(await refunds.Apply(r.Id, seen.Status, seen.RefundId, seen.Arn, null));
        else
          await refunds.Apply(r.Id, CardRefundStatus.Failed, null, null, seen.Reason);
      }
      else
        await this.Send(r);
      var again = await refunds.Get(r.Id);
      if (again.IsSuccess() && again.SuccessOrDefault() is { Status: not CardRefundStatus.Requested })
        n++;
    }
    return n;
  }

  public async Task<Result<bool>> AdminRetry(Guid id)
  {
    var reopened = await refunds.Reopen(id);
    if (reopened.IsFailure() || !reopened.SuccessOrDefault())
      return reopened;
    var r = await refunds.Get(id);
    if (r.IsSuccess() && r.SuccessOrDefault() is { } row)
      await this.Send(row);
    logger.LogWarning("Admin retried refund {RefundId}", id);
    return true;
  }

  public async Task NotifyTerminated(Booking.Booking booking, CardRefund refund)
  {
    try
    {
      var card = (await cards.GetById(refund.SavedCardId)).SuccessOrDefault();
      var r = await mail.NotifyCardTerminated(new CardRefundNotice { Booking = booking, Card = card, Amount = refund.Amount });
      if (r.IsFailure())
        logger.LogError("Failed to notify booking terminated (card) ({Type})", r.FailureOrDefault()?.GetType().Name);
    }
    catch (Exception e)
    {
      logger.LogError("Failed to notify booking terminated (card) ({Type})", e.GetType().Name);
    }
  }
}
