using System.Net;
using System.Net.Mail;
using App.StartUp.Options;
using App.Utility;
using CSharp_Result;

namespace App.StartUp.Smtp;

public class NativeSmtpClient(
  SmtpOption config,
  string mailbox,
  ILogger<NativeSmtpClient> logger)
  : ISmtpClient
{
  public string Mailbox { get; } = mailbox;
  public async Task<Result<DeliveryOutcome>> SendAsync(SmtpEmailMessage email, CancellationToken cancellationToken = default)
  {
    try
    {
      using var client = new SmtpClient(config.Host, config.Port);
      client.EnableSsl = config.EnableSsl;
      client.UseDefaultCredentials = config.UseDefaultCredentials;
      client.Credentials = new NetworkCredential(config.Username, config.Password);
      client.Timeout = config.Timeout;

      var fromEmail = !string.IsNullOrWhiteSpace(email.FromEmail) ? email.FromEmail : config.FromEmail;
      var fromName = !string.IsNullOrWhiteSpace(email.FromName) ? email.FromName : config.FromName;

      using var message = new MailMessage();
      message.From = new MailAddress(fromEmail, fromName);
      message.Subject = email.Subject;
      message.Body = email.Body;
      message.IsBodyHtml = email.IsHtml;

      message.To.Add(email.To);
      
      logger.LogInformation("Sending email via {Mailbox}", this.Mailbox);
      await client.SendMailAsync(message, cancellationToken);
      logger.LogInformation("Email sent successfully via {Mailbox}", this.Mailbox);
      
      return DeliveryOutcome.Delivered;
    }
    catch (Exception ex)
    {
      // never log or rethrow the raw exception: its message echoes the recipient address
      var safe = EmailSendException.From(ex);
      logger.LogError("Failed to send email via {Mailbox}: {ErrorType} {StatusCode}", this.Mailbox, safe.ErrorType, safe.StatusCode);
      throw safe;
    }
  }
}
