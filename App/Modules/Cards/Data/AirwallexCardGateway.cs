using App.Modules.Payments.Airwallex;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Card;
using Microsoft.Extensions.Options;

namespace App.Modules.Cards.Data;

// ICardGateway over the Airwallex client. Every gateway failure becomes a
// CardOperationException(Unavailable): the caller never sees a raw HTTP error.
public class AirwallexCardGateway(AirWallexClient client, IOptionsMonitor<BrandOptions>? brand = null) : ICardGateway
{
  private static string? Text(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

  private static CardOperationException Down(Exception? e) =>
    new(
      CardFailureKind.Unavailable,
      CardCodes.GatewayUnavailable,
      "The card service is unavailable: try again shortly",
      e
    );

  public async Task<Result<string>> EnsureCustomer(string userId)
  {
    var r = await client.CreateCustomer(
      new AirwallexCreateCustomerReq
      {
        RequestId = $"sscu_{userId}",
        MerchantCustomerId = userId,
      }
    );
    return r.IsFailure() ? Down(r.FailureOrDefault()) : r.SuccessOrDefault()!.Id;
  }

  // The amount-0 intent the hosted page confirms. It carries setup_ref (which the consent inherits) and FORCE_3DS (the
  // hosted page then runs 3DS when the card is saved; without it the issuer may skip 3DS). Same request id = same intent.
  public async Task<Result<SetupIntent>> CreateSetupIntent(string customerId, string setupRef, string currency)
  {
    var r = await client.CreateCardIntent(
      new AirwallexCreateCardIntentReq
      {
        RequestId = $"ssi_{setupRef}",
        Amount = 0m,
        Currency = currency,
        CustomerId = customerId,
        MerchantOrderId = $"ssetup_{setupRef}",
        Metadata = new Dictionary<string, string> { ["setup_ref"] = setupRef, ["kind"] = "card_setup" },
        ReturnUrl = Text(brand?.CurrentValue.SiteUrl),
        Descriptor = Text(brand?.CurrentValue.Name),
        // no auto_capture: an amount-0 intent has nothing to capture and must end SUCCEEDED, not wait in REQUIRES_CAPTURE
        PaymentMethodOptions = new AirwallexCardPaymentMethodOptions { Card = new AirwallexCardOptions { AutoCapture = null, ThreeDsAction = "FORCE_3DS" } },
      }
    );
    if (r.IsFailure())
      return Down(r.FailureOrDefault());
    var i = r.SuccessOrDefault()!;
    return string.IsNullOrWhiteSpace(i.Id) || string.IsNullOrWhiteSpace(i.ClientSecret)
      ? Down(null)
      : new SetupIntent { Id = i.Id, ClientSecret = i.ClientSecret };
  }

  public async Task<Result<SetupIntentView?>> GetSetupIntent(string intentId, string customerId)
  {
    var r = await client.GetCardIntent(intentId);
    if (r.IsFailure())
      return Down(r.FailureOrDefault());
    if (r.SuccessOrDefault() is not { } i)
      return (SetupIntentView?)null;
    var consent = i.PaymentConsentId ?? i.LatestPaymentAttempt?.PaymentConsentId;
    // the intent does not name its consent: it is the customer's consent whose initial intent is this one
    if (string.IsNullOrWhiteSpace(consent) && i.Status.Equals("SUCCEEDED", StringComparison.OrdinalIgnoreCase))
    {
      // page through the customer's consents (bounded): the match may not be on the first page
      for (var page = 0; page < 10 && string.IsNullOrWhiteSpace(consent); page++)
      {
        var list = await client.ListPaymentConsents(customerId, page);
        if (list.IsFailure())
          return Down(list.FailureOrDefault());
        var items = list.SuccessOrDefault()!;
        consent = items.Items.FirstOrDefault(c => string.Equals(c.InitialPaymentIntentId, intentId, StringComparison.Ordinal))?.Id;
        if (!items.HasMore)
          break;
      }
    }
    return new SetupIntentView
    {
      Id = i.Id,
      Status = i.Status,
      Amount = i.Amount,
      CustomerId = i.CustomerId,
      SetupRef = i.Metadata != null && i.Metadata.TryGetValue("setup_ref", out var sr) ? sr : null,
      ConsentId = string.IsNullOrWhiteSpace(consent) ? null : consent,
      // a payment attempt on the intent, or an intent that moved past "waiting for a card", means a card was tried.
      // CANCELLED with no attempt is the one terminal state reachable without trying a card
      HasAttempt =
        i.LatestPaymentAttempt is not null
        || !(
          i.Status.Equals("REQUIRES_PAYMENT_METHOD", StringComparison.OrdinalIgnoreCase)
          || i.Status.Equals("CANCELLED", StringComparison.OrdinalIgnoreCase)
        ),
    };
  }

  public async Task<Result<ConsentView?>> GetConsent(string consentId, bool read3ds = true)
  {
    var r = await client.GetPaymentConsent(consentId);
    if (r.IsFailure())
      return Down(r.FailureOrDefault());
    var consent = r.SuccessOrDefault();
    var view = consent?.ToView();
    if (consent == null || view == null)
      return view;
    // the consent itself carries no 3DS outcome: it is on the initial payment attempt (only needed once VERIFIED)
    if (!read3ds || !view.IsVerified || string.IsNullOrWhiteSpace(consent.InitialPaymentIntentId))
      return view;
    var intent = await client.GetCardIntent(consent.InitialPaymentIntentId);
    if (intent.IsFailure())
      return Down(intent.FailureOrDefault());
    var outcome = intent.SuccessOrDefault()?.LatestPaymentAttempt?.AuthenticationData?.DsData?.Outcome();
    return view with { ThreeDsResult = outcome };
  }

  public async Task<Result<Unit>> CancelSetupIntent(string intentId)
  {
    var r = await client.CancelCardIntent(
      intentId,
      new AirwallexCancelCardIntentReq { RequestId = $"ssx_{intentId}", CancellationReason = "card setup replaced" }
    );
    if (r.IsFailure())
      return Down(r.FailureOrDefault());
    // a 2xx is not proof: the intent itself must say CANCELLED, and be the intent we asked about
    return r.SuccessOrDefault() is { Status: "CANCELLED" } c && c.Id == intentId ? new Unit() : Down(null);
  }

  public async Task<Result<Unit>> DisableConsent(string consentId, string requestId)
  {
    var r = await client.DisablePaymentConsent(consentId, requestId);
    return r.IsFailure() ? Down(r.FailureOrDefault()) : new Unit();
  }
}

public static class ConsentMapper
{
  private static int? Int(string? s) => int.TryParse(s, out var n) ? n : null;

  public static ConsentView ToView(this AirwallexPaymentConsentRes c) =>
    new()
    {
      ConsentId = c.Id,
      CustomerId = c.CustomerId,
      Status = c.Status,
      PaymentMethodId = c.PaymentMethod?.Id,
      Brand = c.PaymentMethod?.Card?.Brand,
      Last4 = c.PaymentMethod?.Card?.Last4,
      ExpMonth = Int(c.PaymentMethod?.Card?.ExpiryMonth),
      ExpYear = Int(c.PaymentMethod?.Card?.ExpiryYear),
      NextTriggeredBy = c.NextTriggeredBy,
      MerchantTriggerReason = c.MerchantTriggerReason,
      InitialPaymentIntentId = string.IsNullOrWhiteSpace(c.InitialPaymentIntentId) ? null : c.InitialPaymentIntentId,
      CreatedAt = c.CreatedAtUtc,
      SetupRef = c.Metadata != null && c.Metadata.TryGetValue("setup_ref", out var sr) ? sr : null,
    };
}
