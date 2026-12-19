using System.Text.Json.Serialization;
using CSharp_Result;

namespace App.Modules.Payments.Airwallex;

// PayNow acceptance over the same intent API as cards (shapes confirmed on the Airwallex demo sandbox, 19 Dec 2026):
// confirm with payment_method {type: "pay_now", pay_now: {}} -> REQUIRES_CUSTOMER_ACTION with
// next_action {type: "render_qrcode", qrcode: "<EMV PayNow payload>", url: "<hosted QR page>"}; the attempt expires
// 10 minutes after the confirm (latest_payment_attempt.expires_at).
public record AirwallexPayNowConfirmReq
{
  [JsonPropertyName("request_id")]
  public required string RequestId { get; init; }

  [JsonPropertyName("payment_method")]
  public AirwallexPayNowMethod PaymentMethod { get; init; } = new();
}

public record AirwallexPayNowMethod
{
  [JsonPropertyName("type")]
  public string Type { get; init; } = "pay_now";

  [JsonPropertyName("pay_now")]
  public Dictionary<string, string> PayNow { get; init; } = [];
}

public record AirwallexPayNowCreateReq
{
  [JsonPropertyName("request_id")]
  public required string RequestId { get; init; }

  [JsonPropertyName("amount")]
  [JsonConverter(typeof(AirwallexMoneyJsonConverter))]
  public required decimal Amount { get; init; }

  [JsonPropertyName("currency")]
  public required string Currency { get; init; }

  [JsonPropertyName("merchant_order_id")]
  public required string MerchantOrderId { get; init; }

  [JsonPropertyName("metadata")]
  public Dictionary<string, string>? Metadata { get; init; }
}

public record AirwallexNextAction
{
  [JsonPropertyName("type")]
  public string? Type { get; init; }

  [JsonPropertyName("qrcode")]
  public string? QrCode { get; init; }

  [JsonPropertyName("url")]
  public string? Url { get; init; }
}

public record AirwallexPayNowAttemptRes
{
  [JsonPropertyName("status")]
  public string? Status { get; init; }

  [JsonPropertyName("expires_at")]
  public string? ExpiresAt { get; init; }
}

public record AirwallexPayNowIntentRes
{
  [JsonPropertyName("id")]
  public string Id { get; init; } = "";

  [JsonPropertyName("amount")]
  public decimal? Amount { get; init; }

  [JsonPropertyName("captured_amount")]
  public decimal CapturedAmount { get; init; }

  [JsonPropertyName("currency")]
  public string Currency { get; init; } = "";

  [JsonPropertyName("merchant_order_id")]
  public string? MerchantOrderId { get; init; }

  // REQUIRES_PAYMENT_METHOD | REQUIRES_CUSTOMER_ACTION | SUCCEEDED | CANCELLED ...
  [JsonPropertyName("status")]
  public string Status { get; init; } = "";

  [JsonPropertyName("client_secret")]
  public string? ClientSecret { get; init; }

  [JsonPropertyName("next_action")]
  public AirwallexNextAction? NextAction { get; init; }

  [JsonPropertyName("latest_payment_attempt")]
  public AirwallexPayNowAttemptRes? LatestPaymentAttempt { get; init; }
}

public record AirwallexPayNowIntentListRes
{
  [JsonPropertyName("items")]
  public AirwallexPayNowIntentRes[] Items { get; init; } = [];
}

public record AirwallexPayNowCancelReq
{
  [JsonPropertyName("request_id")]
  public required string RequestId { get; init; }

  [JsonPropertyName("cancellation_reason")]
  public string? CancellationReason { get; init; }
}

public partial class AirWallexClient
{
  // duplicate_request = this request id already made the intent: found again by merchant order id
  public async Task<Result<AirwallexPayNowIntentRes>> CreatePayNowIntent(AirwallexPayNowCreateReq req,
    CancellationToken ct = default)
  {
    var first = await this.CardCall<AirwallexPayNowIntentRes>("create paynow intent", HttpMethod.Post,
      "api/v1/pa/payment_intents/create", req, ct);
    if (!(first.IsFailure() && first.FailureOrDefault() is AirwallexCardApiException { IsReplay: true }))
      return first;
    var found = await this.ListPayNowIntents(req.MerchantOrderId, ct);
    // only an intent the gateway itself ties to THIS order id is ours
    if (found.IsSuccess()
      && found.SuccessOrDefault()!.Items.FirstOrDefault(x => x.MerchantOrderId == req.MerchantOrderId) is { } i)
      return i.ToResult();
    return first;
  }

  // a replayed confirm (duplicate_request) answers with the intent as it is now (its next_action included)
  public async Task<Result<AirwallexPayNowIntentRes>> ConfirmPayNowIntent(string intentId,
    AirwallexPayNowConfirmReq req, CancellationToken ct = default)
  {
    var first = await this.CardCall<AirwallexPayNowIntentRes>("confirm paynow intent", HttpMethod.Post,
      $"api/v1/pa/payment_intents/{Uri.EscapeDataString(intentId)}/confirm", req, ct);
    if (!(first.IsFailure() && first.FailureOrDefault() is AirwallexCardApiException { IsReplay: true }))
      return first;
    var now = await this.GetPayNowIntent(intentId, ct);
    return now.IsSuccess() && now.SuccessOrDefault() is { } i ? i.ToResult() : first;
  }

  // a failed cancel is answered with the intent as it is now when that settles it (already cancelled, or paid)
  public async Task<Result<AirwallexPayNowIntentRes>> CancelPayNowIntent(string intentId,
    AirwallexPayNowCancelReq req, CancellationToken ct = default)
  {
    var first = await this.CardCall<AirwallexPayNowIntentRes>("cancel paynow intent", HttpMethod.Post,
      $"api/v1/pa/payment_intents/{Uri.EscapeDataString(intentId)}/cancel", req, ct);
    if (first.IsSuccess())
      return first;
    var now = await this.GetPayNowIntent(intentId, ct);
    return now.IsSuccess() && now.SuccessOrDefault() is { Status: "CANCELLED" or "SUCCEEDED" } i ? i.ToResult() : first;
  }

  public Task<Result<AirwallexPayNowIntentRes?>> GetPayNowIntent(string intentId, CancellationToken ct = default) =>
    this.CardCall<AirwallexPayNowIntentRes>("get paynow intent", HttpMethod.Get,
        $"api/v1/pa/payment_intents/{Uri.EscapeDataString(intentId)}", null, ct, notFoundIsNull: true)
      .Then(r => (AirwallexPayNowIntentRes?)r, Errors.MapNone);

  public Task<Result<AirwallexPayNowIntentListRes>> ListPayNowIntents(string merchantOrderId,
    CancellationToken ct = default) =>
    this.CardCall<AirwallexPayNowIntentListRes>("list paynow intents", HttpMethod.Get,
      $"api/v1/pa/payment_intents?merchant_order_id={Uri.EscapeDataString(merchantOrderId)}", null, ct);
}
