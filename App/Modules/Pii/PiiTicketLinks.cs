using App.Modules.Common;
using App.StartUp.Registry;
using CSharp_Result;
using Domain.Pii;

namespace App.Modules.Pii;

// Ticket links handed out by the audited doors. A link never outlives the
// grant it was issued under: it is signed for the WHOLE seconds still left
// before `expiresAtUtc` (rounded DOWN, never past it, never more than the
// reveal window), and an expired or nearly expired grant gets no link at all.
// A signing fault is a failed Result, never a throw: the grant (already
// audited) stays valid and the caller simply returns no link.
public interface IPiiTicketLinks
{
  Task<Result<string>> Short(string key, DateTime expiresAtUtc);
}

public class PiiTicketLinks(IFileRepository file, TimeProvider clock) : IPiiTicketLinks
{
  public async Task<Result<string>> Short(string key, DateTime expiresAtUtc)
  {
    var left = (expiresAtUtc - clock.GetUtcNow().UtcDateTime).TotalSeconds;
    var seconds = (int)Math.Floor(Math.Min(left, PiiRevealPolicy.RevealTtl.TotalSeconds));
    if (seconds < 1)
      return new InvalidOperationException("the grant has expired; no ticket link is signed");
    try
    {
      return await file.SignedLink(BlockStorages.Main, key, seconds);
    }
    catch (Exception e)
    {
      return e;
    }
  }
}
