using System.Text;
using Amazon;
using Amazon.Runtime;
using Amazon.SimpleEmailV2;
using Amazon.SimpleEmailV2.Model;
using App.StartUp.Options;
using CSharp_Result;

namespace App.StartUp.Smtp;

// Sends through AWS SES v2 with the DEFAULT AWS credential chain (EKS Pod Identity / IRSA / env /
// profile): no static keys. Same failure rule as NativeSmtpClient: a failure is reduced to a type and
// status code, since SES error messages can echo the recipient address.
public class SesEmailClient(
  SmtpOption config,
  string mailbox,
  ILogger<SesEmailClient> logger,
  Func<SendEmailRequest, CancellationToken, Task>? send = null
) : ISmtpClient
{
  // built on first send so a missing credential chain surfaces as a (safe) send failure, not at
  // startup; the SDK refreshes expiring Pod Identity credentials itself. PublicationOnly: a transient
  // credential failure must not stick.
  private readonly Lazy<Func<SendEmailRequest, CancellationToken, Task>> sender = new(
    () =>
      send
      ?? new AmazonSimpleEmailServiceV2Client(
        FallbackCredentialsFactory.GetCredentials(),
        RegionEndpoint.GetBySystemName(config.Region)
      ).SendEmailAsync,
    LazyThreadSafetyMode.PublicationOnly
  );

  public string Mailbox { get; } = mailbox;

  // RFC 2047-safe "Name <addr>": a plain-ASCII name is sent as a quoted-string (quote/backslash
  // escaped, CR/LF dropped); anything else becomes a UTF-8 base64 encoded-word. Either way the name
  // can never inject header syntax.
  public static string FormatFrom(string fromEmail, string? fromName)
  {
    var address = fromEmail.Trim();
    if (string.IsNullOrWhiteSpace(fromName))
      return address;
    var name = fromName.Replace("\r", "").Replace("\n", "").Trim();
    if (name.Length == 0)
      return address;
    var needsEncoding = name.Any(c => c < 0x20 || c > 0x7E);
    var display = needsEncoding
      ? $"=?UTF-8?B?{Convert.ToBase64String(Encoding.UTF8.GetBytes(name))}?="
      : $"\"{name.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"";
    return $"{display} <{address}>";
  }

  public SendEmailRequest Build(SmtpEmailMessage email)
  {
    var fromEmail = !string.IsNullOrWhiteSpace(email.FromEmail) ? email.FromEmail : config.FromEmail;
    var fromName = !string.IsNullOrWhiteSpace(email.FromName) ? email.FromName : config.FromName;
    var content = new Content { Charset = "UTF-8", Data = email.Body };
    var body = email.IsHtml ? new Body { Html = content } : new Body { Text = content };
    var request = new SendEmailRequest
    {
      FromEmailAddress = FormatFrom(fromEmail, fromName),
      Destination = new Destination { ToAddresses = [email.To] },
      Content = new EmailContent
      {
        Simple = new Message
        {
          Subject = new Content { Charset = "UTF-8", Data = email.Subject },
          Body = body,
        },
      },
    };
    if (!string.IsNullOrWhiteSpace(config.ConfigurationSetName))
      request.ConfigurationSetName = config.ConfigurationSetName;
    return request;
  }

  public async Task<Result<DeliveryOutcome>> SendAsync(
    SmtpEmailMessage email,
    CancellationToken cancellationToken = default
  )
  {
    try
    {
      var request = this.Build(email);
      logger.LogInformation("Sending email via {Mailbox} (SES)", this.Mailbox);
      await this.sender.Value(request, cancellationToken);
      logger.LogInformation("Email sent successfully via {Mailbox} (SES)", this.Mailbox);
      return DeliveryOutcome.Delivered;
    }
    catch (Exception ex)
    {
      // never log or rethrow the raw exception: its message can echo the recipient address
      var safe = EmailSendException.From(ex);
      logger.LogError(
        "Failed to send email via {Mailbox} (SES): {ErrorType} {StatusCode}",
        this.Mailbox,
        safe.ErrorType,
        safe.StatusCode
      );
      throw safe;
    }
  }
}
