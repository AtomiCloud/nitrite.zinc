using System.ComponentModel.DataAnnotations;

namespace App.StartUp.Options;

public class PaymentOption
{
  public const string Key = "Payment";

  public AirwallexOption Airwallex { get; set; } = new();

  public CardOption Card { get; set; } = new();

  public WalletOption Wallet { get; set; } = new();
}

public class AirwallexOption
{
  [Required, Url]
  public string BaseAddress { get; set; } = string.Empty;

  [Required, MinLength(1)]
  public string ClientId { get; set; } = string.Empty;

  [Required, MinLength(1)]
  public string ApiKey { get; set; } = string.Empty;

  [Required, MaxLength(1)]
  public string WebhookKey { get; set; } = string.Empty;
}

// Pay-by-saved-card settings (CARD-V1 section 2.2)
public class CardOption
{
  // card setup + card checkout
  public bool Enabled { get; set; } = true;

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
  public bool TopUpEnabled { get; set; } = false;

  // POST Withdrawal/{userId}
  public bool WithdrawalEnabled { get; set; } = false;

  // paying for a booking from the wallet, for non-admins
  public bool PurchaseEnabled { get; set; } = false;
}
