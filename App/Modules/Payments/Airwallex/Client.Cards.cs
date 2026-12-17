using System.Net.Http.Headers;
using App.Utility;
using CSharp_Result;

namespace App.Modules.Payments.Airwallex;

// A card-API call that did not succeed. Read it like this:
//  - NotSent: we never reached the gateway (token acquisition failed or the
//    deadline passed first). Nothing happened; retry later. NOT a decline.
//  - Ambiguous: the gateway may have acted (timeout, transport fault, 5xx, 408,
//    429, duplicate_request, invalid-status). Reconcile with a GET; never treat
//    it as a clean decline. (The client already reconciles duplicate_request /
//    invalid-status for create/confirm/capture/cancel; what surfaces here is
//    what a GET could not settle.)
//  - neither: a definitive 4xx rejection. IsDecline is true when the code is a
//    card decline (e.g. HTTP 400 issuer_declined).
public class AirwallexCardApiException(
  string operation,
  int? status,
  string? code,
  string? gatewayMessage,
  bool ambiguous,
  Exception? inner = null,
  bool notSent = false
)
  : Exception(
    $"Airwallex {operation} failed ({(status?.ToString() ?? (notSent ? "not sent" : "transport error"))}"
      + (code is null ? "" : $", {code}")
      + ")",
    inner
  )
{
  // 400s that mean "an earlier request with this id/state already took effect"
  public static readonly string[] ReplayCodes =
  [
    "duplicate_request",
    "duplicate_request_id",
    "invalid_status_for_operation",
  ];

  // card declines delivered as an HTTP error rather than a failed attempt
  public static readonly string[] DeclineCodes =
  [
    "issuer_declined",
    "do_not_honor",
    "insufficient_funds",
    "card_declined",
  ];

  public string Operation { get; } = operation;
  public int? Status { get; } = status;
  public string? Code { get; } = code;
  public string? GatewayMessage { get; } = gatewayMessage;
  public bool Ambiguous { get; } = ambiguous;
  public bool NotSent { get; } = notSent;
  public bool IsReplay => this.Code is not null && ReplayCodes.Contains(this.Code);
  public bool IsDecline => this.Code is not null && DeclineCodes.Contains(this.Code);
}

// Card-on-file calls (CARD-V1 section 2.3 / 2.5). Customers, consents and
// intent create/confirm/capture/cancel/get. Refunds reuse CreateRefund in
// Client.cs. Every failure comes back as a failed Result holding an
// AirwallexCardApiException, never a throw, so the buying flow can tell a
// definitive decline from an unknown outcome.
public partial class AirWallexClient
{
  // only codes WE know are logged / kept; anything else becomes "other" (never provider free text)
  private static readonly HashSet<string> KnownCodes =
  [
    "duplicate_request", "duplicate_request_id", "balance_insufficient", "amount_above_transfer_method_limit", "payment_method_not_allowed", "validation_failed",
    "invalid_status_for_operation", "capture_declined", "issuer_declined", "do_not_honor",
    "card_declined", "insufficient_funds", "resource_not_found", "amount_above_limit", "validation_error",
    "unauthorized", "forbidden", "too_many_requests", "internal_error", "auth_failed", "resource_already_exists",
  ];

  // only network / timeout causes travel with the exception: a parse error carries the provider's own values
  private static Exception? SafeInner(Exception? e) =>
    e is HttpRequestException or OperationCanceledException or TimeoutException ? e : null;

  private static string? SafeCode(string? code) => code == null ? null : KnownCodes.Contains(code) ? code : "other";

