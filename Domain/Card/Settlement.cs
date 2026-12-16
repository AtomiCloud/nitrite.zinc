using CSharp_Result;
using Microsoft.Extensions.Logging;

namespace Domain.Card;

// CARD-V1 section 2.5: what happens to the money once a seat is secured (capture) or the
// attempt ends without a ticket (void).
//
// Capture and void are MUTUALLY EXCLUSIVE durable claims on one exact charge id: Authorized ->
// Capturing (Complete) or Authorized -> Voiding (every exit without a ticket). The claim is a guarded
// write under the per-user lock, made in the booking transaction (so it commits or rolls back with
// the booking change) BEFORE any gateway call. Whatever a crash or an outage leaves claimed is
// finished by the worker with the same idempotent request ids (ssk_ / ssv_).
public enum CaptureKind
{
  // the gateway says the money is captured
  Captured,

  // unclear (timeout / 5xx / auth / validation / provider state not readable): retried with the SAME request id
  Unknown,

  // provider state was read and the capture can not happen (card refused it, or the intent is cancelled / expired)
  Refused,
}

public record CaptureOutcome
{
  public required CaptureKind Kind { get; init; }
  public decimal Amount { get; init; }
  public string? Code { get; init; }

  // Refused only: the authorisation is still open at the gateway and has to be released
  public bool HoldOpen { get; init; }
}

// what Complete must do after its commit
public record CompletionClaim
{
  public CardCharge? Capture { get; init; }
  public CardCharge? Void { get; init; }
}

public interface ICardSettlement
{
  // INSIDE the booking transaction (Complete): the Authorized charge of THIS buy attempt becomes Capturing.
  // attemptId null = the admin path: the booking's one Authorized charge. When the attempt has no capturable
  // charge (it was voided, or never existed) the ticket is still delivered, a replacement attempt's hold is
  // claimed for voiding (never captured for this ticket) and an unpaid-ticket row lands on the D4 worklist.
  Task<Result<CompletionClaim>> BeginCompletion(Guid bookingId, Guid? attemptId);

  // INSIDE the booking transaction of every exit without a ticket: the booking's Authorized charge becomes
  // Voiding. null = nothing authorised.
  Task<Result<CardCharge?>> BeginVoid(Guid bookingId);

  // the booking's current attempt (live charge), read under the per-user lock; null when none is live
  Task<Result<CardCharge?>> CurrentAttempt(Guid bookingId);

  // AFTER the commit; never throw. Captured / CaptureFailed, or left Capturing for the worker.
  Task Capture(CardCharge claimed);

  // AFTER the commit: cancel the claimed authorisation; Voided only when the gateway confirms.
  Task Void(CardCharge claimed);

  // the worker: retry claimed operations older than `olderThan`; each returns how many ended
  Task<int> RetryCaptures(DateTime olderThan, int limit = 50, CancellationToken ct = default);

  Task<int> RetryVoids(DateTime olderThan, int limit = 50, CancellationToken ct = default);

  // holds still open behind a refused capture
  Task<int> RetryReleases(DateTime olderThan, int limit = 50, CancellationToken ct = default);

  // admin: release one unresolved hold by hand. false = refused (not an open hold, or its booking is
  // still buying / bought / recovering) or the gateway could not confirm the cancel.
  Task<Result<bool>> AdminVoid(Guid chargeId);

  // admin: write off a CaptureFailed charge once its hold is released
  Task<Result<bool>> AdminResolve(Guid chargeId);

  // a payment_intent.* webhook for an "ssa_" request id: read the provider's truth and settle through
  // the same guarded transitions as the worker. Never throws.
  Task OnChargeEvent(string requestId);
}

