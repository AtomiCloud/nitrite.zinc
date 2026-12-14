using App.StartUp.Options;

namespace App.StartUp.Services;

// The ONE place a Problem's `type` address is built (errors-and-problems.md §3):
//   {errorPortal.url}/docs/{landscape}/{platform}/{service}/{module}/{version}/{id}
public static class ProblemTypeUri
{
  // generated identity: a service whose app block names another platform or
  // service has every Problem read as Unknown by clients, so start fails
  public const string Platform = "nitrite";
  public const string Service = "zinc";

  public static string Build(ErrorPortalOption portal, AppOption app, string version, string id) =>
    $"{portal.Url.TrimEnd('/')}/docs/{app.Landscape}/{app.Platform}/{app.Service}/{app.Module}/{version}/{id}";

  public static bool IdentityMatches(AppOption app) =>
    app.Platform == Platform && app.Service == Service;
}
