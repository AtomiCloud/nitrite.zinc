using System.Net;

namespace App.StartUp.Options;

// ZINC-N03: the notification transport follows the same coordinate rule as the
// recipient policy. Outside a serving landscape every SMTP destination must be a
// loopback catcher (local Mailpit); only a serving landscape may reach a real relay.
public static class SmtpTransportPolicy
{
  public static bool IsLoopbackHost(string? host) =>
    !string.IsNullOrWhiteSpace(host)
    && (
      host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
      || (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip))
    );

  public static string? Violation(string mailbox, SmtpOption smtp, string landscape) =>
    LandscapePolicy.IsServing(landscape) || IsLoopbackHost(smtp.Host)
      ? null
      : $"Smtp:{mailbox}:Host must be a loopback catcher outside a serving landscape ('{landscape}')";

  public static string? Violation(Dictionary<string, SmtpOption> all, string landscape) =>
    all.Select(kv => Violation(kv.Key, kv.Value, landscape)).FirstOrDefault(v => v is not null);
}
