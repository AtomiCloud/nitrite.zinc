using System.Text.RegularExpressions;
using App.Modules.Payments.Airwallex;

namespace App.Modules.Pii;

// What a non-owner sees of a refund's stored failure text. New rows already
// hold only "HTTP <status>[, <known code>]" (the provider's message is never
// kept), but older rows may hold a message after the code, so the stored text
// is parsed back to a fixed shape: status + a code WE know, nothing else.
public static partial class RefundDiagnostic
{
  public const string Hidden = "Refund creation failed (details hidden)";

  private const string Unreachable = "Airwallex could not be reached (network error or timeout)";
  private const string SeeLogs = "Airwallex refund creation failed (see API logs)";
  // AirwallexRefundGateway: a sub-cent or non-positive amount, refused before anything was sent (fixed text)
  public const string NotWholeCents = "Refund amount is not in whole cents (not sent)";

  [GeneratedRegex(@"^Airwallex rejected the refund \(HTTP ([1-5][0-9]{2})(?:, ([a-z_]{1,64}))?\)")]
  private static partial Regex Rejected();

  public static string? Safe(string? stored)
  {
    if (string.IsNullOrEmpty(stored))
      return stored;
    if (stored is Unreachable or SeeLogs or NotWholeCents)
      return stored;
    var m = Rejected().Match(stored);
    if (!m.Success)
      return Hidden;
    var status = m.Groups[1].Value;
    var code = m.Groups[2].Success ? m.Groups[2].Value : null;
    var known = code != null && (code == "other" || AirWallexClient.IsKnownCode(code));
    return known
      ? $"Airwallex rejected the refund (HTTP {status}, {code})"
      : $"Airwallex rejected the refund (HTTP {status})";
  }
}
