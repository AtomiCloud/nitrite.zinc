using System.ComponentModel.DataAnnotations;

namespace App.StartUp.Options;

public class PaymentOption
{
  public const string Key = "Payment";

  public AirwallexOption Airwallex { get; set; } = new();

  public CardOption Card { get; set; } = new();

  public WalletOption Wallet { get; set; } = new();

  // PayNow at buy: the user's payout profile now, PayNow bookings and auto-refunds in later steps
  public PayNowOption PayNow { get; set; } = new();

  public const string CardTokenKeyMessage =
    "Payment:Card:EmailTokenKey must be at least 16 characters when Payment:Card:Enabled is true";

  // a card-declined email link is signed with this key: never enable cards without one
  public static bool CardTokenKeyIsSet(PaymentOption o) =>
    !o.Card.Enabled || (o.Card.EmailTokenKey?.Length ?? 0) >= 16;

  public const string CardNeedsAirwallexMessage =
    "Payment:Card:Enabled requires Payment:Airwallex:Enabled (cards are saved and charged through Airwallex)";

  public static bool CardHasProvider(PaymentOption o) => !o.Card.Enabled || o.Airwallex.Enabled;

  public const string PayNowNeedsAirwallexMessage =
    "Payment:PayNow:Enabled requires Payment:Airwallex:Enabled (PayNow is collected and refunded through Airwallex)";

  public static bool PayNowHasProvider(PaymentOption o) => !o.PayNow.Enabled || o.Airwallex.Enabled;

  // nested [Range] attributes are not checked by the top-level ValidateDataAnnotations, so say it here
  public const string PayNowTtlMessage = "Payment:PayNow:OrderTtlMinutes must be between 1 and 120";

  public static bool PayNowTtlInRange(PaymentOption o) => o.PayNow.OrderTtlMinutes is >= 1 and <= 120;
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

  // the coordinate that owns the binding. Unset/empty = App:Landscape (default); an explicit value must
  // still equal App:Landscape (AirwallexEndpointPolicy), so a wrong value fails closed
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

  // card setups a user may start per rolling 24 hours
  [Range(1, 100)]
  public int MaxSetupsPerDay { get; set; } = 5;

  // HMAC key (secret) of the card-declined email link; 16+ chars once Card is enabled
  public string EmailTokenKey { get; set; } = string.Empty;

  // how long the email link stays valid
  [Range(1, 90)]
  public int EmailTokenValidDays { get; set; } = 14;

  // verify 3DS + merchant/unscheduled on a saved-card consent (ConsentVerification);
  // false = status VERIFIED alone, for a sandbox that does not return those fields
  public bool StrictConsentChecks { get; set; } = true;

  // strict mode also requires a successful 3DS outcome (read from the consent's initial payment attempt); false relaxes
  // only that, never the merchant / unscheduled / setup_ref checks
  public bool Require3ds { get; set; } = true;

  // 3DS outcomes (EMV status letters) that count as success in strict mode: Y authenticated, A attempted
  public string[] ThreeDsSuccessValues { get; set; } = ["Y", "A"];
  // ROLLOUT GATE for CARD BOOKINGS, separate from Enabled (saving a card): stays false until
  // capture/void (WP6), refunds (WP7) and the tin seat hand-off (WP8) are live
  public bool BookingsEnabled { get; set; } = false;

  // at most one card-declined email per user per this many hours
  [Range(1, 168)]
  public int DeclineEmailWindowHours { get; set; } = 6;
}

// Wallet features, kept in code but hidden behind flags (CARD-V1 section 2.2).
// A disabled flag makes the endpoint answer 404 even for direct API calls;
// admin wallet tools are unaffected.
public class WalletOption
{
  // POST Payment/{walletId}
  public bool TopUpEnabled { get; set; } = false;

  // POST Withdrawal/{userId}
  public bool WithdrawalEnabled { get; set; } = false;

  // paying for a booking from the wallet, for non-admins
  public bool PurchaseEnabled { get; set; } = false;
}

// PayNow-at-buy settings. Everything defaults OFF: a disabled flag makes its endpoints answer 404
// "Feature disabled" even for direct API calls.
public class PayNowOption
{
  // PayNow payout profile (GET/PUT/DELETE User/{id}/paynow); requires Payment:Airwallex:Enabled
  public bool Enabled { get; set; } = false;

  // ROLLOUT GATE for PAYING A BOOKING with PayNow, separate from Enabled
  public bool BookingsEnabled { get; set; } = false;

  // refunds of PayNow-paid bookings are sent automatically to the payout profile
  public bool AutoRefundEnabled { get; set; } = false;

  // minutes a PayNow order stays payable
  [Range(1, 120)]
  public int OrderTtlMinutes { get; set; } = 10;
}
