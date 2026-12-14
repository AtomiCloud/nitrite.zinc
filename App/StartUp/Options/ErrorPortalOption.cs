using System.ComponentModel.DataAnnotations;

namespace App.StartUp.Options;

// diene-corpus concepts/errors-and-problems.md §3: one validated public origin,
// no base default; the service fails at start when it is missing or invalid.
public class ErrorPortalOption
{
  public const string Key = "ErrorPortal";

  // the portal's public origin, e.g. https://errors.atomi.cloud
  [Required, MinLength(1)]
  public string Url { get; set; } = string.Empty;

  [Required]
  public bool EnableExceptionResponse { get; set; } = false;

  // landscapes that run as local workloads: plain http is allowed only here
  public static readonly string[] LocalLandscapes = LandscapePolicy.Local;

  // https only (http in a local landscape); an origin and nothing else: the
  // original text must already BE the canonical origin (+ optional one "/"), so
  // no normalised path, dot-segment, query, fragment or userinfo can slip through
  public static bool IsValidOrigin(string? url, string landscape) =>
    Canonical(url, landscape) is not null;

  // the one canonical origin used to build every Problem address
  public static string? Canonical(string? url, string landscape)
  {
    if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var u))
      return null;
    var local = LocalLandscapes.Contains(landscape, StringComparer.OrdinalIgnoreCase);
    var schemeOk = u.Scheme == Uri.UriSchemeHttps || (u.Scheme == Uri.UriSchemeHttp && local);
    var origin = u.GetLeftPart(UriPartial.Authority);
    var exact =
      string.Equals(url.TrimEnd('/'), origin, StringComparison.OrdinalIgnoreCase)
      && url.Length - url.TrimEnd('/').Length <= 1;
    return schemeOk && exact && u.UserInfo.Length == 0 ? origin : null;
  }
}
