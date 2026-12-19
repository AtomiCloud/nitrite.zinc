using System.Text.Json.Serialization;

namespace App.Modules.Payments.Airwallex;

// Card-on-file request / response models (CARD-V1 section 2.3, 2.5). Kept apart
// from ReqModels.cs / ResModel.cs: the deposit models there type request ids as
// Guid, card requests use "ssa_{chargeId}" style string ids.

public record AirwallexCreateCustomerReq
{
  [JsonPropertyName("request_id")]
  public required string RequestId { get; init; }

  [JsonPropertyName("merchant_customer_id")]
  public required string MerchantCustomerId { get; init; }
}

public record AirwallexCustomerRes
{
  [JsonPropertyName("id")]
  public string Id { get; init; } = "";

  [JsonPropertyName("merchant_customer_id")]
  public string MerchantCustomerId { get; init; } = "";
}

public record AirwallexCustomerListRes
{
  [JsonPropertyName("items")]
  public AirwallexCustomerRes[] Items { get; init; } = [];
}

public record AirwallexClientSecretRes
{
  [JsonPropertyName("client_secret")]
  public string ClientSecret { get; init; } = "";

  [JsonPropertyName("expired_time")]
  public string? ExpiredTime { get; init; }
}

public record AirwallexCardCard
{
  [JsonPropertyName("brand")]
  public string? Brand { get; init; }

  [JsonPropertyName("last4")]
  public string? Last4 { get; init; }

  [JsonPropertyName("expiry_month")]
  public string? ExpiryMonth { get; init; }

  [JsonPropertyName("expiry_year")]
  public string? ExpiryYear { get; init; }
}

public record AirwallexConsentPaymentMethod
{
  [JsonPropertyName("id")]
  public string? Id { get; init; }

  [JsonPropertyName("type")]
  public string? Type { get; init; }

  [JsonPropertyName("card")]
  public AirwallexCardCard? Card { get; init; }
}

public record AirwallexPaymentConsentRes
{
  [JsonPropertyName("id")]
  public string Id { get; init; } = "";

  [JsonPropertyName("customer_id")]
  public string? CustomerId { get; init; }

  // PENDING_VERIFICATION | VERIFIED | DISABLED ... (kept a string on purpose)
  [JsonPropertyName("status")]
  public string Status { get; init; } = "";

  [JsonPropertyName("next_triggered_by")]
  public string? NextTriggeredBy { get; init; }

  [JsonPropertyName("merchant_trigger_reason")]
  public string? MerchantTriggerReason { get; init; }

  [JsonPropertyName("payment_method")]
  public AirwallexConsentPaymentMethod? PaymentMethod { get; init; }

  // the consent's initial verification payment: the 3DS outcome lives on ITS latest attempt, not on the consent
  [JsonPropertyName("initial_payment_intent_id")]
  public string? InitialPaymentIntentId { get; init; }

  // ISO-8601 with an offset, e.g. 2026-12-14T17:35:17+0000 (see CreatedAtUtc)
  [JsonPropertyName("created_at")]
  public string? CreatedAt { get; init; }

  public DateTime? CreatedAtUtc => AirwallexTime.Parse(this.CreatedAt);

  // free-form metadata we put on the consent (setup_ref)
  [JsonPropertyName("metadata")]
  public Dictionary<string, string>? Metadata { get; init; }
}

public record AirwallexCreateCardIntentReq
{
  [JsonPropertyName("request_id")]
  public required string RequestId { get; init; }

  [JsonPropertyName("amount")]
  [JsonConverter(typeof(AirwallexMoneyJsonConverter))]
  public required decimal Amount { get; init; }

  [JsonPropertyName("currency")]
  public required string Currency { get; init; }

  [JsonPropertyName("customer_id")]
  public required string CustomerId { get; init; }

  // "ssa_{chargeId}"
  [JsonPropertyName("merchant_order_id")]
  public required string MerchantOrderId { get; init; }

  [JsonPropertyName("metadata")]
  public Dictionary<string, string>? Metadata { get; init; }

