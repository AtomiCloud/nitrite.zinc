using System.Net;
using System.Net.Mail;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace App.StartUp.Options;

// ZINC-N03: the notification transport follows a coordinate rule. Outside a relay landscape every SMTP
// destination must be a loopback catcher (local Mailpit); only a relay landscape may reach a real relay.
// SES is a real relay by definition (no loopback form), so it is relay-landscape-only too.
// The relay landscapes come from App:SmtpRelayLandscapes (default: raichu only). They gate EMAIL TRANSPORT
// ONLY: money and recipient fences stay on LandscapePolicy.Serving and are never widened by this key.
public static class SmtpTransportPolicy
{
  public static readonly string[] DefaultRelayLandscapes = ["raichu"];

  public const string RelayLandscapePattern = "^[a-z][a-z0-9-]+\\z";

  // the effective set: the configured list, or the built-in default when unset/empty
  public static IReadOnlyList<string> RelayLandscapes(string[]? configured) =>
    configured is { Length: > 0 } ? configured : DefaultRelayLandscapes;

  public static bool IsRelayLandscape(string landscape, string[]? configured = null) =>
    RelayLandscapes(configured).Contains(landscape, StringComparer.OrdinalIgnoreCase);

  // null when valid. Every entry must be a lowercase landscape slug; fails closed (startup) otherwise.
  public static string? RelayLandscapesShape(string[]? configured) =>
    configured is null
      ? null
      : configured.All(x => x is not null && Regex.IsMatch(x, RelayLandscapePattern))
        ? null
        : $"App:SmtpRelayLandscapes entries must be lowercase landscape names matching {RelayLandscapePattern}";

  // The raw configuration shape of App:SmtpRelayLandscapes: the binder silently drops null/blank list items
  // and binds a scalar or a non-indexed mapping to nothing/something unexpected (falling back to the default),
  // so the raw section is checked too. Unset (no value, no children) is valid.
  public static string? RelayLandscapesRawShape(IConfigurationSection section)
  {
    // an empty value (a bare or quoted-empty YAML scalar, or an empty env var) is "unset": the narrow default
    if (!string.IsNullOrEmpty(section.Value))
      return "App:SmtpRelayLandscapes must be a list, not a single value (use App:SmtpRelayLandscapes:0)";
    var children = section.GetChildren().ToArray();
    if (children.Any(c => !int.TryParse(c.Key, out var i) || i < 0 || c.GetChildren().Any()))
      return "App:SmtpRelayLandscapes must be a list of plain entries (indexed 0, 1, ...)";
    return RelayLandscapesShape(children.Select(c => c.Value).ToArray());
  }

  public static bool IsLoopbackHost(string? host) =>
    !string.IsNullOrWhiteSpace(host)
    && (
      host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
      || (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip))
    );

  public const string RegionPattern = "^[a-z]{2}(-[a-z]+)+-[0-9]+$";

  private static bool IsAddress(string? v) =>
    !string.IsNullOrWhiteSpace(v)
    && MailAddress.TryCreate(v, out var a)
    && string.Equals(a.Address, v, StringComparison.Ordinal);

  // Explicit per-mailbox validation (DataAnnotations never reach dictionary values, and Host/Username/
  // Password/Region are transport-specific, so the rules live here and run at startup through
  // SmtpOptionsValidator). Returns the first problem, never a value.
  public static string? Shape(string mailbox, SmtpOption smtp)
  {
    if (!SmtpTransports.All.Contains(smtp.Transport, StringComparer.Ordinal))
      return $"Smtp:{mailbox}:Transport must be one of {string.Join(", ", SmtpTransports.All)}";
    if (!IsAddress(smtp.FromEmail))
      return $"Smtp:{mailbox}:FromEmail must be a valid email address";
    if (string.IsNullOrWhiteSpace(smtp.FromName))
      return $"Smtp:{mailbox}:FromName is required";
    if (smtp.IsSes)
      return string.IsNullOrWhiteSpace(smtp.Region)
        ? $"Smtp:{mailbox}:Region is required when Transport is Ses"
        : !Regex.IsMatch(smtp.Region, RegionPattern)
          ? $"Smtp:{mailbox}:Region must look like an AWS region (e.g. ap-southeast-1)"
          : null;
    if (string.IsNullOrWhiteSpace(smtp.Host))
      return $"Smtp:{mailbox}:Host is required when Transport is Smtp";
    if (smtp.Port is < 1 or > 65535)
      return $"Smtp:{mailbox}:Port must be between 1 and 65535 when Transport is Smtp";
    if (string.IsNullOrWhiteSpace(smtp.Username))
      return $"Smtp:{mailbox}:Username is required when Transport is Smtp";
    if (string.IsNullOrWhiteSpace(smtp.Password))
      return $"Smtp:{mailbox}:Password is required when Transport is Smtp";
    return null;
  }

  public static string? Violation(string mailbox, SmtpOption smtp, string landscape, string[]? relayLandscapes = null)
  {
    var relay = IsRelayLandscape(landscape, relayLandscapes);
    if (smtp.IsSes)
      return relay
        ? null
        : $"Smtp:{mailbox}:Transport Ses is only allowed in a relay landscape ('{landscape}', see App:SmtpRelayLandscapes)";
    return relay || IsLoopbackHost(smtp.Host)
      ? null
      : $"Smtp:{mailbox}:Host must be a loopback catcher outside a relay landscape ('{landscape}', see App:SmtpRelayLandscapes)";
  }

  public static string? Violation(
    Dictionary<string, SmtpOption> all,
    string landscape,
    string[]? relayLandscapes = null
  ) => all.Select(kv => Violation(kv.Key, kv.Value, landscape, relayLandscapes)).FirstOrDefault(v => v is not null);

  public static string? Shape(Dictionary<string, SmtpOption> all) =>
    all.Select(kv => Shape(kv.Key, kv.Value)).FirstOrDefault(v => v is not null);
}
