using System.Text.Json.Serialization;

namespace App.Modules.Payments.Airwallex;

public record AirwallexEvent
{
  [JsonPropertyName("id")]
  public string Id { get; set; } = string.Empty;

  [JsonPropertyName("name")]
  public string Name { get; set; } = string.Empty;

  [JsonPropertyName("account_id")]
  public string AirwallexEventAccountId { get; set; } = string.Empty;

  [JsonPropertyName("accountId")]
  public string AccountId { get; set; } = string.Empty;

  [JsonPropertyName("data")]
  public AirwallexEventData Data { get; set; } = new();

  [JsonPropertyName("created_at")]
  public string AirwallexEventCreatedAt { get; set; } = string.Empty;

  [JsonPropertyName("createdAt")]
  public string CreatedAt { get; set; } = string.Empty;

  [JsonPropertyName("sourceId")]
  public string SourceId { get; set; } = string.Empty;
}

public record AirwallexEventData
{
  [JsonPropertyName("object")]
  public AirwallexEventDataObject Object { get; set; } = new();
}

public record AirwallexEventDataObject
{
  [JsonPropertyName("amount")]
  public decimal Amount { get; set; }

  [JsonPropertyName("base_amount")]
  public decimal BaseAmount { get; set; }

  [JsonPropertyName("base_currency")]
  public string BaseCurrency { get; set; } = string.Empty;

  [JsonPropertyName("captured_amount")]
  public decimal CapturedAmount { get; set; }

  [JsonPropertyName("created_at")]
  public string CreatedAt { get; set; } = string.Empty;

  [JsonPropertyName("currency")]
  public string Currency { get; set; } = string.Empty;

  [JsonPropertyName("descriptor")]
  public string Descriptor { get; set; } = string.Empty;

  [JsonPropertyName("id")]
  public string Id { get; set; } = string.Empty;

  // string, not Guid: deposits use a bare Guid, but card charges use "ssa_..." and
  // dashboard-created objects carry arbitrary text; a Guid here fails model
  // binding (400) and Airwallex then retries the event for days
  [JsonPropertyName("merchant_order_id")]
  public string MerchantOrderId { get; set; } = string.Empty;

  // refund.* events: the intent the money returned to (absent elsewhere)
  [JsonPropertyName("payment_intent_id")]
  public string PaymentIntentId { get; set; } = string.Empty;

  // string, not Guid: payment intents use a bare Guid, but transfer (payout)
  // request ids are "{withdrawalId}-{attempt}" and would fail Guid parsing
  [JsonPropertyName("request_id")]
  public string RequestId { get; set; } = string.Empty;

  [JsonPropertyName("status")]
  public string Status { get; set; } = string.Empty;

  // refund.settled events: the card network's reference for the refund
  // (absent on other event types, and on refund events before settlement)
  [JsonPropertyName("acquirer_reference_number")]
  public string? AcquirerReferenceNumber { get; set; }

  [JsonPropertyName("updated_at")]
  public string UpdatedAt { get; set; } = string.Empty;
}