  // only the card-setup intent sets these (the hosted page needs them); a charge leaves them out
  [JsonPropertyName("return_url")]
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public string? ReturnUrl { get; init; }

  [JsonPropertyName("descriptor")]
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public string? Descriptor { get; init; }

  [JsonPropertyName("payment_method_options")]
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public AirwallexCardPaymentMethodOptions? PaymentMethodOptions { get; init; }
}

public record AirwallexConfirmCardIntentReq
{
  [JsonPropertyName("request_id")]
  public required string RequestId { get; init; }

  [JsonPropertyName("payment_consent_id")]
  public required string PaymentConsentId { get; init; }

  [JsonPropertyName("customer_id")]
  public string? CustomerId { get; init; }

  // Airwallex wants a syntactically valid return_url even for an off-session
  // charge that never redirects (proven in alcohol.zinc)
  [JsonPropertyName("return_url")]
  public required string ReturnUrl { get; init; }

  [JsonPropertyName("payment_method_options")]
  public AirwallexCardPaymentMethodOptions PaymentMethodOptions { get; init; } = new();
}

public record AirwallexCardPaymentMethodOptions
{
  [JsonPropertyName("card")]
  public AirwallexCardOptions Card { get; init; } = new();
}

public record AirwallexCardOptions
{
  // CARD-V1: authorise now, capture when the ticket is bought
  // null = not sent (the card-setup intent leaves capture to the gateway: there is nothing to capture)
  [JsonPropertyName("auto_capture")]
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public bool? AutoCapture { get; init; } = false;

  // FORCE_3DS makes the hosted page run 3DS when the card is saved (without it the sandbox skips it); null = the gateway decides
  [JsonPropertyName("three_ds_action")]
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public string? ThreeDsAction { get; init; }
}

public record AirwallexCaptureCardIntentReq
{
  // "ssk_{chargeId}"
  [JsonPropertyName("request_id")]
  public required string RequestId { get; init; }

  [JsonPropertyName("amount")]
  [JsonConverter(typeof(AirwallexNullableMoneyJsonConverter))]
  public decimal? Amount { get; init; }
}

public record AirwallexCancelCardIntentReq
{
  // "ssv_{chargeId}"
  [JsonPropertyName("request_id")]
  public required string RequestId { get; init; }

  [JsonPropertyName("cancellation_reason")]
  public string? CancellationReason { get; init; }
}

// Why an attempt failed. Per the Airwallex docs the attempt carries
// failure_details; the exact inner shape is confirmed in the sandbox run (WP11),
// so unknown fields are tolerated and kept raw in Details.
public record AirwallexFailureDetails
{
  [JsonPropertyName("code")]
  public string? Code { get; init; }

  [JsonPropertyName("message")]
  public string? Message { get; init; }

  [JsonPropertyName("details")]
  public global::System.Text.Json.JsonElement? Details { get; init; }
}

public record AirwallexCardAttemptRes
{
  [JsonPropertyName("id")]
  public string? Id { get; init; }

  [JsonPropertyName("status")]
  public string? Status { get; init; }

  [JsonPropertyName("failure_details")]
  public AirwallexFailureDetails? FailureDetails { get; init; }

  [JsonPropertyName("failure_code")]
  public string? FailureCode { get; init; }

  [JsonPropertyName("payment_consent_id")]
  public string? PaymentConsentId { get; init; }

  // what the attempt actually authorised (field names per the payment_attempt object; confirmed in the WP11 sandbox)
  [JsonPropertyName("amount")]
  public decimal? Amount { get; init; }

  [JsonPropertyName("captured_amount")]
  public decimal? CapturedAmount { get; init; }

  [JsonPropertyName("currency")]
  public string? Currency { get; init; }

  // the decline reason however the gateway chose to report it
  public string? DeclineCode => this.FailureDetails?.Code ?? this.FailureCode;

  [JsonPropertyName("authentication_data")]
  public AirwallexAuthenticationData? AuthenticationData { get; init; }
}

