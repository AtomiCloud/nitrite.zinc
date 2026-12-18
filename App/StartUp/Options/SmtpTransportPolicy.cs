using System.Net;

namespace App.StartUp.Options;

// ZINC-N03: the notification transport follows the same coordinate rule as the
// recipient policy. Outside a serving landscape every SMTP destination must be a
// loopback catcher (local Mailpit); only a serving landscape may reach a real relay.
// SES is a real relay by definition (no loopback form), so it is serving-only too.
public static class SmtpTransportPolicy
{
  public static bool IsLoopbackHost(string? host) =>
    !string.IsNullOrWhiteSpace(host)
    && (
      host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
      || (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip))
    );

  // Per-transport required fields (DataAnnotations do not reach dictionary values, and Host/
  // Username/Password are optional for Ses, so the requirement lives here)
  public static string? Shape(string mailbox, SmtpOption smtp)
  {
    if (!SmtpTransports.All.Contains(smtp.Transport, StringComparer.OrdinalIgnoreCase))
      return $"Smtp:{mailbox}:Transport must be one of {string.Join(", ", SmtpTransports.All)}";
    if (smtp.IsSes)
      return string.IsNullOrWhiteSpace(smtp.Region)
        ? $"Smtp:{mailbox}:Region is required when Transport is Ses"
        : null;
    if (string.IsNullOrWhiteSpace(smtp.Host))
      return $"Smtp:{mailbox}:Host is required when Transport is Smtp";
    if (string.IsNullOrWhiteSpace(smtp.Username))
      return $"Smtp:{mailbox}:Username is required when Transport is Smtp";
    if (string.IsNullOrWhiteSpace(smtp.Password))
      return $"Smtp:{mailbox}:Password is required when Transport is Smtp";
    return null;
  }

  public static string? Violation(string mailbox, SmtpOption smtp, string landscape)
  {
    if (smtp.IsSes)
      return LandscapePolicy.IsServing(landscape)
        ? null
        : $"Smtp:{mailbox}:Transport Ses is only allowed in a serving landscape ('{landscape}')";
    return LandscapePolicy.IsServing(landscape) || IsLoopbackHost(smtp.Host)
      ? null
      : $"Smtp:{mailbox}:Host must be a loopback catcher outside a serving landscape ('{landscape}')";
  }

  public static string? Violation(Dictionary<string, SmtpOption> all, string landscape) =>
    all.Select(kv => Violation(kv.Key, kv.Value, landscape)).FirstOrDefault(v => v is not null);

  public static string? Shape(Dictionary<string, SmtpOption> all) =>
    all.Select(kv => Shape(kv.Key, kv.Value)).FirstOrDefault(v => v is not null);
}
