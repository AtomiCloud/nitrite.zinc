using System.Text.Json.Serialization;

namespace App.Modules.Payments.Airwallex;

// Payouts: beneficiaries and transfers (POC). Field names follow the Airwallex payouts docs
// (https://www.airwallex.com/docs/api/payouts/beneficiaries, .../transfers). The SG PayNow routing values
// ('phone_number' + "+65-XXXXXXXX" + FAST) are verified on the Airwallex demo account, 17 Dec 2026; the form schema does
// not list them (only bank accounts), the API validates them: see scripts/airwallex-probe/paynow-payout.ts.

public record AirwallexCreateBeneficiaryReq
{
  [JsonPropertyName("beneficiary")]
  public required AirwallexPayoutBeneficiary Beneficiary { get; init; }

  [JsonPropertyName("transfer_methods")]
  public string[] TransferMethods { get; init; } = ["LOCAL"];

  [JsonPropertyName("nickname")]
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public string? Nickname { get; init; }
}

public record AirwallexPayoutBeneficiary
{
  [JsonPropertyName("entity_type")]
  public string EntityType { get; init; } = "PERSONAL";

  [JsonPropertyName("first_name")]
  public required string FirstName { get; init; }

  [JsonPropertyName("last_name")]
  public required string LastName { get; init; }

  [JsonPropertyName("bank_details")]
  public required AirwallexPayoutBankDetails BankDetails { get; init; }
}

public record AirwallexPayoutBankDetails
{
  [JsonPropertyName("account_currency")]
  public string AccountCurrency { get; init; } = "SGD";

  // the legal name of the account holder (PayNow: the registered name)
  [JsonPropertyName("account_name")]
  public required string AccountName { get; init; }

  [JsonPropertyName("bank_country_code")]
  public string BankCountryCode { get; init; } = "SG";

  [JsonPropertyName("account_routing_type1")]
  public required string AccountRoutingType1 { get; init; }

  [JsonPropertyName("account_routing_value1")]
  public required string AccountRoutingValue1 { get; init; }

  [JsonPropertyName("local_clearing_system")]
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public string? LocalClearingSystem { get; init; }
}

public record AirwallexBeneficiaryRes
{
  [JsonPropertyName("beneficiary_id")]
  public string? BeneficiaryId { get; init; }

  [JsonPropertyName("id")]
  public string? Id { get; init; }

  public string? ResolvedId => string.IsNullOrWhiteSpace(this.BeneficiaryId) ? this.Id : this.BeneficiaryId;
}

public record AirwallexPayoutReq
{
  [JsonPropertyName("request_id")]
  public required string RequestId { get; init; }

  [JsonPropertyName("beneficiary_id")]
  public required string BeneficiaryId { get; init; }

  [JsonPropertyName("source_currency")]
  public string SourceCurrency { get; init; } = "SGD";

  [JsonPropertyName("transfer_currency")]
  public string TransferCurrency { get; init; } = "SGD";

  [JsonPropertyName("transfer_amount")]
  public required decimal TransferAmount { get; init; }

  [JsonPropertyName("transfer_method")]
  public string TransferMethod { get; init; } = "LOCAL";

  // 'Business expenses' in the portal; the API enum value is unconfirmed (docs example: "travel")
  [JsonPropertyName("reason")]
  public required string Reason { get; init; }

  // shown to the recipient on their bank statement
  [JsonPropertyName("reference")]
  public required string Reference { get; init; }

  // internal, not passed to the beneficiary
  [JsonPropertyName("remarks")]
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public string? Remarks { get; init; }
}

public record AirwallexPayoutFailure
{
  [JsonPropertyName("code")]
  public string? Code { get; init; }
}

public record AirwallexPayoutRes
{
  [JsonPropertyName("id")]
  public string Id { get; init; } = "";

  [JsonPropertyName("request_id")]
  public string RequestId { get; init; } = "";

  [JsonPropertyName("status")]
  public string Status { get; init; } = "";

  [JsonPropertyName("fee_amount")]
  public decimal? FeeAmount { get; init; }

  [JsonPropertyName("failure_reason")]
  public string? FailureReason { get; init; }

  [JsonPropertyName("failure_type")]
  public string? FailureType { get; init; }

  [JsonPropertyName("failure")]
  public AirwallexPayoutFailure? Failure { get; init; }

  // e.g. INCORRECT_ROUTING (the type) with failure_reason "90701: Account closed" as the detail
  public string? FailureCode => this.Failure?.Code ?? this.FailureType ?? this.FailureReason;
}

public record AirwallexPayoutListRes
{
  [JsonPropertyName("items")]
  public AirwallexPayoutRes[] Items { get; init; } = [];
}