public record AirwallexAuthenticationData
{
  [JsonPropertyName("authentication_type")]
  public string? AuthenticationType { get; init; }

  [JsonPropertyName("ds_data")]
  public AirwallexDsData? DsData { get; init; }
}

// 3DS data of an attempt. Every field is a string in the docs; read leniently (a number is read as text) because a
// wrong type must never make the whole response unreadable. Only the EMV status and the ECI are used.
public record AirwallexDsData
{
  [JsonPropertyName("pa_res_status")]
  public global::System.Text.Json.JsonElement? PaResStatus { get; init; }

  [JsonPropertyName("eci")]
  public global::System.Text.Json.JsonElement? Eci { get; init; }

  [JsonPropertyName("version")]
  public global::System.Text.Json.JsonElement? Version { get; init; }

  [JsonPropertyName("frictionless")]
  public global::System.Text.Json.JsonElement? Frictionless { get; init; }

  public static string? Text(global::System.Text.Json.JsonElement? e) =>
    e is { } v && v.ValueKind is global::System.Text.Json.JsonValueKind.String or global::System.Text.Json.JsonValueKind.Number ? v.ToString() : null;

  // the EMV status letter of the outcome, null when 3DS did not run
  public string? Outcome() => Domain.Card.ThreeDs.Summarize(Text(this.PaResStatus), Text(this.Eci));
}

public record AirwallexCardIntentRes
{
  [JsonPropertyName("id")]
  public string Id { get; init; } = "";

  [JsonPropertyName("request_id")]
  public string? RequestId { get; init; }

  // null when the gateway did not state it (a card setup then fails closed: not "amount 0")
  [JsonPropertyName("amount")]
  public decimal? Amount { get; init; }

  [JsonPropertyName("captured_amount")]
  public decimal CapturedAmount { get; init; }

  [JsonPropertyName("currency")]
  public string Currency { get; init; } = "";

  [JsonPropertyName("merchant_order_id")]
  public string? MerchantOrderId { get; init; }

  [JsonPropertyName("customer_id")]
  public string? CustomerId { get; init; }

  // REQUIRES_PAYMENT_METHOD | REQUIRES_CUSTOMER_ACTION | PENDING_REVIEW |
  // REQUIRES_CAPTURE | SUCCEEDED | CANCELLED ... (a string on purpose)
  [JsonPropertyName("status")]
  public string Status { get; init; } = "";

  [JsonPropertyName("latest_payment_attempt")]
  public AirwallexCardAttemptRes? LatestPaymentAttempt { get; init; }

  [JsonPropertyName("metadata")]
  public Dictionary<string, string>? Metadata { get; init; }

  // the consent the intent created (a setup intent) or was confirmed with
  [JsonPropertyName("payment_consent_id")]
  public string? PaymentConsentId { get; init; }

  [JsonPropertyName("client_secret")]
  public string? ClientSecret { get; init; }
}

public record AirwallexPaymentConsentListRes
{
  [JsonPropertyName("has_more")]
  public bool HasMore { get; init; }

  [JsonPropertyName("items")]
  public AirwallexPaymentConsentRes[] Items { get; init; } = [];
}

public record AirwallexCardIntentListRes
{
  [JsonPropertyName("items")]
  public AirwallexCardIntentRes[] Items { get; init; } = [];
}

public static class AirwallexTime
{
  // Airwallex prints offsets as +0000 (no colon): accept both forms, never throw
  public static DateTime? Parse(string? s)
  {
    if (string.IsNullOrWhiteSpace(s))
      return null;
    var t = global::System.Text.RegularExpressions.Regex.Replace(s.Trim(), @"([+-]\d{2})(\d{2})$", "$1:$2");
    return DateTimeOffset.TryParse(t, global::System.Globalization.CultureInfo.InvariantCulture, global::System.Globalization.DateTimeStyles.AssumeUniversal, out var d)
      ? d.UtcDateTime
      : null;
  }
}
