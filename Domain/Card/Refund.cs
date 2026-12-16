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

  // how much the charge captured (the ceiling for any refund of it)
  public decimal CapturedAmount { get; init; }

  // what this request id was decided to send when part of the entitlement was already refunded elsewhere (a dashboard
  // refund): fixed once per request id, because the gateway ties an idempotency key to ONE amount. null = all of Amount.
  public decimal? RequestedAmount { get; init; }

  public decimal SendAmount => this.RequestedAmount ?? this.Amount;

  // 0 until an admin re-issues the refund after the gateway AUTHORITATIVELY failed it (and the outstanding amount was
  // reconciled): every generation has its own request id, so the gateway cannot answer with the consumed one
  public int Generation { get; init; }

  // idempotency key at the gateway: "ssr_{refundId}" for the first generation, "ssr_{refundId}_{n}" after
  public string RequestId => this.Generation == 0 ? $"ssr_{this.Id:N}" : $"ssr_{this.Id:N}_{this.Generation}";
}

// what happened to a refund event
public enum RefundEventResult
{
  // moved the refund (or it already was where the gateway says)
  Applied,

  // not ours / stale / backwards: acknowledge it
  Ignored,

  // could not decide now (gateway or database trouble): do NOT acknowledge, the gateway redelivers
  Retry,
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

  // INSIDE the caller's transaction, under the per-user lock: Due -> Requested, recording which KTMB-cancellation
  // confirmation (attemptId) made it payable. null = nothing due (not a card booking, already requested, or nothing
  // was recorded).
  Task<Result<CardRefund?>> StartRequest(Guid bookingId, string attemptId);

  Task<Result<CardRefund?>> Get(Guid id);

  Task<Result<CardRefund?>> GetForBooking(Guid bookingId);

  // fixes the amount this request id sends (once; only before the gateway has the refund). false = not set.
  Task<Result<bool>> SetSendAmount(Guid id, int generation, decimal amount);

  // forward-only, guarded, one statement: Requested -> Accepted | Settled | Failed, Accepted -> Settled | Failed.
  // Only for the request-id GENERATION the caller read: an answer to an older attempt never touches a newer one.
  // Returns the row after the move, null when nothing moved (already there, stale / backwards, or another generation).
  Task<Result<CardRefund?>> Apply(Guid id, int generation, CardRefundStatus to, string? gatewayRefundId, string? arn, string? reason);

  // admin: Failed -> Requested (attempts reset) for the generation the caller read. newRequestId: also moves to the next
  // request-id generation. false = it was not Failed (or another generation).
  Task<Result<bool>> Reopen(Guid id, int generation, bool newRequestId = false);

  // true for exactly one caller (the one that may send the "refund sent" email)
  Task<Result<bool>> ClaimEmail(Guid id);

  // Requested refunds (the gateway has not got them yet) and Accepted ones (it has, but they are not final) not
  // touched since `olderThan` whose back-off is due
  Task<Result<IReadOnlyList<CardRefund>>> ListOpen(DateTime olderThan, int limit);

  Task<Result<IReadOnlyList<CardRefund>>> ListByStatus(CardRefundStatus status, int limit);

  // one more unclear attempt (of this generation): pushes the next try out; returns the new attempt count
  Task<Result<int>> Backoff(Guid id, int generation);

  // waiting on somebody else (a provider refund that is not final yet): pushes the next look out WITHOUT counting an
  // attempt, so a long wait never uses up the attempts a later transient failure needs. The wait's start is recorded
  // by the first call; the result is true when the wait has lasted longer than `stuckAfter` AND no alert was raised
  // for it within `repeatEvery` (so an alert is raised once, then at most that often)
  Task<Result<bool>> Defer(Guid id, int generation, TimeSpan stuckAfter, TimeSpan repeatEvery);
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

  Task<Result<CardRefund?>> StartRequest(Guid bookingId, string attemptId);

  // AFTER the commit; never throws
  Task Send(CardRefund refund);

  // a refund.* webhook for an "ssr_" request id
  Task<RefundEventResult> OnEvent(string requestId, string? gatewayRefundId, string status);

  // the refund of a booking (null = none)
  Task<Result<CardRefund?>> ForBooking(Guid bookingId);

  // the worker: finish Requested refunds a crash or an outage left open
  Task<int> RetryOpen(DateTime olderThan, int limit = 50);

  // admin: send a Failed refund again. The same request id while the failure is ambiguous; a NEW one only after the
  // gateway authoritatively failed it and the outstanding amount was reconciled. Returns the status it ended in.
  Task<Result<CardRefundStatus?>> AdminRetry(Guid id);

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

