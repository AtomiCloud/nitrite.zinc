using App.StartUp.Options;

namespace App.StartUp.Email;

// The email footer lists WhatsApp / Telegram / support-email contacts, but those Brand
// settings ship as placeholders (e.g. wa.me/0000000000, support@snatcherseal.example)
// until the owner supplies real ones. A placeholder must never reach a customer, so the
// templates only show a channel when its flag here is true; with none, the footer falls
// back to a plain "Visit <brand>" button.
public static class BrandEmailContacts
{
  public static bool IsReal(string? value) =>
    !string.IsNullOrWhiteSpace(value)
    && !value.Contains(".example", StringComparison.OrdinalIgnoreCase)
    && !value.Contains("0000000000", StringComparison.Ordinal);

  public static bool HasAny(BrandOptions o) =>
    IsReal(o.WhatsAppUrl) || IsReal(o.TelegramUrl) || IsReal(o.SupportEmail);
}
