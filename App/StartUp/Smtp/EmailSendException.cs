using System.Net.Mail;
using Amazon.Runtime;

namespace App.StartUp.Smtp;

// The SMTP client echoes the recipient address inside its exception messages (a 550 reply names the
// mailbox), and AWS SES errors can too (e.g. "Email address is not verified: x@y"). Those messages end
// up in logs, so a send failure is reduced to a type and a status code.
public sealed class EmailSendException(string errorType, string? statusCode)
  : Exception($"Email could not be sent ({errorType}{(statusCode == null ? "" : $", status {statusCode}")})")
{
  public string ErrorType { get; } = errorType;

  public string? StatusCode { get; } = statusCode;

  public static EmailSendException From(Exception ex)
  {
    // AWS: the service error code (a fixed identifier like MessageRejected) or HTTP status, never the message
    var aws = ex as AmazonServiceException ?? ex.InnerException as AmazonServiceException;
    if (aws != null)
      return new EmailSendException(aws.GetType().Name, aws.ErrorCode ?? aws.StatusCode.ToString());
    var smtp = ex as SmtpException ?? ex.InnerException as SmtpException;
    return new EmailSendException(ex.GetType().Name, smtp?.StatusCode.ToString());
  }
}
