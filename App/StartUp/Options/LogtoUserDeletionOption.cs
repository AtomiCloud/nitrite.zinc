using App.Utility;

namespace App.StartUp.Options;

// Deleting an erased user's Logto account (Management API, machine-to-machine client_credentials).
// Disabled by default: the deletion jobs are still queued while it is off and are carried out once
// it is turned on. Env: ATOMI_LogtoUserDeletion__Enabled / __Endpoint / __ManagementResource /
// __ClientId / __ClientSecret
public class LogtoUserDeletionOption
{
  public const string Key = "LogtoUserDeletion";

  public bool Enabled { get; set; } = false;

  // Logto base URL reachable from zinc (surrounding whitespace and a trailing slash are ignored), e.g. http://lithium.nitrite.svc
  public string Endpoint { get; set; } = string.Empty;

  // the Management API resource indicator (the `resource` of the token request)
  public string ManagementResource { get; set; } = "https://default.logto.app/api";

  public string ClientId { get; set; } = string.Empty;

  public string ClientSecret { get; set; } = string.Empty;

  // the ONE normalised form every caller uses: surrounding whitespace and trailing slashes removed
  public string BaseUrl() => this.Endpoint.Trim().TrimEnd('/');

  public const string InvalidMessage =
    "LogtoUserDeletion: when Enabled, Endpoint (an absolute http(s) URL), ManagementResource, ClientId and ClientSecret must all be set";

  // the options are only checked when the feature is on
  public static bool IsValid(LogtoUserDeletionOption o) =>
    !o.Enabled
    || (
      !string.IsNullOrWhiteSpace(o.ClientId)
      && !string.IsNullOrWhiteSpace(o.ClientSecret)
      && !string.IsNullOrWhiteSpace(o.ManagementResource)
      && !o.BaseUrl().Any(char.IsWhiteSpace)
      && Uri.TryCreate(o.BaseUrl(), UriKind.Absolute, out var u)
      && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)
      && string.IsNullOrEmpty(u.Query)
      && string.IsNullOrEmpty(u.Fragment)
    );

}

public static class LogtoUserDeletionOptionExtensions
{
  // ONE definition shared by startup and the tests; invalid + Enabled fails fast at startup
  public static IServiceCollection RegisterLogtoUserDeletionOption(this IServiceCollection services)
  {
    services
      .RegisterOption<LogtoUserDeletionOption>(LogtoUserDeletionOption.Key)
      .Validate(LogtoUserDeletionOption.IsValid, LogtoUserDeletionOption.InvalidMessage);
    return services;
  }
}
