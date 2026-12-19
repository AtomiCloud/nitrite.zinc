using System.ComponentModel.DataAnnotations;

namespace App.StartUp.Options;

public static class SmtpTransports
{
  public const string Smtp = "Smtp";
  public const string Ses = "Ses";

  public static readonly string[] All = [Smtp, Ses];
}

public class SmtpOption
{
  public const string Key = "Smtp";

  // Exactly "Smtp" (default, the classic relay) or "Ses" (AWS SES v2 through the default AWS credential
  // chain; no static keys). Host/Port/Username/Password are only read and required for "Smtp".
  public string Transport { get; set; } = SmtpTransports.Smtp;

  // Ses only: AWS region of the SES identity, e.g. ap-southeast-1
  public string? Region { get; set; }

  // Ses only: optional SES configuration set applied to every send
  public string? ConfigurationSetName { get; set; }

  // Ses only, optional (unset/empty = today's request, nothing added): ARN of the SES identity to send
  // through when it is owned by ANOTHER AWS account (delegated sending); sent as FromEmailAddressIdentityArn.
  // arn:<partition>:ses:<region>:<12-digit account>:identity/<identity>, in the SAME region as Region
  // (SmtpTransportPolicy.Shape fails closed otherwise)
  public string? FromEmailAddressIdentityArn { get; set; }

  // Smtp only (the Ses transport ignores Host/Username/Password; SmtpTransportPolicy enforces the
  // requirement per transport, so these are not [Required] here)
  public string Host { get; set; } = string.Empty;

  // Smtp only (range-checked by SmtpTransportPolicy for Transport Smtp; the Ses transport ignores it)
  public int Port { get; set; } = 587;

  public string Username { get; set; } = string.Empty;

  public string Password { get; set; } = string.Empty;

  [Required, EmailAddress]
  public string FromEmail { get; set; } = string.Empty;

  [Required]
  public string FromName { get; set; } = string.Empty;

  public bool EnableSsl { get; set; } = true;

  public bool UseDefaultCredentials { get; set; } = false;

  public int Timeout { get; set; } = 30000;

  // derived: keep it out of the generated config schema
  [System.Text.Json.Serialization.JsonIgnore]
  public bool IsSes => string.Equals(this.Transport, SmtpTransports.Ses, StringComparison.Ordinal);
}