  // waiting on a provider refund that is still not final (or has a status we do not know) for this long is not normal:
  // one alert, then a reminder this often
  public static readonly TimeSpan StuckAfter = TimeSpan.FromDays(3);
  public static readonly TimeSpan StuckRepeat = TimeSpan.FromDays(1);

  public Task<Result<CardRefund?>> RecordDue(Guid bookingId, decimal amount) => refunds.RecordDue(bookingId, amount);

  public Task<Result<CardRefund?>> StartRequest(Guid bookingId, string attemptId) => refunds.StartRequest(bookingId, attemptId);

  public Task<Result<CardRefund?>> ForBooking(Guid bookingId) => refunds.GetForBooking(bookingId);

  public Task<Result<IReadOnlyList<CardRefund>>> List(CardRefundStatus status, int limit) =>
    refunds.ListByStatus(status, limit);

  // the gateway's answer settles OUR refund only when it is about our intent, amount and currency (and, when it says
  // so, our request id): anything else is somebody else's refund and proves nothing about ours
  public static bool IsOurs(CardRefund r, RefundOutcome o) =>
    !string.IsNullOrWhiteSpace(o.RefundId)
    && r.IntentId != null
    && o.PaymentIntentId == r.IntentId
    && o.Amount == r.SendAmount
    && o.Currency == "SGD"
    && o.RequestId == r.RequestId;