public class CardSettlement(
  ICardChargeRepository charges,
  ICardPaymentGateway gateway,
  CardChargeReconciler reconciler,
  ILogger<CardSettlement> logger
) : ICardSettlement
{
  // how long a claimed operation may stay unresolved before we shout (the worker keeps retrying)
  public static readonly TimeSpan AlertAfter = TimeSpan.FromMinutes(10);

  // an Authorized / Unknown hold younger than this is never released automatically (the sweep uses the same age)
  public static readonly TimeSpan OrphanAge = TimeSpan.FromMinutes(2);

  public async Task<Result<CompletionClaim>> BeginCompletion(Guid bookingId, Guid? attemptId)
  {
    var cap = await charges.StartCapture(bookingId, attemptId);
    if (cap.IsFailure())
      return cap.FailureOrDefault()!;
    if (cap.SuccessOrDefault() is { } captured)
      return new CompletionClaim { Capture = captured };
    // this ticket has no capturable authorisation: release any replacement hold, and keep the debt visible
    var voidClaim = await charges.StartVoid(bookingId);
    if (voidClaim.IsFailure())
      return voidClaim.FailureOrDefault()!;
    var unpaid = await charges.RecordUnpaid(bookingId, attemptId);
    if (unpaid.IsFailure())
      return unpaid.FailureOrDefault()!;
    return new CompletionClaim { Void = voidClaim.SuccessOrDefault() };
  }

  public Task<Result<CardCharge?>> BeginVoid(Guid bookingId) => charges.StartVoid(bookingId);

  public Task<Result<CardCharge?>> CurrentAttempt(Guid bookingId) => charges.GetCurrentLocked(bookingId);

  public async Task Capture(CardCharge claimed)
  {
    try
    {
      var o = await gateway.Capture(claimed);
      switch (o.Kind)
      {
        case CaptureKind.Captured:
          await charges.MarkCaptured(claimed.Id, o.Amount);
          if (o.Amount != claimed.Amount)
            logger.LogError(
              "Capture of charge {ChargeId} (booking {BookingId}) took {Captured} of {Owed}: the shortfall needs an admin",
              claimed.Id,
              claimed.BookingId,
              o.Amount,
              claimed.Amount
            );
          break;
        case CaptureKind.Refused:
          // the ticket is already delivered: the admin chases payment from the CaptureFailed list (D4);
          // an authorisation that is still open is released on its own track
          var marked = await charges.MarkCaptureFailed(claimed.Id, o.Code, o.HoldOpen);
          logger.LogError("Capture of charge {ChargeId} (booking {BookingId}) was refused: {Code}", claimed.Id, claimed.BookingId, o.Code);
          // the hold is released ONLY once the refusal is durably recorded: a failed or lost transition leaves the
          // charge Capturing for the worker to retry, and a cancelled hold would turn that retry into a false refusal
          if (o.HoldOpen && marked.IsSuccess() && marked.SuccessOrDefault())
            await this.Release(claimed);
          else if (o.HoldOpen)
          {
            logger.LogWarning("Refusal of charge {ChargeId} was not recorded; its hold is kept and the worker retries", claimed.Id);
            await charges.Backoff(claimed.Id);
          }
          break;
        default:
          logger.LogWarning("Capture of charge {ChargeId} is unclear; the worker retries", claimed.Id);
          await charges.Backoff(claimed.Id);
          break;
      }
    }
    catch (Exception e)
    {
      logger.LogError("Capture of charge {ChargeId} failed unexpectedly ({Type}); the worker retries", claimed.Id, e.GetType().Name);
    }
  }

  public async Task Void(CardCharge claimed)
  {
    try
    {
      if (claimed.IntentId == null || claimed.State != CardChargeState.Voiding)
        return;
      // true only when the gateway CONFIRMS the intent is cancelled
      if (await gateway.Void(claimed.Id, claimed.IntentId))
        await charges.MarkVoided(claimed.Id);
      else
      {
        logger.LogWarning("Could not confirm the void of charge {ChargeId}; the worker retries", claimed.Id);
        await charges.Backoff(claimed.Id);
      }
    }
    catch (Exception e)
    {
      logger.LogError("Voiding charge {ChargeId} failed unexpectedly ({Type}); the worker retries", claimed.Id, e.GetType().Name);
    }
  }

  private async Task Release(CardCharge c)
  {
    if (c.IntentId == null)
      return;
    if (await gateway.Void(c.Id, c.IntentId))
      await charges.MarkReleased(c.Id);
    else
      await charges.Backoff(c.Id);
  }

  public async Task<int> RetryCaptures(DateTime olderThan, int limit = 50, CancellationToken ct = default)
  {
    var list = await charges.ListCapturing(olderThan, limit);
    if (list.IsFailure())
    {
      logger.LogError(list.FailureOrDefault(), "Could not list capturing charges");
      return 0;
    }
    var ended = 0;
    foreach (var c in list.SuccessOrDefault()!)
    {
      ct.ThrowIfCancellationRequested();
      if (DateTime.UtcNow - c.UpdatedAt > AlertAfter)
        logger.LogError("Charge {ChargeId} (booking {BookingId}) has been Capturing for over {Minutes} minutes", c.Id, c.BookingId, AlertAfter.TotalMinutes);
      await this.Capture(c);
      var again = await charges.Get(c.Id);
      if (again.IsSuccess() && again.SuccessOrDefault() is { State: not CardChargeState.Capturing })
        ended++;
    }
    return ended;
  }

  public async Task<int> RetryVoids(DateTime olderThan, int limit = 50, CancellationToken ct = default)
  {
    var list = await charges.ListVoiding(olderThan, limit);
    if (list.IsFailure())
    {
      logger.LogError(list.FailureOrDefault(), "Could not list voiding charges");
      return 0;
    }
    var ended = 0;
    foreach (var c in list.SuccessOrDefault()!)
    {
      ct.ThrowIfCancellationRequested();
      if (DateTime.UtcNow - c.UpdatedAt > AlertAfter)
        logger.LogError("Charge {ChargeId} (booking {BookingId}) has been Voiding for over {Minutes} minutes", c.Id, c.BookingId, AlertAfter.TotalMinutes);
      await this.Void(c);
      var again = await charges.Get(c.Id);
      if (again.IsSuccess() && again.SuccessOrDefault() is { State: not CardChargeState.Voiding })
        ended++;
    }
    return ended;
  }

  public async Task<int> RetryReleases(DateTime olderThan, int limit = 50, CancellationToken ct = default)
  {
    var list = await charges.ListReleasePending(olderThan, limit);
    if (list.IsFailure())
    {
      logger.LogError(list.FailureOrDefault(), "Could not list holds to release");
      return 0;
    }
    var ended = 0;
    foreach (var c in list.SuccessOrDefault()!)
    {
      ct.ThrowIfCancellationRequested();
      try
      {
        await this.Release(c);
        var again = await charges.Get(c.Id);
        if (again.IsSuccess() && again.SuccessOrDefault() is { ReleasePending: false })
          ended++;
      }
      catch (Exception e)
      {
        logger.LogError("Releasing the hold of charge {ChargeId} failed ({Type})", c.Id, e.GetType().Name);
      }
    }
    return ended;
  }

  public async Task<Result<bool>> AdminVoid(Guid chargeId)
  {
    var got = await charges.Get(chargeId);
    if (got.IsFailure())
      return got.FailureOrDefault()!;
    if (got.SuccessOrDefault() is not { IntentId: not null } c || c.State is not (CardChargeState.Authorized or CardChargeState.Unknown))
      return false;
    // claimed atomically for THIS charge id under the user lock: a capture that took it first wins, and
    // a hold that belongs to a buying / bought booking is never an admin's
    var claimed = await charges.ClaimVoid(c.Id, c.State, c.IntentId, bookingMustBeIdle: true);
    if (claimed.IsFailure() || !claimed.SuccessOrDefault())
      return claimed;
    logger.LogWarning("Admin released card charge {ChargeId}", c.Id);
    var after = await charges.Get(chargeId);
    if (after.IsSuccess() && after.SuccessOrDefault() is { } v)
      await this.Void(v);
    var final = await charges.Get(chargeId);
    return final.IsSuccess() && final.SuccessOrDefault() is { State: CardChargeState.Voided };
  }

  public Task<Result<bool>> AdminResolve(Guid chargeId) => charges.Resolve(chargeId);

  public async Task OnChargeEvent(string requestId)
  {
    try
    {
      if (!requestId.StartsWith("ssa_", StringComparison.Ordinal) || !Guid.TryParseExact(requestId[4..], "N", out var id))
        return;
      var got = await charges.GetWithBookingStatus(id);
      if (got.IsFailure() || got.SuccessOrDefault() is not { } u)
        return;
      var c = u.Charge;
      switch (c.State)
      {
        case CardChargeState.Capturing:
        case CardChargeState.Voiding:
          if (c.IntentId == null)
            return;
          var seen = await gateway.Inspect(c.IntentId);
          if (seen.IsFailure() || seen.SuccessOrDefault() is not { } i)
            return;
          // the event settles THIS charge only when the provider's answer is about its own intent, amount and currency
          if (i.IntentId != c.IntentId || i.Amount != c.Amount || i.Currency != "SGD")
          {
            logger.LogError("A charge event for {ChargeId} came back for another intent, amount or currency; ignored", c.Id);
            return;
          }
          if (c.State == CardChargeState.Capturing && i.State == GatewayIntentState.Succeeded && i.CapturedAmount == c.Amount)
            await charges.MarkCaptured(c.Id, i.CapturedAmount);
          else if (c.State == CardChargeState.Capturing && i.State == GatewayIntentState.Cancelled)
            await charges.MarkCaptureFailed(c.Id, "intent_cancelled", false);
          else if (c.State == CardChargeState.Voiding && i.State == GatewayIntentState.Cancelled)
            await charges.MarkVoided(c.Id);
          break;
        case CardChargeState.Authorized:
        case CardChargeState.Unknown:
          // a late event must not release a hold the capture path or an operator still owns: automatic voiding
          // waits for the same age the sweep uses (confirmed exits void in their own transaction)
          if (DateTime.UtcNow - c.UpdatedAt < OrphanAge)
            return;
          await reconciler.ReconcileOne(u);
          break;
      }
    }
    catch (Exception e)
    {
      logger.LogError("Reconciling a charge event failed ({Type})", e.GetType().Name);
    }
  }
}
