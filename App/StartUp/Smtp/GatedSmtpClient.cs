using App.StartUp.Options;
using CSharp_Result;
using Microsoft.Extensions.Options;

namespace App.StartUp.Smtp;

// Every outbound email passes this gate; a denied send is a logged no-op.
public class GatedSmtpClient(
  ISmtpClient inner,
  IOptionsMonitor<NotificationOption> policy,
  ILogger<GatedSmtpClient> logger
) : ISmtpClient, IDisposable
{
  public string Mailbox => inner.Mailbox;

  public void Dispose() => (inner as IDisposable)?.Dispose();

  public Task<Result<DeliveryOutcome>> SendAsync(
    SmtpEmailMessage email,
    CancellationToken cancellationToken = default
  )
  {
    if (!policy.CurrentValue.Permits(email.To))
    {
      logger.LogWarning(
        "Notification not delivered via {Mailbox}: denied by Notification policy (subject '{Subject}')",
        inner.Mailbox,
        email.Subject
      );
      return Task.FromResult(new Result<DeliveryOutcome>(DeliveryOutcome.Suppressed));
    }
    return inner.SendAsync(email, cancellationToken);
  }
}
