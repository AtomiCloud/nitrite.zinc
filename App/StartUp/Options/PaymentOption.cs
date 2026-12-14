using System.ComponentModel.DataAnnotations;

namespace App.StartUp.Options;

public class PaymentOption
{
  public const string Key = "Payment";

  public AirwallexOption Airwallex { get; set; } = new();

  public CardOption Card { get; set; } = new();

  public WalletOption Wallet { get; set; } = new();
}

public class AirwallexOption : IValidatableObject
{
  // Provider-absent by default (environments.md §0.7 C5): a fork starts with no
  // payment provider; only an approved TEST binding is attached explicitly.
  public bool Enabled { get; set; } = false;

  // explicit owner decision to call the live endpoint; sandbox/local otherwise
  public bool AllowLive { get; set; } = false;

  // attestation of WHICH target-owned binding is attached (never inherited from a
  // source): "fixture" (the local fake server), "sandbox" (an approved target TEST
  // account) or "live" (serving landscape + AllowLive). Must match the endpoint.
  public string Binding { get; set; } = string.Empty;

  // the coordinate that owns the binding; must equal App:Landscape
  public string TargetLandscape { get; set; } = string.Empty;

  public string BaseAddress { get; set; } = string.Empty;

  public string ClientId { get; set; } = string.Empty;

  public string ApiKey { get; set; } = string.Empty;

  public string WebhookKey { get; set; } = string.Empty;

  // credentials are required only when a provider is attached
  public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
  {
    if (!Enabled)
      yield break;
    if (!Uri.TryCreate(BaseAddress, UriKind.Absolute, out _))
      yield return new ValidationResult(
        "Payment:Airwallex:BaseAddress must be an absolute URL when Enabled",
        [nameof(BaseAddress)]
      );
    if (string.IsNullOrEmpty(ClientId))
      yield return new ValidationResult(
        "Payment:Airwallex:ClientId is required when Enabled",
        [nameof(ClientId)]
      );
    if (string.IsNullOrEmpty(ApiKey))
      yield return new ValidationResult(
        "Payment:Airwallex:ApiKey is required when Enabled",
        [nameof(ApiKey)]
      );
    if (WebhookKey.Length < 16)
      yield return new ValidationResult(
        "Payment:Airwallex:WebhookKey must be at least 16 characters when Enabled",
        [nameof(WebhookKey)]
      );
  }
}

// Pay-by-saved-card settings (CARD-V1 section 2.2)
public class CardOption
{
  // card setup + card checkout
  public bool Enabled { get; set; } = false;

  // the whole create + confirm inside Booking buying/{id}
  [Range(1, 120)]
  public int AuthTimeoutSeconds { get; set; } = 10;

  // times the "I have updated my card" button may revive the same card after a decline
  [Range(0, 100)]
  public int ReactivationsPerCard { get; set; } = 1;
}

// Wallet features, kept in code but hidden behind flags (CARD-V1 section 2.2).
// A disabled flag makes the endpoint answer 404 even for direct API calls;
// admin wallet tools are unaffected.
public class WalletOption
{
  // POST Payment/{walletId}
  public bool TopUpEnabled { get; set; } = true;

  // POST Withdrawal/{userId}
  public bool WithdrawalEnabled { get; set; } = true;

  // paying for a booking from the wallet, for non-admins
  public bool PurchaseEnabled { get; set; } = true;
}
