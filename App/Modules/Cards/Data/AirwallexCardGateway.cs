using App.Modules.Payments.Airwallex;
using CSharp_Result;
using Domain.Card;

namespace App.Modules.Cards.Data;

// ICardGateway over the Airwallex client. Every gateway failure becomes a
// CardOperationException(Unavailable): the caller never sees a raw HTTP error.
public class AirwallexCardGateway(AirWallexClient client) : ICardGateway
{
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

  public async Task<Result<string>> CreateClientSecret(string customerId)
  {
    var r = await client.GenerateCustomerClientSecret(customerId);
    return r.IsFailure() ? Down(r.FailureOrDefault()) : r.SuccessOrDefault()!.ClientSecret;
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
      CreatedAt = c.CreatedAtUtc,
      SetupRef = c.Metadata != null && c.Metadata.TryGetValue("setup_ref", out var sr) ? sr : null,
    };
}
