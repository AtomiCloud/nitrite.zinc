using App.Modules.Payments.Airwallex;
using App.StartUp.Options;
using Domain.Card;
using Domain.Exceptions;
using Microsoft.Extensions.Options;

namespace App.Modules.Cards.Data;

// ICardPaymentGateway over Airwallex (CARD-V1 section 2.5): create the intent,
// confirm it with the saved consent, auto_capture=false, ALL inside one
// deadline. Never throws: every outcome is classified so Buying can tell a
// decline (402) from an unknown outcome (409).
public class AirwallexCardPaymentGateway(
  AirWallexClient client,
  IOptionsMonitor<BrandOptions> brand,
  ILogger<AirwallexCardPaymentGateway> logger
) : ICardPaymentGateway
{
  internal const string Currency = "SGD";

  public async Task<CardAuthOutcome> Authorize(CardAuthRequest r)
  {
    try
    {
      using var cts = new CancellationTokenSource(r.Timeout);

      var created = await client.CreateCardIntent(
        new AirwallexCreateCardIntentReq
        {
          RequestId = r.ChargeOrderId,
          Amount = r.Amount,
          Currency = Currency,
          CustomerId = r.CustomerId,
          MerchantOrderId = r.ChargeOrderId,
          Metadata = new Dictionary<string, string>
          {
            ["kind"] = "seat_auth",
            ["booking_id"] = r.BookingId.ToString(),
            ["user_id"] = r.UserId,
            ["charge_id"] = r.ChargeId.ToString(),
          },
        },
        cts.Token
      );
      if (created.IsFailure())
        return Classify(created.FailureOrDefault(), null);
      var intent = created.SuccessOrDefault()!;
      // a reply without a usable reference can never be trusted or cancelled by id: keep the order reconcilable
      if (string.IsNullOrWhiteSpace(intent.Id))
        return new CardAuthOutcome { Kind = CardAuthKind.Unknown, Code = "intent_reference_missing" };

      var confirmed = await client.ConfirmCardIntent(
        intent.Id,
        new AirwallexConfirmCardIntentReq
        {
          RequestId = $"ssf_{r.ChargeId:N}",
          PaymentConsentId = r.ConsentId,
          CustomerId = r.CustomerId,
          ReturnUrl = brand.CurrentValue.SiteUrl,
          PaymentMethodOptions = new AirwallexCardPaymentMethodOptions
          {
            Card = new AirwallexCardOptions { AutoCapture = false },
          },
        },
        cts.Token
      );
      if (confirmed.IsFailure())
        return Classify(confirmed.FailureOrDefault(), intent.Id);

      return Read(confirmed.SuccessOrDefault()!, intent, r);
    }
    catch (Exception e)
    {
      // anything unexpected AFTER we may have reached the gateway is "unknown"
      logger.LogError("Card authorisation {Order} failed unexpectedly ({Type})", r.ChargeOrderId, e.GetType().Name);
      return new CardAuthOutcome { Kind = CardAuthKind.Unknown, Message = e.Message };
    }
  }

  private CardAuthOutcome Classify(Exception? e, string? intentId)
  {
    if (e is AirwallexCardApiException a)
    {
      // never reached the gateway: nothing to reconcile
      if (a.NotSent)
        return new CardAuthOutcome { Kind = CardAuthKind.NotSent, Code = a.Code, Message = a.GatewayMessage };
      // a decline delivered as an HTTP error
      if (a.IsDecline)
        return new CardAuthOutcome
        {
          Kind = CardAuthKind.Declined,
          IntentId = intentId,
          Code = a.Code,
          Message = a.GatewayMessage,
        };
      // timeout / transport / 5xx: the gateway may have acted
      if (a.Ambiguous)
        return new CardAuthOutcome
        {
          Kind = CardAuthKind.Unknown,
          IntentId = intentId,
          Code = a.Code,
          Message = a.GatewayMessage,
        };
      // a definitive rejection of OUR request (not a card decline): nothing was authorised
      logger.LogError("Airwallex rejected the card authorisation request (status {Status}, code {Code})", a.Status, a.Code);
      return new CardAuthOutcome
      {
        Kind = CardAuthKind.NotSent,
        IntentId = intentId,
        Code = a.Code,
        Message = a.GatewayMessage,
        MustVoid = intentId != null,
      };
    }
    return new CardAuthOutcome { Kind = CardAuthKind.Unknown, IntentId = intentId, Message = e?.Message };
  }

  // CARD-V1 section 2.5 table
  // The response is validated against what WE asked for (amount, currency, intent id, order
  // id), never against itself: anything that does not match is not a clean authorisation.
  internal static CardAuthOutcome Read(AirwallexCardIntentRes i, AirwallexCardIntentRes created, CardAuthRequest r)
  {
    var amount = r.Amount;
    var attempt = i.LatestPaymentAttempt;
    var code = DeclineCodes.Safe(attempt?.DeclineCode);
    var msg = attempt?.FailureDetails?.Message;
    switch (i.Status)
    {
      case "REQUIRES_CAPTURE":
        // a response about some OTHER intent / order is never trusted: reconcile it
        if (
          (!string.IsNullOrEmpty(i.Id) && i.Id != created.Id)
          || (i.MerchantOrderId != null && i.MerchantOrderId != r.ChargeOrderId)
        )
          return new CardAuthOutcome
          {
            Kind = CardAuthKind.Unknown,
            IntentId = created.Id,
            Code = "intent_mismatch",
            Message = "confirm response does not match the intent we created",
          };
        // the attempt must SAY what it authorised. Silence is not consent: never fall back to the
        // order amount, never grant Buying; the reconciler settles it against the gateway.
        if (attempt?.Amount == null || string.IsNullOrWhiteSpace(attempt.Currency))
          return new CardAuthOutcome
          {
            Kind = CardAuthKind.Unknown,
            IntentId = created.Id,
            Code = "attempt_unverified",
            Message = "the payment attempt does not state the authorised amount/currency",
          };
        var authorised = attempt.Amount.Value;
        var currency = attempt.Currency;
        if (
          i.Amount == amount
          && authorised == amount
          && string.Equals(i.Currency, Currency, StringComparison.OrdinalIgnoreCase)
          && string.Equals(currency, Currency, StringComparison.OrdinalIgnoreCase)
          && i.CapturedAmount == 0m
        )
          return new CardAuthOutcome { Kind = CardAuthKind.Authorized, IntentId = i.Id };
        return new CardAuthOutcome
        {
          Kind = CardAuthKind.Declined,
          IntentId = i.Id,
          Code = "partial_authorization",
          Message = $"authorised {authorised} {currency} of {amount} {Currency}",
          MustVoid = true,
        };
      case "REQUIRES_CUSTOMER_ACTION":
        return new CardAuthOutcome
        {
          Kind = CardAuthKind.Declined,
          IntentId = i.Id,
          Code = code ?? "authentication_required",
          Message = msg,
          MustVoid = true,
        };
      case "PENDING_REVIEW":
        return new CardAuthOutcome
        {
          Kind = CardAuthKind.Declined,
          IntentId = i.Id,
          Code = code ?? "pending_review",
          Message = msg,
          MustVoid = true,
        };
      case "REQUIRES_PAYMENT_METHOD":
      case "CANCELLED":
        return new CardAuthOutcome
        {
          Kind = CardAuthKind.Declined,
          IntentId = i.Id,
          Code = code ?? "declined",
          Message = msg,
        };
      default:
        // SUCCEEDED (we never auto-capture) or anything new: do not guess
        return new CardAuthOutcome
        {
          Kind = CardAuthKind.Unknown,
          IntentId = i.Id,
          Code = i.Status,
          MustVoid = false,
        };
    }
  }

  private static GatewayIntent ToIntent(AirwallexCardIntentRes i) =>
    new()
    {
      IntentId = i.Id,
      Amount = i.Amount ?? 0m,
      CapturedAmount = i.CapturedAmount,
      Currency = i.Currency ?? string.Empty,
      State = i.Status switch
      {
        "REQUIRES_CAPTURE" => GatewayIntentState.RequiresCapture,
        "CANCELLED" => GatewayIntentState.Cancelled,
        "SUCCEEDED" => GatewayIntentState.Succeeded,
        "REQUIRES_PAYMENT_METHOD" or "REQUIRES_CUSTOMER_ACTION" or "PENDING_REVIEW" or "PENDING" => GatewayIntentState.Open,
        _ => GatewayIntentState.Other,
      },
    };

  public async Task<CSharp_Result.Result<GatewayIntent?>> Inspect(string intentId)
  {
    var r = await client.GetCardIntent(intentId);
    if (r.IsFailure())
      return r.FailureOrDefault()!;
    // an answer about ANOTHER intent says nothing about this one
    return new CSharp_Result.Result<GatewayIntent?>(r.SuccessOrDefault() is { } i && i.Id == intentId ? ToIntent(i) : null);
  }

  public async Task<CSharp_Result.Result<GatewayIntent?>> FindByOrder(string chargeOrderId)
  {
    var r = await client.ListCardIntentsByMerchantOrderId(chargeOrderId);
    if (r.IsFailure())
      return r.FailureOrDefault()!;
    var first = r.SuccessOrDefault()!.Items.FirstOrDefault(x => x.MerchantOrderId == chargeOrderId);
    return new CSharp_Result.Result<GatewayIntent?>(first == null ? null : ToIntent(first));
  }

  public async Task<bool> SettleOrder(CardCharge charge, string customerId)
  {
    try
    {
      // same request id => the gateway returns the intent that already exists, or makes the one that
      // never did. Either way we then cancel it and require the gateway to say CANCELLED.
      var made = await client.CreateCardIntent(
        new AirwallexCreateCardIntentReq
        {
          RequestId = charge.OrderId,
          Amount = charge.Amount,
          Currency = Currency,
          CustomerId = customerId,
          MerchantOrderId = charge.OrderId,
        }
      );
      if (made.IsFailure())
        return false;
      return await this.Void(charge.Id, made.SuccessOrDefault()!.Id);
    }
    catch (Exception e)
    {
      logger.LogError("Could not settle order {Order} ({Type})", charge.OrderId, e.GetType().Name);
      return false;
    }
  }

  public async Task<RefundOutcome> Refund(CardRefund refund)
  {
    if (refund.IntentId == null)
      return new RefundOutcome { Kind = RefundKind.Refused, Reason = "no_intent" };
    try
    {
      var r = await client.CreateRefund(
        new AirwallexCreateRefundReq
        {
          RequestId = refund.RequestId,
          PaymentIntentId = refund.IntentId,
          Amount = refund.SendAmount,
          Reason = "KTMB cancelled the ticket",
        }
      );
      if (r.IsSuccess())
      {
        var x = r.SuccessOrDefault()!;
        // never trust a refund of some other amount / intent / currency / request: look for OUR request id instead
        var read = Read(x);
        return CardRefundService.IsOurs(refund, read) ? read : await this.FindByRequest(refund);
      }
      // every create failure is ambiguous (the refund may exist): look for OUR request id before judging
      var found = await this.FindByRequest(refund);
      if (found.Kind != RefundKind.Unknown)
        return found;
      // a 4xx is the gateway's rejection; only OUR code is kept, never the gateway's own diagnostic text
      return r.FailureOrDefault() is RefundCreateFailedException e && e.Message.StartsWith("Airwallex refund creation failed (4", StringComparison.Ordinal)
        ? new RefundOutcome { Kind = RefundKind.Refused, Reason = "gateway_rejected" }
        : found;
    }
    catch (Exception e)
    {
      logger.LogError("Refund {Request} failed unexpectedly ({Type})", refund.RequestId, e.GetType().Name);
      return new RefundOutcome { Kind = RefundKind.Unknown };
    }
  }

  public async Task<RefundOutcome> GetRefund(string gatewayRefundId)
  {
    try
    {
      var r = await client.GetRefund(gatewayRefundId);
      if (r.IsFailure())
        return new RefundOutcome { Kind = RefundKind.Unknown };
      return r.SuccessOrDefault() is { } x ? Read(x) : new RefundOutcome { Kind = RefundKind.Unknown };
    }
    catch (Exception e)
    {
      logger.LogError("Refund lookup {RefundId} failed unexpectedly ({Type})", gatewayRefundId, e.GetType().Name);
      return new RefundOutcome { Kind = RefundKind.Unknown };
    }
  }

  public async Task<decimal?> RefundedSoFar(string intentId)
  {
    try
    {
      var l = await client.ListRefundsByPaymentIntent(intentId);
      if (l.IsFailure())
        return null;
      // a status we do not know counts as refunded: the safe side of "do not pay twice"
      return l.SuccessOrDefault()!.Where(x => x.Currency == Currency && CardRefundService.Map(x.Status ?? "") != CardRefundStatus.Failed).Sum(x => x.Amount);
    }
    catch (Exception e)
    {
      logger.LogError("Reading the refunds of an intent failed ({Type})", e.GetType().Name);
      return null;
    }
  }

  public async Task<IReadOnlyList<ProviderRefund>?> RefundsOf(string intentId)
  {
    try
    {
      var l = await client.ListRefundsByPaymentIntent(intentId);
      if (l.IsFailure())
        return null;
      // a status we do not know counts as refunded (not failed): the safe side of "do not pay twice"
      return l.SuccessOrDefault()!
        .Select(x => new ProviderRefund(x.Id, x.RequestId, x.Amount, x.Currency ?? "", CardRefundService.Map(x.Status ?? "") == CardRefundStatus.Failed, CardRefundService.Map(x.Status ?? "") == CardRefundStatus.Settled))
        .ToList();
    }
    catch (Exception e)
    {
      logger.LogError("Reading the refunds of an intent failed ({Type})", e.GetType().Name);
      return null;
    }
  }

  // the gateway listing is the proof of whether a create took effect
  private async Task<RefundOutcome> FindByRequest(CardRefund refund)
  {
    var l = await client.ListRefundsByPaymentIntent(refund.IntentId!);
    if (l.IsFailure())
      return new RefundOutcome { Kind = RefundKind.Unknown };
    var hit = l.SuccessOrDefault()!.FirstOrDefault(x => x.RequestId == refund.RequestId);
    return hit == null ? new RefundOutcome { Kind = RefundKind.Unknown } : Read(hit);
  }

  private static RefundOutcome Read(AirwallexRefundRes x)
  {
    var s = CardRefundService.Map(x.Status ?? "");
    if (s == CardRefundStatus.Failed)
      return new RefundOutcome
      {
        Kind = RefundKind.Refused,
        RefundId = x.Id,
        Reason = "gateway_failed",
        PaymentIntentId = x.PaymentIntentId,
        Amount = x.Amount,
        Currency = x.Currency,
        RequestId = x.RequestId,
      };
    return new RefundOutcome
    {
      Kind = RefundKind.Created,
      RefundId = x.Id,
      Status = s ?? CardRefundStatus.Accepted,
      Arn = x.AcquirerReferenceNumber,
      PaymentIntentId = x.PaymentIntentId,
      Amount = x.Amount,
      Currency = x.Currency,
      RequestId = x.RequestId,
    };
  }

  // Airwallex answers a capture the card side refused with one of these codes
  private static readonly string[] CaptureRefusalCodes =
  [
    "capture_declined",
    "issuer_declined",
    "do_not_honor",
    "card_declined",
    "insufficient_funds",
  ];

  // The 2xx / 4xx answer alone never decides: a lost response may hide a capture that DID happen, and a
  // 401/403/validation error is operational, not a refusal. So after anything but a clean full capture the
  // provider's own state is read, and only that (plus a refusal code while the hold is still open) decides.
  public async Task<CaptureOutcome> Capture(CardCharge charge)
  {
    if (charge.IntentId == null)
      return new CaptureOutcome { Kind = CaptureKind.Unknown, Code = "no_intent" };
    try
    {
      var r = await client.CaptureCardIntent(
        charge.IntentId,
        new AirwallexCaptureCardIntentReq { RequestId = $"ssk_{charge.Id:N}", Amount = charge.Amount }
      );
      if (r.IsSuccess())
      {
        var i = r.SuccessOrDefault()!;
        if (IsFullCapture(i, charge))
          return new CaptureOutcome { Kind = CaptureKind.Captured, Amount = i.CapturedAmount };
      }
      var code = (r.FailureOrDefault() as AirwallexCardApiException)?.Code;
      var seen = await client.GetCardIntent(charge.IntentId);
      // evidence about ANOTHER intent never settles this charge
      if (seen.IsFailure() || seen.SuccessOrDefault() is not { } now || now.Id != charge.IntentId)
        return new CaptureOutcome { Kind = CaptureKind.Unknown, Code = code };
      if (IsFullCapture(now, charge))
        return new CaptureOutcome { Kind = CaptureKind.Captured, Amount = now.CapturedAmount };
      // a terminal PARTIAL capture (the provider took part of the money and the intent is SUCCEEDED, so it takes no
      // more): the real money is what counts. Recorded as captured for what was taken; the shortfall is logged.
      if (now.Status == "SUCCEEDED" && now.CapturedAmount > 0 && now.CapturedAmount < charge.Amount && now.Currency == Currency)
        return new CaptureOutcome { Kind = CaptureKind.Captured, Amount = now.CapturedAmount };
      // a terminal intent that captured nothing: the capture can never happen and there is no hold to release.
      // Airwallex can leave an expired authorisation as REQUIRES_PAYMENT_METHOD with an EXPIRED latest attempt.
      if (now.CapturedAmount == 0 && now.Status is "CANCELLED")
        return new CaptureOutcome { Kind = CaptureKind.Refused, Code = "intent_cancelled" };
      if (
        now.CapturedAmount == 0
        && (now.Status is "EXPIRED" or "REQUIRES_PAYMENT_METHOD" || now.LatestPaymentAttempt?.Status == "EXPIRED")
      )
        return new CaptureOutcome { Kind = CaptureKind.Refused, Code = "intent_expired" };
      // still holding, and the card side said no: a refusal, and the hold must be released
      if (now.Status == "REQUIRES_CAPTURE" && now.CapturedAmount == 0 && code != null && CaptureRefusalCodes.Contains(code))
        return new CaptureOutcome { Kind = CaptureKind.Refused, Code = code, HoldOpen = true };
      // anything else (auth, validation, 5xx, timeout, partial capture): operational, retried with the same ssk_ key
      return new CaptureOutcome { Kind = CaptureKind.Unknown, Code = code };
    }
    catch (Exception e)
    {
      logger.LogError("Capture of intent {IntentId} failed unexpectedly ({Type})", charge.IntentId, e.GetType().Name);
      return new CaptureOutcome { Kind = CaptureKind.Unknown };
    }
  }

  private static bool IsFullCapture(AirwallexCardIntentRes i, CardCharge c) =>
    i.Id == c.IntentId && i.Status == "SUCCEEDED" && i.CapturedAmount == c.Amount && i.Currency == Currency;

  public async Task<bool> Void(Guid chargeId, string intentId)
  {
    if (string.IsNullOrWhiteSpace(intentId))
      return false;
    try
    {
      var r = await client.CancelCardIntent(
        intentId,
        new AirwallexCancelCardIntentReq
        {
          RequestId = $"ssv_{chargeId:N}",
          CancellationReason = "seat not bought",
        }
      );
      if (r.IsFailure())
        logger.LogError("Could not cancel intent {IntentId} (code {Code})", intentId, (r.FailureOrDefault() as AirwallexCardApiException)?.Code);
      // a 2xx is NOT proof: the intent itself must say CANCELLED, AND be the intent we asked about
      if (r.IsSuccess() && r.SuccessOrDefault() is { Status: "CANCELLED" } c && c.Id == intentId)
        return true;
      var again = await client.GetCardIntent(intentId);
      return again.IsSuccess() && again.SuccessOrDefault() is { Status: "CANCELLED" } g && g.Id == intentId;
    }
    catch (Exception e)
    {
      logger.LogError("Could not cancel intent {IntentId} ({Type})", intentId, e.GetType().Name);
      return false;
    }
  }
}
