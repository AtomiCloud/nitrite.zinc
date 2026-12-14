using App.StartUp.Smtp;
using CSharp_Result;

namespace App.Modules.Announcements;

// Counts each send by its explicit outcome: a suppressed (policy-withheld)
// email is never reported as sent (ZINC-R3-01).
public sealed class BroadcastTally
{
  public int Sent { get; private set; }

  public int Suppressed { get; private set; }

  public List<string> Failed { get; } = [];

  public void Record(string userId, Result<DeliveryOutcome> result)
  {
    if (!result.IsSuccess())
    {
      this.Failed.Add(userId);
      return;
    }
    if (result.SuccessOrDefault() == DeliveryOutcome.Suppressed)
      this.Suppressed++;
    else
      this.Sent++;
  }
}
