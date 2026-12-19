using System.Text;
using Amazon;
using Amazon.SimpleEmailV2;
using Amazon.SimpleEmailV2.Model;
using App.StartUp.Options;
using CSharp_Result;

namespace App.StartUp.Smtp;

// What a mailbox sends through, plus the SDK client it owns (disposed with the mailbox)
public sealed record SesSender(Func<SendEmailRequest, CancellationToken, Task> Send, IDisposable? Owner = null);

// Sends through AWS SES v2 with the DEFAULT AWS credential chain (EKS Pod Identity / IRSA / env /
// profile): no static keys. Same failure rule as NativeSmtpClient: a failure is reduced to a type and
// status code, since SES error messages can echo the recipient address.
public class SesEmailClient(
  SmtpOption config,
  string mailbox,
  ILogger<SesEmailClient> logger,
  Func<SendEmailRequest, CancellationToken, Task>? send = null,
  Func<SesSender>? create = null
) : ISmtpClient, IDisposable
{
  // RFC 2047 section 2: an encoded-word is at most 75 characters. "=?UTF-8?B?" + "?=" is 12, leaving
  // 63 base64 characters = 15 whole 3-byte groups = 45 UTF-8 bytes of payload per word.
  private const int MaxEncodedWordPayloadBytes = 45;

  private readonly object gate = new();
  private volatile SesSender? sender;
  private bool disposed;

  public string Mailbox { get; } = mailbox;

  // the SDK client resolves credentials through the default chain (Pod Identity container
  // credentials, IRSA, env, profile) and refreshes expiring ones itself
  private readonly Func<SesSender> factory =
    create
    ?? (
      send != null
        ? () => new SesSender(send)
        : () =>
        {
          var client = new AmazonSimpleEmailServiceV2Client(RegionEndpoint.GetBySystemName(config.Region));
          return new SesSender((request, ct) => client.SendEmailAsync(request, ct), client);
        }
    );

  // Built on first send (a missing credential chain then surfaces as a safe send failure, not at
  // startup) under a lock, so concurrent first sends share exactly ONE SDK client. A failed build
  // caches nothing, so the next send retries.
  private SesSender Sender()
  {
    if (this.sender is { } ready)
      return ready;
    lock (this.gate)
    {
      ObjectDisposedException.ThrowIf(this.disposed, this);
      return this.sender ??= this.factory();
    }
  }

  public void Dispose()
  {
    lock (this.gate)
    {
      this.disposed = true;
      this.sender?.Owner?.Dispose();
      this.sender = null;
    }
  }

  // RFC 2047-safe "Name <addr>": a plain-ASCII name is sent as a quoted-string (quote/backslash
  // escaped, CR/LF dropped); anything else becomes UTF-8 base64 encoded-words (see EncodeWords). Either
  // way the name can never inject header syntax.
  public static string FormatFrom(string fromEmail, string? fromName)
  {
    var address = fromEmail.Trim();
    if (string.IsNullOrWhiteSpace(fromName))
      return address;
    var name = fromName.Replace("\r", "").Replace("\n", "").Trim();
    if (name.Length == 0)
      return address;
    var needsEncoding = name.Any(c => c < 0x20 || c > 0x7E);
    var display = needsEncoding ? EncodeWords(name) : $"\"{name.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"";
    return $"{display} <{address}>";
  }

  // Splits at Unicode scalar boundaries (never inside a multi-byte character or surrogate pair) so every
  // encoded-word is at most 75 characters; adjacent words are separated by a space (ignored by decoders).
  public static string EncodeWords(string text)
  {
    var words = new List<string>();
    var chunk = new List<byte>(MaxEncodedWordPayloadBytes);
    Span<byte> buffer = stackalloc byte[4];
    foreach (var rune in text.EnumerateRunes())
    {
      var length = rune.EncodeToUtf8(buffer);
      if (chunk.Count + length > MaxEncodedWordPayloadBytes)
      {
        words.Add(Word(chunk));
        chunk.Clear();
      }
      chunk.AddRange(buffer[..length].ToArray());
    }
    if (chunk.Count > 0)
      words.Add(Word(chunk));
    return string.Join(" ", words);
  }

  private static string Word(List<byte> payload) => $"=?UTF-8?B?{Convert.ToBase64String(payload.ToArray())}?=";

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
    if (!string.IsNullOrEmpty(config.FromEmailAddressIdentityArn))
      request.FromEmailAddressIdentityArn = config.FromEmailAddressIdentityArn;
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
      await this.Sender().Send(request, cancellationToken);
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
