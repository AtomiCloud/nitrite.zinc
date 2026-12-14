namespace App.StartUp.Options;

// ZINC-N03 (environments §0.7 C5/C7): outbound notification effects are
// default-deny. A fork delivers nothing until an operator attaches a target
// binding: enable delivery AND say who may receive (recipient or domain
// allowlist, or the explicit AllowAnyRecipient for a real serving target).
public class NotificationOption
{
  public const string Key = "Notification";

  public bool Enabled { get; set; } = false;

  // explicit serving-target decision; never set in a fork or preview profile
  public bool AllowAnyRecipient { get; set; } = false;

  public string[] AllowedRecipients { get; set; } = [];

  public string[] AllowedRecipientDomains { get; set; } = [];

  public bool Permits(string recipient)
  {
    if (!this.Enabled)
      return false;
    if (this.AllowAnyRecipient)
      return true;
    var address = recipient.Trim();
    if (this.AllowedRecipients.Contains(address, StringComparer.OrdinalIgnoreCase))
      return true;
    var at = address.LastIndexOf('@');
    return at > 0
      && this.AllowedRecipientDomains.Contains(address[(at + 1)..], StringComparer.OrdinalIgnoreCase);
  }
}
