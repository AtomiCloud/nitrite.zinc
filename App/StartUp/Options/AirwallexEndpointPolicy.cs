namespace App.StartUp.Options;

// ZINC-03: a provider binding is attached only when the EFFECTIVE endpoint
// (the HttpClient:Airwallex client every adapter actually calls, not just the
// Payment option) is the same sandbox/local address. A live endpoint needs an
// explicit Payment:Airwallex:AllowLive owner decision.
public static class AirwallexEndpointPolicy
{
  private const string SandboxHost = "api-demo.airwallex.com";

  // the real sandbox over https, or a loopback fixture (local landscapes only)
  public static bool IsSandbox(string? address, string landscape)
  {
    if (!Uri.TryCreate(address, UriKind.Absolute, out var u) || u.UserInfo.Length > 0)
      return false;
    if (u.Scheme == Uri.UriSchemeHttps && u.Host.Equals(SandboxHost, StringComparison.OrdinalIgnoreCase) && u.IsDefaultPort)
      return true;
    return LandscapePolicy.IsLocal(landscape) && u.IsLoopback;
  }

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
    if (a.AllowLive && !LandscapePolicy.IsServing(landscape))
      return $"Payment:Airwallex:AllowLive is only valid in a serving landscape ('{landscape}' is not)";
    if (!a.AllowLive && !IsSandbox(client.BaseAddress, landscape))
      return "Airwallex endpoint must be the https sandbox (or a loopback fixture in a local landscape) unless a serving landscape sets Payment:Airwallex:AllowLive";
    return null;
  }

  private static bool SameOrigin(string x, string y) =>
    Uri.TryCreate(x, UriKind.Absolute, out var a)
    && Uri.TryCreate(y, UriKind.Absolute, out var b)
    && a.GetLeftPart(UriPartial.Authority).Equals(
      b.GetLeftPart(UriPartial.Authority),
      StringComparison.OrdinalIgnoreCase
    );
}
