namespace App.StartUp.Options;

// ZINC-03: a provider binding is attached only when the EFFECTIVE endpoint
// (the HttpClient:Airwallex client every adapter actually calls, not just the
// Payment option) is the same sandbox/local address. A live endpoint needs an
// explicit Payment:Airwallex:AllowLive owner decision.
public static class AirwallexEndpointPolicy
{
  private const string SandboxHost = "api-demo.airwallex.com";

  // the one fixture transport: the local fake Airwallex server (scripts/fake-airwallex)
  public static readonly string[] FixtureOrigins = ["http://127.0.0.1:9988", "http://localhost:9988"];

  public static bool IsSandboxHost(string? address) =>
    Uri.TryCreate(address, UriKind.Absolute, out var u)
    && u.UserInfo.Length == 0
    && u.Scheme == Uri.UriSchemeHttps
    && u.Host.Equals(SandboxHost, StringComparison.OrdinalIgnoreCase)
    && u.IsDefaultPort;

  public static bool IsFixture(string? address) =>
    Uri.TryCreate(address, UriKind.Absolute, out var u)
    && u.UserInfo.Length == 0
    && FixtureOrigins.Contains(u.GetLeftPart(UriPartial.Authority), StringComparer.OrdinalIgnoreCase);

  public static string? Violation(
    PaymentOption payment,
    Dictionary<string, HttpClientOption> clients,
    string landscape
  )
  {
    var a = payment.Airwallex;
    if (!a.Enabled)
      return null;
    if (!clients.TryGetValue(Registry.HttpClients.Airwallex, out var client))
      return "HttpClient:Airwallex is required when Payment:Airwallex:Enabled";
    if (!SameOrigin(a.BaseAddress, client.BaseAddress))
      return "Payment:Airwallex:BaseAddress must equal HttpClient:Airwallex:BaseAddress (the endpoint adapters call)";
    // unset/empty follows App:Landscape (so a landscape change needs no extra config); an explicit value
    // must still equal it, so a wrong value keeps failing closed
    if (
      !string.IsNullOrEmpty(a.TargetLandscape)
      && !string.Equals(a.TargetLandscape, landscape, StringComparison.OrdinalIgnoreCase)
    )
      return $"Payment:Airwallex:TargetLandscape must equal App:Landscape ('{landscape}') or be left unset: the binding must be target-owned";
    if (a.AllowLive && !LandscapePolicy.IsServing(landscape))
      return $"Payment:Airwallex:AllowLive is only valid in a serving landscape ('{landscape}' is not)";
    switch (a.Binding)
    {
      case "fixture":
        if (!LandscapePolicy.IsLocal(landscape) || !IsFixture(client.BaseAddress))
          return "Payment:Airwallex:Binding 'fixture' needs a local landscape and the fixture origin (http://127.0.0.1:9988)";
        return null;
      case "sandbox":
        return IsSandboxHost(client.BaseAddress)
          ? null
          : "Payment:Airwallex:Binding 'sandbox' needs https://api-demo.airwallex.com on the default port";
      case "live":
        return a.AllowLive && LandscapePolicy.IsServing(landscape)
          ? null
          : "Payment:Airwallex:Binding 'live' needs AllowLive in a serving landscape";
      default:
        return "Payment:Airwallex:Binding must be 'fixture', 'sandbox' or 'live' when Enabled";
    }
  }

  private static bool SameOrigin(string x, string y) =>
    Uri.TryCreate(x, UriKind.Absolute, out var a)
    && Uri.TryCreate(y, UriKind.Absolute, out var b)
    && a.GetLeftPart(UriPartial.Authority).Equals(
      b.GetLeftPart(UriPartial.Authority),
      StringComparison.OrdinalIgnoreCase
    );
}
