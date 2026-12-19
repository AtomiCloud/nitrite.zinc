using System.Security.Cryptography;
using System.Text;
using App.Error.Common;
using App.Error.V1;
using App.Utility;
using CSharp_Result;
using Domain.Card;
using Domain.Exceptions;
using Domain.Payment;
using Domain.Withdrawal;

namespace App.Modules.Payments.Airwallex;

public class AirwallexWebhookService(
  IPaymentService paymentService,
  IWithdrawalService withdrawalService,
  ICardService cardService,
  AirwallexEventAdapter adapter,
  AirwallexHmacCalculator airwallexHmacCalculator,
  ILogger<AirwallexWebhookService> logger,
  Domain.Card.ICardSettlement? cardSettlement = null,
  Domain.Card.ICardRefunds? cardRefunds = null,
  Domain.PayNow.IPayNowOrderService? payNowOrders = null,
  Domain.PayNow.IPayNowRefundService? payNowRefunds = null
)
{
  // Entry point for the HTTP endpoint: the signature is checked against the
  // ORIGINAL request bytes, before anything is parsed, so a valid delivery can
  // never be rejected by our own model binding or re-serialization.
  public Task<Result<Unit>> ProcessRaw(string timestamp, string rawBody, string signature)
  {
    return this.Verify(timestamp, rawBody, signature)
      .ThenAwait(_ =>
      {
        var evt = AirwallexEventParser.Parse(rawBody);
        if (evt == null)
        {
          logger.LogWarning("Ignoring signed Airwallex webhook that is not a JSON object");
          return Task.FromResult(new Unit().ToResult());
        }
        return this.Route(evt, rawBody);
      });
  }

  // Entry point for the HTTP endpoint with the raw bytes: verified byte-for-byte, parsed after
  public Task<Result<Unit>> ProcessRaw(string timestamp, byte[] rawBody, string signature)
  {
    return airwallexHmacCalculator
      .Compute(timestamp, rawBody)
      .ToAsyncResult()
      .Then(x =>
        SignatureMatches(x, signature)
          ? new Unit().ToResult()
          : new Unauthorized("Incorrect Signature", [], []).ToException()
      )
      .ThenAwait(_ =>
      {
        var text = new global::System.Text.UTF8Encoding(false).GetString(rawBody);
        var evt = AirwallexEventParser.Parse(text);
        if (evt == null)
        {
          logger.LogWarning("Ignoring signed Airwallex webhook that is not a JSON object");
          return Task.FromResult(new Unit().ToResult());
        }
        return this.Route(evt, text);
      });
  }

  // Already-parsed entry point (signature over the payload string supplied)
  public Task<Result<Unit>> ProcessEvent(
    AirwallexEvent evt,
    string timestamp,
    string payload,
    string signature
  )
  {
    return this.Verify(timestamp, payload, signature).ThenAwait(_ => this.Route(evt));
  }

  private Task<Result<Unit>> Verify(string timestamp, string payload, string signature)
  {
    return airwallexHmacCalculator
      .Compute(timestamp, payload)
      .ToAsyncResult()
      .Then(x =>
        SignatureMatches(x, signature)
          ? new Unit().ToResult()
          // Never echo the computed digest (or the supplied one): returning
          // the expected HMAC lets anyone forge a valid signature for any
          // payload by sending it once with a wrong signature.
          : new Unauthorized("Incorrect Signature", [], []).ToException()
      );
  }

  private Task<Result<Unit>> Route(AirwallexEvent evt, string? raw = null)
  {
    var route = AirwallexWebhookRouter.Classify(evt);
    switch (route)
    {
      case WebhookRoute.Transfer:
        return this.ProcessTransfer(evt);
      case WebhookRoute.PayoutTransfer:
        return this.ProcessPayoutTransfer(evt, raw);
      case WebhookRoute.WithdrawalRefund:
        return this.ProcessRefund(evt);
      case WebhookRoute.Deposit:
        return this.ProcessPayment(evt);
      // saved-card lifecycle: re-read the consent from the gateway, then the
      // same code as POST Card/setup/{id}/complete (first to arrive wins)
      case WebhookRoute.CardConsent:
        return cardService.HandleConsentEvent(evt.Data?.Object?.Id ?? string.Empty);
      // payment_intent.* for an "ssa_" request id: read the provider's truth and settle through the same
      // guarded transitions as the worker (Capturing / Voiding / Authorized / Unknown)
      case WebhookRoute.CardCharge:
        return this.ProcessCardCharge(evt);
      // refund.* for an "ssr_" request id: move the CardRefunds row (forward only; stale = acknowledged)
      case WebhookRoute.CardRefund:
        return this.ProcessCardRefund(evt);
      // payment_intent.* for an "ssn_" request id: a POKE; the order is settled from the gateway's own answer
      case WebhookRoute.PayNowOrder when payNowOrders != null:
        return payNowOrders.OnIntentEvent(evt.Data?.Object?.RequestId, evt.Data?.Object?.Id);
      default:
        // route only: the ids of payout / funding / ssn_ events are provider-controlled and never logged
        logger.LogInformation("Airwallex event '{Name}' routed to {Route}: acknowledged, no handler", evt.Name, route);
        return Task.FromResult(new Unit().ToResult());
    }
  }

  private async Task<Result<Unit>> ProcessCardCharge(AirwallexEvent evt)
  {
    if (cardSettlement != null)
      await cardSettlement.OnChargeEvent(evt.Data?.Object?.RequestId ?? string.Empty);
    return new Unit();
  }

  private async Task<Result<Unit>> ProcessCardRefund(AirwallexEvent evt)
  {
    var o = evt.Data.Object;
    var result = cardRefunds == null
      ? Domain.Card.RefundEventResult.Ignored
      : await cardRefunds.OnEvent(o.RequestId ?? string.Empty, o.Id, RefundEventStatus(evt));
    logger.LogInformation(
      "Airwallex card refund event '{Name}' for request '{RequestId}': {Outcome}",
      evt.Name,
      o.RequestId,
      result
    );
    // could not decide now: not acknowledged, so the gateway delivers it again (the poller also finishes it)
    if (result == Domain.Card.RefundEventResult.Retry)
      return new Domain.Card.CardOperationException(
        Domain.Card.CardFailureKind.Unavailable,
        Domain.Card.CardCodes.DependencyUnavailable,
        "The refund event could not be settled now: try again shortly"
      );
    return new Unit();
  }

  // Constant-time compare of the hex digests; empty never matches.
  public static bool SignatureMatches(string expected, string? supplied)
  {
    if (string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(supplied))
      return false;
    return CryptographicOperations.FixedTimeEquals(
      Encoding.UTF8.GetBytes(expected),
      Encoding.UTF8.GetBytes(supplied.Trim().ToLowerInvariant())
    );
  }

  // Deposits: payment_intent.* events resolve a Payment
  private Task<Result<Unit>> ProcessPayment(AirwallexEvent evt)
  {
    var (guid, record, complete) = adapter.ProcessEvent(evt);
    // the router only sends bare-Guid request ids here; stay safe regardless
    if (guid == null)
      return Task.FromResult(new Unit().ToResult());
    return complete ? this.CompleteDeposit(guid.Value, record, evt) : this.UpdateDeposit(guid.Value, record);
  }

  private async Task<Result<Unit>> UpdateDeposit(Guid id, PaymentRecord record) =>
    await paymentService.UpdateById(id, record).Then(_ => new Unit(), Errors.MapNone);

  // A success event is credited exactly once. Redelivery of an already
  // credited deposit (the status flips to SUCCEEDED in the same transaction as
  // the wallet credit) is acknowledged without running the credit path again;
  // a concurrent duplicate that loses the unique-key race fails (retryable) and
  // is recognised as a replay on its next delivery.
  private async Task<Result<Unit>> CompleteDeposit(Guid id, PaymentRecord record, AirwallexEvent evt)
  {
    if (record.CapturedAmount <= 0)
    {
      logger.LogError(
        "Airwallex success event '{Name}' for payment '{PaymentId}' carries no captured amount; not crediting",
        evt.Name,
        id
      );
      return new Unit();
    }
    var existing = await paymentService.GetById(id);
    if (
      existing.IsSuccess()
      && existing.SuccessOrDefault() is { } p
      && string.Equals(p.Principal.Record.Status, "SUCCEEDED", StringComparison.OrdinalIgnoreCase)
    )
    {
      logger.LogInformation(
        "Airwallex success event '{Name}' for already-credited payment '{PaymentId}': acknowledged as replay",
        evt.Name,
        id
      );
      return new Unit();
    }
    return await paymentService.CompleteById(id, record).Then(_ => new Unit(), Errors.MapNone);
  }

  // At most this many open PayNow payouts are re-read when a payout event names no payout we can identify, and such a
  // broad re-check runs at most once per window (every status event of every payout would otherwise repeat it)
  private const int MaxOpenPayoutRechecks = 20;
  private static readonly TimeSpan BroadRecheckWindow = TimeSpan.FromSeconds(30);
  private static long lastBroadRecheckTicks;

  // tests only: forget that a broad re-check just ran
  public static void ResetBroadRecheckForTests() => Interlocked.Exchange(ref lastBroadRecheckTicks, 0);

  // payout.transfer.* is a POKE: the body decides at most WHICH payout to look at, never what happened. The withdrawal
  // is reconciled against the gateway (a GET of the transfer), and only that answer settles or fails it. If the body
  // names no payout of ours, every open (Processing) withdrawal is re-checked, bounded. The key layout is logged
  // (names only, no values) so the real shape of these events is learnt from production. Always acknowledged: the
  // periodic sweep is the safety net.
  private async Task<Result<Unit>> ProcessPayoutTransfer(AirwallexEvent evt, string? raw)
  {
    var shape = PayoutEventShape.Read(raw);
    var requestId = string.IsNullOrWhiteSpace(evt.Data?.Object?.RequestId) ? shape.RequestId : evt.Data!.Object.RequestId;
    // fixed route + key names only: this handler logs no id value (transfer, request, withdrawal). Scope: only a request id
    // that parses as a GUID is ever looked up, and the withdrawal repository logs that lookup like any withdrawal read
    // (a parsed GUID, never free text); the key names are the provider's, bounded in depth and length
    logger.LogInformation("Airwallex payout event '{Name}' routed to {Route}: keys [{Layout}]", evt.Name, WebhookRoute.PayoutTransfer, shape.Layout);

    // a PayNow booking refund ("ssp_"): a poke for that refund only (the payout is re-read from the gateway)
    if (payNowRefunds != null && Domain.PayNow.PayNowRefundService.RefundId(requestId) != null)
      return await payNowRefunds.OnPayoutEvent(requestId!);

    // a request id of ours is only a hint of WHICH withdrawal to look at: Poke is PayNow-only, so a missing, foreign
    // or non-PayNow (card refund) target falls back to the bounded open-payout recheck like a body naming nothing
    var fallback = true;
    if (AirwallexEventAdapter.ParseTransferRequestId(requestId).WithdrawalId is { } mine)
    {
      var r = await withdrawalService.Poke(mine);
      fallback = r.IsFailure() && r.FailureOrDefault() is NotAPayNowPayoutException;
      if (r.IsFailure() && !fallback && r.FailureOrDefault() is not InvalidWithdrawalOperationException)
        logger.LogWarning("Re-check of a payout after '{Name}' failed: {Error}", evt.Name, r.FailureOrDefault()?.GetType().Name);
    }

    var targets = new List<Guid>();
    if (fallback)
    {
      var now = DateTime.UtcNow.Ticks;
      var last = Interlocked.Read(ref lastBroadRecheckTicks);
      if (now - last < BroadRecheckWindow.Ticks || Interlocked.CompareExchange(ref lastBroadRecheckTicks, now, last) != last)
      {
        logger.LogInformation("Payout event '{Name}' names no payout of ours; a broad re-check ran moments ago, the sweep covers the rest", evt.Name);
        return new Unit();
      }
      var open = await withdrawalService.Search(new WithdrawalSearch { Status = WithdrawStatus.Processing, Limit = 50 });
      if (open.IsSuccess())
        targets.AddRange(
          open.SuccessOrDefault()!
            .Where(w => w.Record.Method == WithdrawalMethod.PayNow)
            .Take(MaxOpenPayoutRechecks)
            .Select(w => w.Id)
        );
      else
        logger.LogWarning("Could not list open payouts to re-check after '{Name}'; the sweep will", evt.Name);
    }

    foreach (var id in targets)
    {
      var r = await withdrawalService.Poke(id);
      if (r.IsFailure() && r.FailureOrDefault() is not InvalidWithdrawalOperationException)
        logger.LogWarning("Re-check of a payout after '{Name}' failed: {Error}", evt.Name, r.FailureOrDefault()?.GetType().Name);
    }
    return new Unit();
  }

  // Payouts: transfer.* events resolve a Withdrawal
  private async Task<Result<Unit>> ProcessTransfer(AirwallexEvent evt)
  {
    var (withdrawalId, transferId, attempt, outcome) = adapter.ProcessTransferEvent(evt);
    logger.LogInformation(
      "Airwallex transfer event '{Name}' for Withdrawal '{WithdrawalId}' (transfer '{TransferId}', attempt {Attempt}): {Outcome}",
      evt.Name,
      withdrawalId,
      transferId,
      attempt,
      outcome
    );

    // a transfer we did not mint (e.g. created by hand in the Airwallex
    // dashboard): acknowledge and ignore
    if (withdrawalId == null)
    {
      logger.LogWarning(
        "Ignoring Airwallex transfer event '{Name}' with foreign request id '{RequestId}' (transfer '{TransferId}')",
        evt.Name,
        evt.Data.Object.RequestId,
        transferId
      );
      return new Unit();
    }

    var result = await (
      outcome switch
      {
        TransferOutcome.Settled => withdrawalService
          .CompletePayout(withdrawalId.Value, transferId, attempt)
          .Then(_ => new Unit(), Errors.MapNone),
        TransferOutcome.Failed => withdrawalService
          .FailPayout(
            withdrawalId.Value,
            $"Airwallex transfer '{transferId}' ended as '{evt.Name}'",
            attempt
          )
          .Then(_ => new Unit(), Errors.MapNone),
        // NEW / PROCESSING / SENT etc: acknowledge, settlement decides later
        _ => Task.FromResult(new Unit().ToResult()),
      }
    );

    // stale events (superseded attempt, already-terminal withdrawal) must be
    // acknowledged with 2xx or the gateway redelivers them forever
    if (result.IsFailure() && result.FailureOrDefault() is StalePayoutEventException stale)
    {
      logger.LogWarning(
        "Ignoring stale Airwallex transfer event '{Name}' for Withdrawal '{WithdrawalId}': {Reason}",
        evt.Name,
        withdrawalId,
        stale.Message
      );
      return new Unit();
    }
    return result;
  }

  // Card refunds: refund.* events resolve a fragment of a card-refund
  // Withdrawal (settled fragments may complete the withdrawal; a failed
  // fragment parks it for a human)
  private async Task<Result<Unit>> ProcessRefund(AirwallexEvent evt)
  {
    var (withdrawalId, requestId, refundId, attempt, outcome, arn) = adapter.ProcessRefundEvent(
      evt
    );
    logger.LogInformation(
      "Airwallex refund event '{Name}' for Withdrawal '{WithdrawalId}' (refund '{RefundId}', request '{RequestId}', attempt {Attempt}): {Outcome}",
      evt.Name,
      withdrawalId,
      refundId,
      requestId,
      attempt,
      outcome
    );

    // a refund we did not mint (e.g. issued by hand on the Airwallex
    // dashboard): acknowledge and ignore
    if (withdrawalId == null)
    {
      logger.LogWarning(
        "Ignoring Airwallex refund event '{Name}' with foreign request id '{RequestId}' (refund '{RefundId}')",
        evt.Name,
        requestId,
        refundId
      );
      return new Unit();
    }

    var result = await (
      outcome switch
      {
        TransferOutcome.Settled => withdrawalService
          .SettleRefundFragment(withdrawalId.Value, requestId, refundId, attempt, arn)
          .Then(_ => new Unit(), Errors.MapNone),
        TransferOutcome.Failed => withdrawalService
          .FailRefundFragment(
            withdrawalId.Value,
            requestId,
            refundId,
            $"Airwallex refund '{refundId}' ended as '{evt.Name}'",
            attempt
          )
          .Then(_ => new Unit(), Errors.MapNone),
        // RECEIVED / ACCEPTED: record the progress for the admin page;
        // settlement decides later
        _ => RecordProgress(withdrawalId.Value, requestId, refundId, RefundEventStatus(evt), arn),
      }
    );

    if (result.IsFailure() && result.FailureOrDefault() is StalePayoutEventException stale)
    {
      logger.LogWarning(
        "Ignoring stale Airwallex refund event '{Name}' for Withdrawal '{WithdrawalId}': {Reason}",
        evt.Name,
        withdrawalId,
        stale.Message
      );
      return new Unit();
    }
    return result;
  }

  // Display-only bookkeeping for an in-flight refund event. A failure here is
  // logged and acknowledged, never surfaced: a non-2xx would make Airwallex
  // redeliver an event that moves no money, and the next reconcile records
  // the same progress anyway.
  private async Task<Result<Unit>> RecordProgress(
    Guid withdrawalId,
    string requestId,
    string refundId,
    string status,
    string? arn
  )
  {
    Result<Unit> recorded;
    try
    {
      recorded = await withdrawalService.RecordRefundProgress(requestId, refundId, status, arn);
    }
    catch (Exception e)
    {
      // some repository reads rethrow rather than return their failure
      recorded = e;
    }
    if (recorded.IsFailure())
      logger.LogWarning(
        recorded.FailureOrDefault(),
        "Could not record Airwallex refund progress '{Status}' for Withdrawal '{WithdrawalId}' (refund '{RefundId}'); acknowledging anyway",
        // the gateway's own text is never logged: only the fixed vocabulary word
        RefundProgress.Normalize(status),
        withdrawalId,
        refundId
      );
    return new Unit();
  }

  // the refund's new status as the event object carries it; falls back to
  // the event name's last segment ("refund.accepted" -> "ACCEPTED")
  private static string RefundEventStatus(AirwallexEvent evt)
  {
    var status = evt.Data.Object.Status;
    if (!string.IsNullOrWhiteSpace(status))
      return status.ToUpperInvariant();
    var dot = evt.Name.LastIndexOf('.');
    return (dot >= 0 ? evt.Name[(dot + 1)..] : evt.Name).ToUpperInvariant();
  }
}
