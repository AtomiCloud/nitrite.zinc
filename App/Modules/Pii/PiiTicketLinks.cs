using App.Modules.Common;
using App.StartUp.Registry;
using CSharp_Result;
using Domain.Pii;

namespace App.Modules.Pii;

// Ticket links handed out by the audited doors. Signed to live no longer than
// the reveal itself (PiiRevealPolicy.RevealTtl), so a link cannot outlive the
// moment the audit row describes. Owners and the machine caller keep the
// normal one-hour links.
public interface IPiiTicketLinks
{
  Task<Result<string>> Short(string key, DateTime expiresAtUtc);
}

public class PiiTicketLinks(IFileRepository file, TimeProvider clock) : IPiiTicketLinks
{
  public Task<Result<string>> Short(string key, DateTime expiresAtUtc)
  {
    var left = (int)Math.Ceiling((expiresAtUtc - clock.GetUtcNow().UtcDateTime).TotalSeconds);
    var seconds = Math.Clamp(left, 1, (int)PiiRevealPolicy.RevealTtl.TotalSeconds);
    return file.SignedLink(BlockStorages.Main, key, seconds);
  }
}
