using System.ComponentModel.DataAnnotations;
using App.Modules.Bookings.Data;
using App.Modules.Wallets.Data;

namespace App.Modules.Users.Data;

public class UserData
{
  // JWT Sub
  [MaxLength(128)]
  public string Id { get; set; } = string.Empty;

  // Custom Username
  [MaxLength(256)]
  public string Username { get; set; } = string.Empty;

  // Optional Email
  [MaxLength(256)]
  public string? Email { get; set; } = null;

  // Optional Email Verified
  public bool? EmailVerified { get; set; } = null;

  // iat of the ID token the stored Email/EmailVerified came from (null = never synced from a token)
  public DateTime? EmailSnapshotAt { get; set; }

  // Optional Roles
  public string[]? Roles { get; set; } = null;

  // Admin-managed roles for discount/pricing targeting — Roles above mirrors
  // the Logto JWT and is overwritten by the frontend token sync, so
  // admin-granted roles live here and MUST survive that sync (the record
  // Update mapper deliberately never touches this column)
  public string[] ExtraRoles { get; set; } = [];

  // user-controlled booking-email opt-out (default ON). Like ExtraRoles it
  // MUST survive the token sync — the record Update mapper never touches it
  public bool EmailNotifications { get; set; } = true;

  // opt-in (default OFF) marketing consent for the DurianCloud network. MUST
  // survive the token sync — the record Update mapper never touches it
  public bool MarketingConsent { get; set; } = false;

  // UTC time MarketingConsent last changed; null = never decided
  public DateTime? MarketingConsentAt { get; set; }

  // PDPA erasure audit: when the account wipe anonymized this row (null =
  // never wiped). A set stamp refuses re-wipe and blocks the token-sync
  // Update path from repopulating identity fields.
  public DateTime? WipedAt { get; set; }

  // the acting admin's sub that performed the wipe
  [MaxLength(128)]
  public string? WipedById { get; set; }

  // Reference
  public WalletData? Wallet { get; set; }
}
