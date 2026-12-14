namespace App.StartUp.Options;

// ZINC-03: a provider binding is attached only when the EFFECTIVE endpoint
// (the HttpClient:Airwallex client every adapter actually calls, not just the
// Payment option) is the same sandbox/local address. A live endpoint needs an
// explicit Payment:Airwallex:AllowLive owner decision.
public static class AirwallexEndpointPolicy
{
  private static readonly string[] SandboxHosts = ["api-demo.airwallex.com", "localhost", "127.0.0.1"];

  public static bool IsSandbox(string? address) =>
    Uri.TryCreate(address, UriKind.Absolute, out var u)
    && SandboxHosts.Contains(u.Host, StringComparer.OrdinalIgnoreCase);

  public static string? Violation(
    PaymentOption payment,
    Dictionary<string, HttpClientOption> clients
  )
  {
    var a = payment.Airwallex;
    if (!a.Enabled)
      return null;
    if (!clients.TryGetValue(Registry.HttpClients.Airwallex, out var client))
      return "HttpClient:Airwallex is required when Payment:Airwallex:Enabled";
    if (!SameOrigin(a.BaseAddress, client.BaseAddress))
      return "Payment:Airwallex:BaseAddress must equal HttpClient:Airwallex:BaseAddress (the endpoint adapters call)";
    if (!a.AllowLive && !IsSandbox(client.BaseAddress))
      return "Airwallex endpoint must be sandbox or local unless Payment:Airwallex:AllowLive is set";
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
