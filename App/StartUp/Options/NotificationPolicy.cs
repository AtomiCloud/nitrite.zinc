namespace App.StartUp.Options;

public static class NotificationPolicy
{
  // null when the binding is allowed for this coordinate
  public static string? Violation(NotificationOption n, string landscape)
  {
    if (n.AllowAnyRecipient && !LandscapePolicy.IsServing(landscape))
      return $"Notification:AllowAnyRecipient is only valid in a serving landscape ('{landscape}' is not)";
    if (
      n.Enabled
      && !LandscapePolicy.IsServing(landscape)
      && n.AllowedRecipients.Length == 0
      && n.AllowedRecipientDomains.Length == 0
    )
      return $"Notification:Enabled in non-serving landscape '{landscape}' needs an AllowedRecipients/AllowedRecipientDomains allowlist";
    return null;
  }
}
