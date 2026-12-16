using CSharp_Result;
using Domain.Booking;
using Microsoft.Extensions.Logging;

namespace Domain.Card;

// what the gateway says an intent is right now (the only truth for an unresolved charge)
public enum GatewayIntentState
{
  RequiresCapture,
  Cancelled,
  Succeeded,

  // nothing held yet (waiting for a payment method / customer action / review): cancel to be safe
  Open,
  Other,
}

public record GatewayIntent
{
  public required string IntentId { get; init; }
  public required GatewayIntentState State { get; init; }
  public decimal Amount { get; init; }
  public decimal CapturedAmount { get; init; }

  // what the gateway reports; anything but the charge's own currency never settles it
  public string Currency { get; init; } = "SGD";
}

// a charge that still needs a final answer, with what the booking looks like now
public record UnresolvedCharge
{
  public required CardCharge Charge { get; init; }
  public required BookStatus BookingStatus { get; init; }
}

// Turns every Unknown charge and every orphaned Authorized hold into a FINAL state by asking the
// gateway (never by guessing). Safe to run any number of times, concurrently, and after a crash.
public class CardChargeReconciler(
  ICardChargeRepository charges,
  ICardPaymentGateway gateway,
  ICardRepository cards,
  ILogger<CardChargeReconciler> logger
)
{
  public record Report(int Voided, int Left);

  public async Task<Report> Run(DateTime olderThan, int limit = 50, CancellationToken ct = default)
  {
    var list = await charges.ListUnresolved(olderThan, limit);
    if (list.IsFailure())
    {
      logger.LogError(list.FailureOrDefault(), "Could not list unresolved card charges");
      return new Report(0, 0);
    }
    int voided = 0,
      left = 0;
    foreach (var u in list.SuccessOrDefault()!)
    {
      // stopping: nothing further is dispatched; unresolved charges stay durable for the next worker
      ct.ThrowIfCancellationRequested();
      try
      {
        if (await this.One(u))
          voided++;
        else
        {
          left++;
          await charges.Backoff(u.Charge.Id, u.Charge.State);
        }
      }
      catch (Exception e)
      {
        left++;
        await charges.Backoff(u.Charge.Id, u.Charge.State);
        logger.LogError("Reconciling card charge {ChargeId} failed ({Type})", u.Charge.Id, e.GetType().Name);
      }
    }
    return new Report(voided, left);
  }

  // webhook / admin entry: settle one charge against the gateway through the same guarded path
  public Task<bool> ReconcileOne(UnresolvedCharge u) => this.One(u);

  // true = the charge reached a final state
  private async Task<bool> One(UnresolvedCharge u)
  {
    var c = u.Charge;
    // a hold that belongs to a booking that is really buying / recovering is the capture path's, and a booking
    // parked for manual intervention keeps its hold (Authorized OR Unknown) until the operator decides
    if (u.BookingStatus is BookStatus.Buying or BookStatus.Recovering or BookStatus.RequireManualIntervention)
      return false;
    if (c.State == CardChargeState.Authorized)
      return await this.Cancel(c, string.IsNullOrWhiteSpace(c.IntentId) ? null : c.IntentId, CardChargeState.Authorized);

    // Unknown: ask the gateway what actually happened
    var intentId = string.IsNullOrWhiteSpace(c.IntentId) ? null : c.IntentId;
    var seen = intentId != null ? await gateway.Inspect(intentId) : await gateway.FindByOrder(c.OrderId);
    if (seen.IsFailure())
    {
      // the failure can wrap a provider-derived parse error: only its type is logged
      logger.LogWarning("Gateway lookup for charge {ChargeId} failed ({Type}); will retry", c.Id, seen.FailureOrDefault()?.GetType().Name);
      return false;
    }
    var intent = seen.SuccessOrDefault();
    if (intent == null)
    {
      // An EMPTY answer is not proof that nothing is held (eventual consistency, a lost create).
      // A recorded intent id that the gateway cannot find needs a human; an order we never got an
      // intent id for is settled by re-issuing the idempotent create and CONFIRMING the cancel.
      if (intentId != null)
      {
        logger.LogError("Charge {ChargeId}: gateway has no intent {IntentId}; needs a human", c.Id, intentId);
        return false;
      }
      var customer = await cards.GetCustomerId(c.UserId);
      if (customer.IsFailure() || customer.SuccessOrDefault() is not { } customerId)
        return false;
      return await gateway.SettleOrder(c, customerId) && await Close(c, CardChargeState.Unknown, null);
    }

    switch (intent.State)
    {
      case GatewayIntentState.Cancelled:
        return await Close(c, CardChargeState.Unknown, intent.IntentId);
      case GatewayIntentState.RequiresCapture:
      case GatewayIntentState.Open:
        // the booking was never moved to Buying (that only happens with a recorded authorisation):
        // release the hold, the booking re-authorises on its next turn
        return await this.Cancel(c, intent.IntentId, CardChargeState.Unknown);
      default:
        logger.LogError(
          "Charge {ChargeId} intent {IntentId} is {State} at the gateway: needs a human (refund path)",
          c.Id,
          intent.IntentId,
          intent.State
        );
        return false;
    }
  }

  private async Task<bool> Cancel(CardCharge c, string? intentId, CardChargeState from)
  {
    if (intentId == null)
      return false;
    // claim THIS charge for voiding first (atomic, under the user lock): a capture that took the
    // authorisation first wins, and a booking that is buying / recovering / parked keeps its hold
    var claimed = await charges.ClaimVoid(c.Id, from, intentId, bookingMustBeIdle: true);
    if (claimed.IsFailure() || !claimed.SuccessOrDefault())
      return false;
    // MarkVoided only after the gateway CONFIRMS the intent is cancelled; otherwise it stays Voiding for the worker
    if (!await gateway.Void(c.Id, intentId))
      return false;
    var t = await charges.MarkVoided(c.Id);
    return t.IsSuccess() && t.SuccessOrDefault();
  }

  private async Task<bool> Close(CardCharge c, CardChargeState from, string? intentId)
  {
    var t = await charges.Transition(c.Id, from, CardChargeState.Voided, intentId);
    return t.IsSuccess() && t.SuccessOrDefault();
  }
}
