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
  // X-Amz-Date + X-Amz-Expires of a presigned URL, as a UTC instant (null if absent or
  // malformed: such a link is not trusted)
  public static DateTime? ExpiryOf(string url)
  {
    try
    {
      var query = global::System.Web.HttpUtility.ParseQueryString(new Uri(url).Query);
      if (
        !DateTime.TryParseExact(
          query["X-Amz-Date"],
          "yyyyMMdd'T'HHmmss'Z'",
          global::System.Globalization.CultureInfo.InvariantCulture,
          global::System.Globalization.DateTimeStyles.AssumeUniversal | global::System.Globalization.DateTimeStyles.AdjustToUniversal,
          out var signedAt
        )
        || !int.TryParse(query["X-Amz-Expires"], out var lifetime)
      )
        return null;
      return signedAt.AddSeconds(lifetime);
    }
    catch (Exception)
    {
      return null;
    }
  }

  public async Task<Result<string>> Short(string key, DateTime expiresAtUtc)
  {
    var left = (expiresAtUtc - clock.GetUtcNow().UtcDateTime).TotalSeconds;
    var seconds = (int)Math.Floor(Math.Min(left, PiiRevealPolicy.RevealTtl.TotalSeconds));
    if (seconds < 1)
      return new InvalidOperationException("the grant has expired; no ticket link is signed");
    try
    {
      var link = await file.SignedLink(BlockStorages.Main, key, seconds);
      if (link.IsFailure())
        return link;
      // the signer stamps its OWN time and lifetime into the URL: check what it
      // actually signed against the grant deadline, and discard a link that outlives it
      var url = link.SuccessOrDefault()!;
      return ExpiryOf(url) is { } actual && actual <= expiresAtUtc
        ? url
        : new InvalidOperationException("the signed link would outlive the grant; discarded");
    }
    catch (Exception e)
    {
      return e;
    }
  }
}
