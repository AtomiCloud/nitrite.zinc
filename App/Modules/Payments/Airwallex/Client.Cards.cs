using System.Net.Http.Headers;
using App.Utility;
using CSharp_Result;

namespace App.Modules.Payments.Airwallex;

// A card-API call that did not succeed. Ambiguous = we cannot prove the gateway
// did nothing (timeout, transport fault, 5xx, 408, 429): callers must treat the
// object as possibly created / authorised / captured and reconcile, never as a
// clean decline. A non-ambiguous failure is a definitive 4xx rejection.
public class AirwallexCardApiException(
  string operation,
  int? status,
  string? code,
  string? gatewayMessage,
  bool ambiguous,
  Exception? inner = null
)
  : Exception(
    $"Airwallex {operation} failed ({(status?.ToString() ?? "transport error")}"
      + (code is null ? "" : $", {code}")
      + ")"
      + (gatewayMessage is null ? "" : $": {gatewayMessage}"),
    inner
  )
{
  public string Operation { get; } = operation;
  public int? Status { get; } = status;
  public string? Code { get; } = code;
  public string? GatewayMessage { get; } = gatewayMessage;
  public bool Ambiguous { get; } = ambiguous;
}

// Card-on-file calls (CARD-V1 section 2.3 / 2.5). Customers, consents and
// intent create/confirm/capture/cancel/get. Refunds reuse CreateRefund in
// Client.cs. Every failure comes back as a failed Result holding an
// AirwallexCardApiException, never a throw, so the buying flow can tell a
// definitive decline from an unknown outcome.
public partial class AirWallexClient
{
  private Task<Result<T>> CardCall<T>(
    string operation,
    HttpMethod method,
    string path,
    object? payload,
    CancellationToken ct,
    bool notFoundIsNull = false
  )
    where T : class
  {
    return authenticator
      .GetToken()
      .ThenAwait(async token =>
      {
        try
        {
          var request = new HttpRequestMessage
          {
            Method = method,
            RequestUri = new Uri(path, UriKind.Relative),
            Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) },
          };
          if (payload is not null)
            request.Content = JsonContent.Create(payload);
          using var response = await this.HttpClient.SendAsync(request, ct);
          var body = await response.Content.ReadAsStringAsync(ct);
          var status = (int)response.StatusCode;
          if (response.IsSuccessStatusCode)
            return body.ToObj<T>().ToResult();
          if (notFoundIsNull && status == 404)
            return (Result<T>)(T)null!;

          logger.LogError(
            "Airwallex {Operation} failed, Status: {Status}, Response: {Body}",
            operation,
            status,
            body
          );
          AirwallexErrorRes? error = null;
          try
          {
            error = body.ToObj<AirwallexErrorRes>();
          }
          catch (Exception)
          {
            // not the documented envelope: the status alone is still useful
          }
          var ambiguous = status >= 500 || status is 408 or 429;
          return (Result<T>)
            new AirwallexCardApiException(
              operation,
              status,
              error?.Code,
              error?.Message,
              ambiguous
            );
        }
        catch (Exception e)
        {
          // timeout / network fault / bad body: the gateway may have acted
          logger.LogError(e, "Airwallex {Operation} failed (transport error)", operation);
          return (Result<T>)
            new AirwallexCardApiException(operation, null, null, e.Message, true, e);
        }
      });
  }

  // ---- customers ----

  public Task<Result<AirwallexCustomerListRes>> ListCustomers(
    string merchantCustomerId,
    CancellationToken ct = default
  ) =>
    this.CardCall<AirwallexCustomerListRes>(
      "list customers",
      HttpMethod.Get,
      $"api/v1/pa/customers?merchant_customer_id={Uri.EscapeDataString(merchantCustomerId)}",
      null,
      ct
    );

  public Task<Result<AirwallexCustomerRes>> CreateCustomer(
    AirwallexCreateCustomerReq req,
    CancellationToken ct = default
  ) =>
    this.CardCall<AirwallexCustomerRes>(
      "create customer",
      HttpMethod.Post,
      "api/v1/pa/customers/create",
      req,
      ct
    );

  // the secret the browser card element uses to save a card for this customer
  public Task<Result<AirwallexClientSecretRes>> GenerateCustomerClientSecret(
    string customerId,
    CancellationToken ct = default
  ) =>
    this.CardCall<AirwallexClientSecretRes>(
      "generate client secret",
      HttpMethod.Get,
      $"api/v1/pa/customers/{Uri.EscapeDataString(customerId)}/generate_client_secret",
      null,
      ct
    );

  // ---- consents ----

  // null (not an error) when the gateway has no such consent
  public Task<Result<AirwallexPaymentConsentRes?>> GetPaymentConsent(
    string consentId,
    CancellationToken ct = default
  ) =>
    this.CardCall<AirwallexPaymentConsentRes>(
        "get payment consent",
        HttpMethod.Get,
        $"api/v1/pa/payment_consents/{Uri.EscapeDataString(consentId)}",
        null,
        ct,
        notFoundIsNull: true
      )
      .Then(r => (AirwallexPaymentConsentRes?)r, Errors.MapNone);

  public Task<Result<AirwallexPaymentConsentRes>> DisablePaymentConsent(
    string consentId,
    string requestId,
    CancellationToken ct = default
  ) =>
    this.CardCall<AirwallexPaymentConsentRes>(
      "disable payment consent",
      HttpMethod.Post,
      $"api/v1/pa/payment_consents/{Uri.EscapeDataString(consentId)}/disable",
      new { request_id = requestId },
      ct
    );

  // ---- intents ----

  public Task<Result<AirwallexCardIntentRes>> CreateCardIntent(
    AirwallexCreateCardIntentReq req,
    CancellationToken ct = default
  ) =>
    this.CardCall<AirwallexCardIntentRes>(
      "create card intent",
      HttpMethod.Post,
      "api/v1/pa/payment_intents/create",
      req,
      ct
    );

  // Confirm with a saved consent. Pass AutoCapture=false (the default) for the
  // authorise-now, capture-later flow. A decline arrives as a SUCCESSFUL
  // response whose Status is not REQUIRES_CAPTURE; only transport / 4xx / 5xx
  // faults are failed Results.
  public Task<Result<AirwallexCardIntentRes>> ConfirmCardIntent(
    string intentId,
    AirwallexConfirmCardIntentReq req,
    CancellationToken ct = default
  ) =>
    this.CardCall<AirwallexCardIntentRes>(
      "confirm card intent",
      HttpMethod.Post,
      $"api/v1/pa/payment_intents/{Uri.EscapeDataString(intentId)}/confirm",
      req,
      ct
    );

  public Task<Result<AirwallexCardIntentRes>> CaptureCardIntent(
    string intentId,
    AirwallexCaptureCardIntentReq req,
    CancellationToken ct = default
  ) =>
    this.CardCall<AirwallexCardIntentRes>(
      "capture card intent",
      HttpMethod.Post,
      $"api/v1/pa/payment_intents/{Uri.EscapeDataString(intentId)}/capture",
      req,
      ct
    );

  public Task<Result<AirwallexCardIntentRes>> CancelCardIntent(
    string intentId,
    AirwallexCancelCardIntentReq req,
    CancellationToken ct = default
  ) =>
    this.CardCall<AirwallexCardIntentRes>(
      "cancel card intent",
      HttpMethod.Post,
      $"api/v1/pa/payment_intents/{Uri.EscapeDataString(intentId)}/cancel",
      req,
      ct
    );

  // null (not an error) when the gateway has no such intent
  public Task<Result<AirwallexCardIntentRes?>> GetCardIntent(
    string intentId,
    CancellationToken ct = default
  ) =>
    this.CardCall<AirwallexCardIntentRes>(
        "get card intent",
        HttpMethod.Get,
        $"api/v1/pa/payment_intents/{Uri.EscapeDataString(intentId)}",
        null,
        ct,
        notFoundIsNull: true
      )
      .Then(r => (AirwallexCardIntentRes?)r, Errors.MapNone);

  // for an Unknown charge whose intent id was never saved (CARD-V1 section 2.8)
  public Task<Result<AirwallexCardIntentListRes>> ListCardIntentsByMerchantOrderId(
    string merchantOrderId,
    CancellationToken ct = default
  ) =>
    this.CardCall<AirwallexCardIntentListRes>(
      "list card intents",
      HttpMethod.Get,
      $"api/v1/pa/payment_intents?merchant_order_id={Uri.EscapeDataString(merchantOrderId)}",
      null,
      ct
    );
}
