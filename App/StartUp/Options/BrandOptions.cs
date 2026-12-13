using System.ComponentModel.DataAnnotations;

namespace App.StartUp.Options;

// The ONE place every user-facing brand detail lives: emails, invoices,
// transaction text and payout references all read from here, so renaming the
// product or filling in the real domain later is a settings-only change.
//
// TODO(snatcherseal): no domain exists yet. Every `snatcherseal.example` value
// in the settings files is a placeholder; replace Domain, SiteUrl,
// SupportEmail, SenderEmail, LogoUrl, TelegramUrl and WhatsAppUrl once known.
public class BrandOptions
{
  public const string Key = "Brand";

  // Display name, e.g. in email headers, subjects and transaction text
  [Required, MinLength(1)]
  public string Name { get; set; } = "SnatcherSeal";

  // One-line tagline shown under the logo in emails
  [Required]
  public string Tagline { get; set; } = string.Empty;

  // Bare host name (no scheme), shown on invoices
  [Required, MinLength(1)]
  public string Domain { get; set; } = string.Empty;

  // Public website, used for links in emails
  [Required, Url]
  public string SiteUrl { get; set; } = string.Empty;

  [Required, EmailAddress]
  public string SupportEmail { get; set; } = string.Empty;

  // From-address / display name for transactional email
  [Required, EmailAddress]
  public string SenderEmail { get; set; } = string.Empty;

  [Required, MinLength(1)]
  public string SenderName { get; set; } = string.Empty;

  // Absolute URL of the logo image shown in email headers
  [Required, Url]
  public string LogoUrl { get; set; } = string.Empty;

  [Required, Url]
  public string TelegramUrl { get; set; } = string.Empty;

  [Required, Url]
  public string WhatsAppUrl { get; set; } = string.Empty;

  // Prefix of invoice references, e.g. "SS" -> SS-2026-0801-C
  [Required, MinLength(1)]
  public string InvoicePrefix { get; set; } = "SS";

  // Entity printed on invoices
  [Required]
  public LegalEntityOption LegalEntity { get; set; } = new();
}

public class LegalEntityOption
{
  [Required, MinLength(1)]
  public string Name { get; set; } = string.Empty;

  // Registration / tax identifier, printed verbatim (e.g. "UEN 000000000X")
  [Required]
  public string RegistrationNumber { get; set; } = string.Empty;

  [Required]
  public List<string> AddressLines { get; set; } = [];
}
