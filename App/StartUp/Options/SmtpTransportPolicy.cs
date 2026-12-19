using System.Net;
using System.Net.Mail;
using System.Text.RegularExpressions;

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

  public const string RegionPattern = "^[a-z]{2}(-[a-z]+)+-[0-9]+$";

  // arn:<partition>:ses:<region>:<12-digit account>:identity/<domain or address>; group 1 is the partition,
  // group 2 the region. The identity is a domain (labels of 1-63 chars, at most 255 chars in all), or local@domain (RFC 5322 dot-atom local part of at most 64 chars).
  // No @@, empty labels, or leading/trailing/consecutive dots. Non-capturing groups otherwise, so the same pattern is valid in the generated JSON schema (ECMA).
  public const string IdentityArnPattern =
    "^arn:(aws|aws-cn|aws-us-gov|aws-iso|aws-iso-b|aws-iso-e|aws-iso-f):ses:([a-z]{2}(?:-[a-z]+)+-[0-9]+):[0-9]{12}:identity/"
    + "(?:(?=[^@]{1,64}@)[A-Za-z0-9!#$%&'*+=?^_`{|}~/-]+(?:\\.[A-Za-z0-9!#$%&'*+=?^_`{|}~/-]+)*@)?"
    + "(?=[A-Za-z0-9.-]{1,255}$)[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?(?:\\.[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?)*$";

  // the partition a region belongs to (the pairs AWS defines); anything else is the commercial partition
  private static string PartitionOf(string region) =>
    region.StartsWith("cn-", StringComparison.Ordinal) ? "aws-cn"
    : region.StartsWith("us-gov-", StringComparison.Ordinal) ? "aws-us-gov"
    : region.StartsWith("us-isob-", StringComparison.Ordinal) ? "aws-iso-b"
    : region.StartsWith("us-isof-", StringComparison.Ordinal) ? "aws-iso-f"
    : region.StartsWith("us-iso-", StringComparison.Ordinal) ? "aws-iso"
    : region.StartsWith("eu-isoe-", StringComparison.Ordinal) ? "aws-iso-e"
    : "aws";

  private static bool IsAddress(string? v) =>
    !string.IsNullOrWhiteSpace(v)
    && MailAddress.TryCreate(v, out var a)
    && string.Equals(a.Address, v, StringComparison.Ordinal);

  // Delegated sending: unset/empty = nothing to check. Messages never echo the value (it holds an account id).
  private static string? IdentityArnProblem(string mailbox, SmtpOption smtp)
  {
    var arn = smtp.FromEmailAddressIdentityArn;
    if (string.IsNullOrEmpty(arn))
      return null;
    var m = Regex.Match(arn, IdentityArnPattern);
    if (!m.Success || arn.Any(char.IsWhiteSpace))
      return $"Smtp:{mailbox}:FromEmailAddressIdentityArn must look like arn:<partition>:ses:<region>:<12-digit account>:identity/<identity>";
    if (!string.Equals(m.Groups[2].Value, smtp.Region, StringComparison.Ordinal))
      return $"Smtp:{mailbox}:FromEmailAddressIdentityArn region must equal Smtp:{mailbox}:Region";
    return string.Equals(m.Groups[1].Value, PartitionOf(m.Groups[2].Value), StringComparison.Ordinal)
      ? null
      : $"Smtp:{mailbox}:FromEmailAddressIdentityArn partition does not match its region";
  }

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
    if (!smtp.IsSes && !string.IsNullOrEmpty(smtp.FromEmailAddressIdentityArn))
      return $"Smtp:{mailbox}:FromEmailAddressIdentityArn is only valid when Transport is Ses";
    if (smtp.IsSes)
      return string.IsNullOrWhiteSpace(smtp.Region)
        ? $"Smtp:{mailbox}:Region is required when Transport is Ses"
        : !Regex.IsMatch(smtp.Region, RegionPattern)
          ? $"Smtp:{mailbox}:Region must look like an AWS region (e.g. ap-southeast-1)"
          : IdentityArnProblem(mailbox, smtp);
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