  public async Task Send(CardRefund refund)
  {
    try
    {
      if (refund.Status != CardRefundStatus.Requested)
        return;
      // BEFORE any create: what the provider already refunded against this payment (a dashboard refund included) is
      // subtracted from what is owed, so the same entitlement is never paid twice
      var decided = await this.Reconcile(refund);
      if (decided == null)
        return;
      refund = decided;
      var o = await gateway.Refund(refund);
      switch (o.Kind)
      {
        case RefundKind.Created when !IsOurs(refund, o):
          logger.LogError("Refund {RefundId}: the gateway answered with a refund that is not ours; treated as unclear", refund.Id);
          await this.Unclear(refund);
          break;
        case RefundKind.Created:
          await this.Moved(await this.ApplyChecked(refund, o.Status, o.RefundId, o.Arn));
          break;
        case RefundKind.Refused when o.RefundId != null && !IsOurs(refund, o):
          logger.LogError("Refund {RefundId}: the gateway answered with a refund that is not ours; treated as unclear", refund.Id);
          await this.Unclear(refund);
          break;
        case RefundKind.Refused:
          logger.LogError("Refund {RefundId} (booking {BookingId}) was refused: {Reason}", refund.Id, refund.BookingId, o.Reason);
          // the verified FAILED refund's id is kept: it is what proves the request id is consumed (and what the admin
          // retry reconciles before rotating to a new one)
          await refunds.Apply(refund.Id, refund.Generation, CardRefundStatus.Failed, o.RefundId, null, o.Reason);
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

  // null = nothing to create now (settled by the provider's other refund, parked, or retried later)
  private async Task<CardRefund?> Reconcile(CardRefund refund)
  {
    // a refund the gateway already holds is only polled, never created again
    if (refund.AirwallexRefundId != null || refund.IntentId == null)
      return refund;
    var listed = await gateway.RefundsOf(refund.IntentId);
    if (listed == null)
    {
      // cannot prove what is owed: create nothing, look again later
      logger.LogWarning("Refund {RefundId}: the payment's refunds cannot be read; nothing is created now", refund.Id);
      await this.Unclear(refund);
      return null;
    }
    // our own request id in the listing = a create that took effect; the normal flow adopts it. The gateway holds that key
    // at ITS amount: that amount is what we follow (never the full Amount under a key held for less)
    var mine = listed.FirstOrDefault(x => x.RequestId == refund.RequestId);
    if (mine != null)
    {
      if (mine.Amount == refund.SendAmount)
        return refund;
      if (refund.RequestedAmount == null && mine.Amount > 0 && mine.Amount < refund.Amount)
      {
        var adopt = await refunds.SetSendAmount(refund.Id, refund.Generation, mine.Amount);
        if (adopt.IsSuccess()
            && (await refunds.Get(refund.Id)).SuccessOrDefault() is { Status: CardRefundStatus.Requested, RequestedAmount: { } held } adopted
            && adopted.Generation == refund.Generation && held == mine.Amount)
          return adopted;
      }
      logger.LogError("Refund {RefundId}: the gateway holds this request id at another amount than we would send; not created", refund.Id);
      await this.Unclear(refund);
      return null;
    }
    // a refund in another (or no) currency cannot be subtracted from SGD: the listing is unreadable for our purpose
    if (listed.Any(x => !x.Failed && x.Currency != "SGD"))
    {
      logger.LogWarning("Refund {RefundId}: the payment has a refund that is not in SGD; nothing is created now", refund.Id);
      await this.Unclear(refund);
      return null;
    }
    var external = listed.Where(x => !x.Failed).Sum(x => x.Amount);
    var remaining = refund.Amount - external;
    if (remaining <= 0)
    {
      // a provider refund that is still pending can fail later: never decide "already refunded" on it
      if (listed.Any(x => !x.Failed && !x.Final))
      {
        logger.LogWarning("Refund {RefundId}: waiting for the provider's pending refund of this payment to finish before settling", refund.Id);
        await this.WaitOnProvider(refund);
        return null;
      }
      logger.LogWarning("Refund {RefundId} (booking {BookingId}) is already refunded at the provider: nothing is created", refund.Id, refund.BookingId);
      await refunds.Apply(refund.Id, refund.Generation, CardRefundStatus.Settled, null, null, "settled_externally");
      return null;
    }
    if (refund.RequestedAmount is { } fixedAmount)
    {
      // the key's amount is fixed and our key is not at the gateway: if what the provider holds changed since (more
      // refunded: it no longer fits; a counted one failed: it would underpay), it is decided again by an admin retry
      if (fixedAmount != remaining)
      {
        logger.LogError("Refund {RefundId}: the provider's refunds changed since the amount was fixed; parked for the admin", refund.Id);
        await refunds.Apply(refund.Id, refund.Generation, CardRefundStatus.Failed, null, null, "entitlement_changed");
        return null;
      }
      return refund;
    }
    if (remaining >= refund.Amount)
      return refund;
    // the create must ALWAYS use the persisted amount: if it cannot be persisted, nothing is created (retried later)
    var set = await refunds.SetSendAmount(refund.Id, refund.Generation, remaining);
    if (set.IsFailure())
    {
      logger.LogError("Refund {RefundId}: the amount to send could not be stored; nothing is created now", refund.Id);
      await this.Unclear(refund);
      return null;
    }
    var again = await refunds.Get(refund.Id);
    // false from the write = another worker fixed it first: use what is stored, but only if it still fits
    if (again.IsSuccess() && again.SuccessOrDefault() is { Status: CardRefundStatus.Requested, RequestedAmount: { } stored } now
        && now.Generation == refund.Generation && stored <= remaining)
      return now;
    await this.Unclear(refund);
    return null;
  }

  // Settled is only recorded when the payment is NOT underpaid. A refund whose amount was cut because the provider had
  // already refunded part of it (RequestedAmount) is verified first: while one of those provider refunds is still pending
  // it stays Accepted (polled), and once everything is final a shortfall ends it as Failed 'underpaid' (alert + admin
  // worklist) instead of Settled.
  private async Task<Result<CardRefund?>> ApplyChecked(CardRefund r, CardRefundStatus to, string? gatewayRefundId, string? arn)
  {
    if (to == CardRefundStatus.Settled && r.RequestedAmount != null && r.IntentId != null)
    {
      var listed = await gateway.RefundsOf(r.IntentId);
      if (listed == null)
        to = CardRefundStatus.Accepted; // cannot verify now: stay open, polled again
      else
      {
        var others = listed.Where(x => !x.Failed && x.Id != gatewayRefundId && x.Id != r.AirwallexRefundId && x.RequestId != r.RequestId).ToList();
        if (others.Any(x => !x.Final))
        {
          to = CardRefundStatus.Accepted; // a pending provider refund we counted may still fail
          await this.WaitOnProvider(r);
        }
        else if (others.Sum(x => x.Amount) + r.RequestedAmount.Value < r.Amount)
        {
          logger.LogError("ALERT refund {RefundId} (booking {BookingId}) is underpaid: the provider's other refund failed after the amount was cut; needs an admin", r.Id, r.BookingId);
          return await refunds.Apply(r.Id, r.Generation, CardRefundStatus.Failed, gatewayRefundId, arn, "underpaid");
        }
      }
    }
    return await refunds.Apply(r.Id, r.Generation, to, gatewayRefundId, arn, null);
  }

  // wait without counting an attempt; the alert counts from when THIS wait began (not from the refund's creation)
  private async Task WaitOnProvider(CardRefund refund)
  {
    var wait = await refunds.Defer(refund.Id, refund.Generation, StuckAfter, StuckRepeat);
    if (wait.IsSuccess() && wait.SuccessOrDefault())
      logger.LogError("ALERT refund {RefundId} (booking {BookingId}) has waited more than {Days} days on a provider refund that is not final: an admin must look at the payment", refund.Id, refund.BookingId, StuckAfter.TotalDays);
  }

  private async Task Unclear(CardRefund refund)
  {
    var n = await refunds.Backoff(refund.Id, refund.Generation);
    if (n.IsSuccess() && n.SuccessOrDefault() >= MaxAttempts)
    {
      logger.LogError("Refund {RefundId} (booking {BookingId}) could not be created after {Attempts} attempts", refund.Id, refund.BookingId, MaxAttempts);
      await refunds.Apply(refund.Id, refund.Generation, CardRefundStatus.Failed, null, null, "gateway_unreachable");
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
    var sent = await mail.NotifyCardRefundSent(new CardRefundNotice { Booking = booking, Card = card, Amount = r.SendAmount });
    if (sent.IsFailure())
      logger.LogError("Could not send the refund-sent email for refund {RefundId} ({Type})", r.Id, sent.FailureOrDefault()?.GetType().Name);
  }

  // "ssr_{refundId:N}" or "ssr_{refundId:N}_{generation}"
  public static bool TryParseRequestId(string requestId, out Guid id, out int generation)
  {
    id = Guid.Empty;
    generation = 0;
    if (!requestId.StartsWith("ssr_", StringComparison.Ordinal) || requestId.Length < 36)
      return false;
    if (!Guid.TryParseExact(requestId[4..36], "N", out id))
      return false;
    if (requestId.Length == 36)
      return true;
    return requestId[36] == '_' && int.TryParse(requestId[37..], out generation) && generation > 0;
  }

  // The event only says WHICH refund to look at: the status that is applied is what the gateway answers when asked
  // about that refund id, and only when the answer is ours (intent, amount, currency, request id).
  public async Task<RefundEventResult> OnEvent(string requestId, string? gatewayRefundId, string status)
  {
    if (!TryParseRequestId(requestId, out var id, out var generation))
      return RefundEventResult.Ignored;
    if (string.IsNullOrWhiteSpace(gatewayRefundId) || Map(status) == null)
      return RefundEventResult.Ignored;
    var row = await refunds.Get(id);
    if (row.IsFailure())
      return RefundEventResult.Retry;
    if (row.SuccessOrDefault() is not { } ours)
      return RefundEventResult.Ignored;
    if (ours.Generation != generation)
    {
      logger.LogWarning("Refund {RefundId}: an event of an earlier request generation was ignored", id);
      return RefundEventResult.Ignored;
    }
    if (ours.AirwallexRefundId != null && ours.AirwallexRefundId != gatewayRefundId)
    {
      logger.LogError("Refund {RefundId}: an event for another gateway refund id was ignored", id);
      return RefundEventResult.Ignored;
    }
    // the event only says WHICH refund to look at; what is applied is what the gateway answers
    var seen = await gateway.GetRefund(gatewayRefundId);
    if (seen.Kind == RefundKind.Unknown)
      return RefundEventResult.Retry;
    if (seen.RefundId != gatewayRefundId || !IsOurs(ours, seen))
    {
      logger.LogError("Refund {RefundId}: an event whose refund is not ours (id, intent, amount, currency or request) was ignored", id);
      return RefundEventResult.Ignored;
    }
    var to = seen.Kind == RefundKind.Refused ? CardRefundStatus.Failed : seen.Status;
    // the generation is the one read BEFORE the (slow) gateway lookup: if an admin reopened meanwhile, this is stale
    var moved = to == CardRefundStatus.Failed
      ? await refunds.Apply(id, ours.Generation, to, gatewayRefundId, seen.Arn, "gateway_failed")
      : await this.ApplyChecked(ours, to, gatewayRefundId, seen.Arn);
    if (moved.IsFailure())
      return RefundEventResult.Retry;
    if (to == CardRefundStatus.Failed && moved.SuccessOrDefault() != null)
      logger.LogError("Refund {RefundId} ended as failed at the gateway", id);
    await this.Moved(moved);
    return moved.SuccessOrDefault() != null ? RefundEventResult.Applied : RefundEventResult.Ignored;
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
      // a refund the gateway holds is POLLED until it is final (settled / failed): a webhook may never arrive
      if (r.AirwallexRefundId != null)
      {
        var seen = await gateway.GetRefund(r.AirwallexRefundId);
        if (seen.Kind == RefundKind.Unknown || seen.RefundId != r.AirwallexRefundId || !IsOurs(r, seen))
          await refunds.Backoff(r.Id, r.Generation);
        else if (seen.Kind == RefundKind.Created)
          await this.Moved(await this.ApplyChecked(r, seen.Status, seen.RefundId, seen.Arn));
        else
          await refunds.Apply(r.Id, r.Generation, CardRefundStatus.Failed, seen.RefundId, null, seen.Reason);
      }
      else if (r.Status == CardRefundStatus.Requested)
        await this.Send(r);
      var again = await refunds.Get(r.Id);
      if (again.IsSuccess() && again.SuccessOrDefault() is { } now)
      {
        if (now.Status != r.Status)
          n++;
        else if (now.Status == CardRefundStatus.Accepted)
          await refunds.Backoff(r.Id, r.Generation);
      }
    }
    return n;
  }

  public async Task<Result<CardRefundStatus?>> AdminRetry(Guid id)
  {
    var got = await refunds.Get(id);
    if (got.IsFailure())
      return got.FailureOrDefault()!;
    if (got.SuccessOrDefault() is not { Status: CardRefundStatus.Failed } failed)
      return (CardRefundStatus?)null;
    // The gateway AUTHORITATIVELY failed it (it created the refund and says FAILED, or rejected it outright): its
    // request id is consumed, so a retry needs a NEW one - but only once the outstanding amount is reconciled, so a
    // refund that actually went through by another route is never paid twice. An ambiguous failure keeps its key
    // (the gateway answers a replay with whatever it already did).
    // 'underpaid' = our partial refund WAS paid and the provider's other refund then failed: the retry sends only the
    // shortfall under a fresh key (Send reconciles what the payment holds first; a shortfall paid by hand settles it)
    var underpaid = failed.FailureReason == "underpaid";
    var authoritative = underpaid || failed.AirwallexRefundId != null || failed.FailureReason == "gateway_rejected";
    if (authoritative && !underpaid)
    {
      if (failed.IntentId == null)
        return new CardOperationException(CardFailureKind.Conflict, CardCodes.RefundOutstanding, "The refund has no payment to refund against");
      var so = await gateway.RefundedSoFar(failed.IntentId);
      if (so == null)
        return new CardOperationException(CardFailureKind.Unavailable, CardCodes.GatewayUnavailable, "The refunds of this payment cannot be read now: try again shortly");
      // What is still OWED is the booking's entitlement (what we owed the card) minus EVERYTHING already refunded on
      // the payment, whoever issued it (settled by us, or by hand on the dashboard): not the payment's headroom, which
      // is larger whenever a termination fee was kept. Anything already refunded means a person reconciles first.
      if (failed.Amount - so.Value < failed.Amount || failed.CapturedAmount - so.Value < failed.Amount)
        return new CardOperationException(
          CardFailureKind.Conflict,
          CardCodes.RefundOutstanding,
          "The payment already has refunds against it (some may have been made outside this system): reconcile them on the provider's dashboard first"
        );
    }
    var reopened = await refunds.Reopen(id, failed.Generation, newRequestId: authoritative);
    if (reopened.IsFailure())
      return reopened.FailureOrDefault()!;
    if (!reopened.SuccessOrDefault())
      return (CardRefundStatus?)null;
    var r = await refunds.Get(id);
    if (r.IsSuccess() && r.SuccessOrDefault() is { } row)
      await this.Send(row);
    logger.LogWarning("Admin retried refund {RefundId} ({Key})", id, authoritative ? "new request id" : "same request id");
    var final = await refunds.Get(id);
    return final.IsFailure() ? final.FailureOrDefault()! : final.SuccessOrDefault()?.Status;
  }

  public async Task NotifyTerminated(Booking.Booking booking, CardRefund refund)
  {
    try
    {
      var card = (await cards.GetById(refund.SavedCardId)).SuccessOrDefault();
      var r = await mail.NotifyCardTerminated(new CardRefundNotice { Booking = booking, Card = card, Amount = refund.SendAmount });
      if (r.IsFailure())
        logger.LogError("Failed to notify booking terminated (card) ({Type})", r.FailureOrDefault()?.GetType().Name);
    }
    catch (Exception e)
    {
      logger.LogError("Failed to notify booking terminated (card) ({Type})", e.GetType().Name);
    }
  }
}