  private async Task<Result<T>> CardCall<T>(
    string operation,
    HttpMethod method,
    string path,
    object? payload,
    CancellationToken ct,
    bool notFoundIsNull = false
  )
    where T : class
  {
    // the token lookup shares the caller's deadline and its failures are
    // normalised: a cold-cache login that hangs or fails must not escape as a
    // raw exception, and it must not look like a card decline either
    string token;
    try
    {
      var t = await authenticator.GetToken().WaitAsync(ct);
      if (t.IsFailure())
      {
        logger.LogError("Airwallex {Operation}: authentication failed ({Type})", operation, t.FailureOrDefault()?.GetType().Name);
        return (Result<T>)
          new AirwallexCardApiException(
            operation,
            null,
            "auth_failed",
            null,
            false,
            SafeInner(t.FailureOrDefault()),
            notSent: true
          );
      }
      token = t.SuccessOrDefault()!;
    }
    catch (Exception e)
    {
      logger.LogError("Airwallex {Operation}: authentication failed or timed out ({Type})", operation, e.GetType().Name);
      return (Result<T>)
        new AirwallexCardApiException(
          operation,
          null,
          "auth_failed",
          null,
          false,
          SafeInner(e),
          notSent: true
        );
    }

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

      AirwallexErrorRes? error = null;
      try
      {
        error = body.ToObj<AirwallexErrorRes>();
      }
      catch (Exception)
      {
        // not the documented envelope: the status alone is still useful
      }
      // the provider body and message are never logged (they can carry card or personal data):
      // only the status and a code that looks like a code
      logger.LogError("Airwallex {Operation} failed, Status: {Status}, Code: {Code}", operation, status, SafeCode(error?.Code));
      // duplicate_request / invalid status: an earlier call with this id or in
      // this state may already have taken effect, so the outcome is unknown
      var replay =
        error?.Code is not null && AirwallexCardApiException.ReplayCodes.Contains(error.Code);
      var ambiguous = status >= 500 || status is 408 or 429 || replay;
      return (Result<T>)
        new AirwallexCardApiException(operation, status, SafeCode(error?.Code), error?.Message, ambiguous);
    }
    catch (Exception e)
    {
      // timeout / network fault / bad body: the gateway may have acted
      logger.LogError("Airwallex {Operation} failed (transport error: {Type})", operation, e.GetType().Name);
      return (Result<T>)new AirwallexCardApiException(operation, null, null, null, true, SafeInner(e));
    }
  }

  // After a replay-type rejection, ask the gateway what actually happened and
  // return that as the result when it settles the question; otherwise keep the
  // original (ambiguous) failure. The request id is never regenerated.
  private async Task<Result<AirwallexCardIntentRes>> Reconciled(
    Result<AirwallexCardIntentRes> first,
    string intentId,
    Func<AirwallexCardIntentRes, bool> settled,
    CancellationToken ct
  )
  {
    if (
      !(
        first.IsFailure()
        && first.FailureOrDefault() is AirwallexCardApiException { IsReplay: true }
      )
    )
      return first;
    var seen = await this.GetCardIntent(intentId, ct);
    if (seen.IsSuccess() && seen.SuccessOrDefault() is { } i && settled(i))
      return i.ToResult();
    return first;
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

  // duplicate_request / an existing merchant_customer_id: return the customer
  public async Task<Result<AirwallexCustomerRes>> CreateCustomer(
    AirwallexCreateCustomerReq req,
    CancellationToken ct = default
  )
  {
    var first = await this.CardCall<AirwallexCustomerRes>(
      "create customer",
      HttpMethod.Post,
      "api/v1/pa/customers/create",
      req,
      ct
    );
    if (
      !(
        first.IsFailure()
        && first.FailureOrDefault() is AirwallexCardApiException { IsReplay: true }
      )
    )
      return first;
    var found = await this.ListCustomers(req.MerchantCustomerId, ct);
    if (found.IsSuccess() && found.SuccessOrDefault()!.Items.FirstOrDefault() is { } c)
      return c.ToResult();
    return first;
  }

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

  // the customer's consents (newest first as the gateway lists them): used to find the consent a setup intent created
  public Task<Result<AirwallexPaymentConsentListRes>> ListPaymentConsents(
    string customerId,
    int pageNum = 0,
    CancellationToken ct = default
  ) =>
    this.CardCall<AirwallexPaymentConsentListRes>(
      "list payment consents",
      HttpMethod.Get,
      $"api/v1/pa/payment_consents?customer_id={Uri.EscapeDataString(customerId)}&page_size=50&page_num={pageNum}",
      null,
      ct
    );

  // invalid-status (already disabled): confirm with a GET and return the consent
  public async Task<Result<AirwallexPaymentConsentRes>> DisablePaymentConsent(
    string consentId,
    string requestId,
    CancellationToken ct = default
  )
  {
    var first = await this.CardCall<AirwallexPaymentConsentRes>(
      "disable payment consent",
      HttpMethod.Post,
      $"api/v1/pa/payment_consents/{Uri.EscapeDataString(consentId)}/disable",
      new { request_id = requestId },
      ct
    );
    if (
      !(
        first.IsFailure()
        && first.FailureOrDefault() is AirwallexCardApiException { IsReplay: true }
      )
    )
      return first;
    var seen = await this.GetPaymentConsent(consentId, ct);
    if (
      seen.IsSuccess()
      && seen.SuccessOrDefault() is { } c
      && c.Status.Equals("DISABLED", StringComparison.OrdinalIgnoreCase)
    )
      return c.ToResult();
    return first;
  }

  // ---- intents ----

  // duplicate_request means this request_id already created the intent:
  // reconcile by merchant_order_id and return it
  public async Task<Result<AirwallexCardIntentRes>> CreateCardIntent(
    AirwallexCreateCardIntentReq req,
    CancellationToken ct = default
  )
  {
    var first = await this.CardCall<AirwallexCardIntentRes>(
      "create card intent",
      HttpMethod.Post,
      "api/v1/pa/payment_intents/create",
      req,
      ct
    );
    if (
      !(
        first.IsFailure()
        && first.FailureOrDefault() is AirwallexCardApiException { IsReplay: true }
      )
    )
      return first;
    var found = await this.ListCardIntentsByMerchantOrderId(req.MerchantOrderId, ct);
    if (found.IsSuccess() && found.SuccessOrDefault()!.Items.FirstOrDefault() is { } i)
      return i.ToResult();
    return first;
  }

  // Confirm with a saved consent. Pass AutoCapture=false (the default) for the
  // authorise-now, capture-later flow. A decline arrives as a SUCCESSFUL
  // response whose Status is not REQUIRES_CAPTURE; only transport / 4xx / 5xx
  // faults are failed Results.
  public async Task<Result<AirwallexCardIntentRes>> ConfirmCardIntent(
    string intentId,
    AirwallexConfirmCardIntentReq req,
    CancellationToken ct = default
  ) =>
    await this.Reconciled(
      await this.CardCall<AirwallexCardIntentRes>(
        "confirm card intent",
        HttpMethod.Post,
        $"api/v1/pa/payment_intents/{Uri.EscapeDataString(intentId)}/confirm",
        req,
        ct
      ),
      intentId,
      // the earlier confirm took effect once the intent left the initial state
      // or recorded an attempt
      i => i.Status != "REQUIRES_PAYMENT_METHOD" || i.LatestPaymentAttempt is not null,
      ct
    );

  public async Task<Result<AirwallexCardIntentRes>> CaptureCardIntent(
    string intentId,
    AirwallexCaptureCardIntentReq req,
    CancellationToken ct = default
  ) =>
    await this.Reconciled(
      await this.CardCall<AirwallexCardIntentRes>(
        "capture card intent",
        HttpMethod.Post,
        $"api/v1/pa/payment_intents/{Uri.EscapeDataString(intentId)}/capture",
        req,
        ct
      ),
      intentId,
      i => i.Status == "SUCCEEDED" && i.CapturedAmount > 0,
      ct
    );

  public async Task<Result<AirwallexCardIntentRes>> CancelCardIntent(
    string intentId,
    AirwallexCancelCardIntentReq req,
    CancellationToken ct = default
  ) =>
    await this.Reconciled(
      await this.CardCall<AirwallexCardIntentRes>(
        "cancel card intent",
        HttpMethod.Post,
        $"api/v1/pa/payment_intents/{Uri.EscapeDataString(intentId)}/cancel",
        req,
        ct
      ),
      intentId,
      i => i.Status == "CANCELLED",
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
