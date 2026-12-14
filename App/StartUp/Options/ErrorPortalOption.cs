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

  // https only; plain http is accepted only in the local landscape. No path,
  // query or fragment (clients classify by the seven /docs/... path segments).
  public static bool IsValidOrigin(string? url, string landscape)
  {
    if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var u))
      return false;
    var schemeOk =
      u.Scheme == Uri.UriSchemeHttps
      || (u.Scheme == Uri.UriSchemeHttp && landscape.Equals("local", StringComparison.OrdinalIgnoreCase));
    return schemeOk
      && u.AbsolutePath == "/"
      && string.IsNullOrEmpty(u.Query)
      && string.IsNullOrEmpty(u.Fragment)
      && string.IsNullOrEmpty(u.UserInfo)
      && !url.EndsWith("/#", StringComparison.Ordinal)
      && !url.Contains('?')
      && !url.Contains('#');
  }
}
