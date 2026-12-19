using App.StartUp.Options;

namespace App.StartUp.Email;

// The email footer lists WhatsApp / Telegram / support-email contacts, but those Brand
// settings ship as placeholders (e.g. wa.me/0000000000, support@snatcherseal.example)
// until the owner supplies real ones. A placeholder must never reach a customer, so the
// templates only show a channel when its flag here is true; with none, the footer falls
// back to a plain "Visit <brand>" button.
public static class BrandEmailContacts
{
  // Defaults shipped in App/Config/settings.yaml and infra/api_chart/app/settings.yaml that look
  // like real values but are TODO placeholders (matched exactly, ignoring case and a trailing slash).
  private static readonly string[] ShippedPlaceholders = ["https://t.me/snatcherseal"];

  public static bool IsReal(string? value) =>
    !string.IsNullOrWhiteSpace(value)
    && !value.Contains(".example", StringComparison.OrdinalIgnoreCase)
    && !value.Contains("0000000000", StringComparison.Ordinal)
    && !ShippedPlaceholders.Contains(value.Trim().TrimEnd('/'), StringComparer.OrdinalIgnoreCase);

  public static bool HasAny(BrandOptions o) =>
    IsReal(o.WhatsAppUrl) || IsReal(o.TelegramUrl) || IsReal(o.SupportEmail);
}
