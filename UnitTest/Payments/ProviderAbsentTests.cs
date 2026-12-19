using App.Modules.Payments.Airwallex;
using App.Modules.Payments.Data;
using App.Modules.Withdrawals.Data;
using App.StartUp.Options;
using Domain.Payment;
using Domain.Withdrawal;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace UnitTest.Payments;

// ZINC-03 (environments.md §0.7 C5): a data fork starts with no payment
// provider attached. With the provider absent, both the payment and payout
// adapters must fail closed WITHOUT any network call.
public class ProviderAbsentTests
{
  private sealed class NoNetworkFactory : IHttpClientFactory
  {
    public int Calls { get; private set; }

    public HttpClient CreateClient(string name)
    {
      this.Calls++;
      throw new InvalidOperationException("the provider-absent mode must not reach the network");
    }
  }

  private static (AirWallexClient, NoNetworkFactory) Client()
  {
    var factory = new NoNetworkFactory();
    return (
      new AirWallexClient(
        factory,
        new DisabledGatewayAuthenticator(),
        NullLogger<AirWallexClient>.Instance
      ),
      factory
    );
  }

  [Fact]
  public void AirwallexOption_IsAbsentByDefault()
  {
    new PaymentOption().Airwallex.Enabled.Should().BeFalse();
  }

  [Fact]
  public async Task PaymentAdapter_FailsClosed_WithoutNetwork()
  {
    var (client, factory) = Client();
    IPaymentGateway gateway = new AirwallexGateway(client);

    var result = await gateway.Create(Guid.NewGuid(), 10m, "SGD");

    result.IsFailure().Should().BeTrue();
    factory.Calls.Should().Be(0);
  }

  [Fact]
  public async Task PayoutAdapter_FailsClosed_WithoutNetwork()
  {
    var (client, factory) = Client();
    IPayoutGateway gateway = new AirwallexPayoutGateway(client);

    var result = await gateway.CreatePayout(
      new PayoutRequest
      {
        RequestId = "r1",
        Amount = 10m,
        PayNowNumber = "91234567",
      }
    );

    result.IsFailure().Should().BeTrue();
    factory.Calls.Should().Be(0);
  }

  [Fact]
  public void WebhookSigning_RefusesToUseAnEmptyKey_WhenAbsent()
  {
    var calc = new AirwallexHmacCalculator(Options.Create(new PaymentOption()));
    calc.Compute("1", "{}").IsFailure().Should().BeTrue();
  }

  [Fact]
  public void WebhookSigning_Works_WhenAnApprovedTestBindingIsAttached()
  {
    var o = new PaymentOption
    {
      Airwallex = { Enabled = true, WebhookKey = "0123456789abcdef" },
    };
    new AirwallexHmacCalculator(Options.Create(o)).Compute("1", "{}").IsSuccess().Should().BeTrue();
  }

  [Fact]
  public void EnabledOption_RequiresCredentials()
  {
    var o = new AirwallexOption { Enabled = true };
    o.Validate(new System.ComponentModel.DataAnnotations.ValidationContext(o))
      .Should()
      .NotBeEmpty();
    new AirwallexOption().Validate(new System.ComponentModel.DataAnnotations.ValidationContext(o))
      .Should()
      .BeEmpty();
  }
}

public class AirwallexEndpointPolicyTests
{
  private static Dictionary<string, HttpClientOption> Clients(string address) =>
    new() { ["Airwallex"] = new HttpClientOption { BaseAddress = address } };

  private static PaymentOption Payment(
    string address, string binding, string target, bool enabled = true, bool live = false) =>
    new()
    {
      Airwallex =
      {
        Enabled = enabled, AllowLive = live, BaseAddress = address, Binding = binding, TargetLandscape = target,
      },
    };

  private const string Demo = "https://api-demo.airwallex.com";
  private const string Fixture = "http://127.0.0.1:9988";
  private const string Live = "https://api.airwallex.com";

  public static TheoryData<string, string, string, string, bool, string, bool> Cases =>
    new()
    {
      // payment addr, client addr, binding, target, allowLive, landscape, ok
      { Demo, Demo, "sandbox", "pichu", false, "pichu", true },
      { Demo, Demo, "sandbox", "tauros", false, "tauros", true },
      { Fixture, Fixture, "fixture", "local", false, "local", true },
      { Fixture, Fixture, "fixture", "tauros", false, "tauros", true },
      { Fixture, Fixture, "fixture", "lapras", false, "lapras", true },
      // fixture is the ONE fake-server origin in a local landscape, not any loopback
      { "http://127.0.0.1:1", "http://127.0.0.1:1", "fixture", "local", false, "local", false },
      { "http://127.0.0.1:9988", "http://127.0.0.1:9988", "fixture", "pikachu", false, "pikachu", false },
      // the binding must be target-owned
      { Demo, Demo, "sandbox", "raichu", false, "pichu", false },
      { Demo, Demo, "", "pichu", false, "pichu", false },
      // an unset target follows App:Landscape (ProviderAbsentTests.Unset_target_follows_the_landscape pins the rest)
      { Demo, Demo, "sandbox", "", false, "pichu", true },
      // binding kind must match the endpoint actually called
      { Demo, Demo, "fixture", "pichu", false, "pichu", false },
      { Fixture, Fixture, "sandbox", "local", false, "local", false },
      { "https://api-demo.airwallex.com.evil.test", "https://api-demo.airwallex.com.evil.test", "sandbox", "pichu", false, "pichu", false },
      { "http://api-demo.airwallex.com", "http://api-demo.airwallex.com", "sandbox", "pichu", false, "pichu", false },
      // live only with AllowLive in a serving landscape
      { Live, Live, "live", "raichu", true, "raichu", true },
      { Live, Live, "live", "raichu", false, "raichu", false },
      { Live, Live, "live", "pichu", true, "pichu", false },
      { Live, Live, "sandbox", "raichu", false, "raichu", false },
      // the option says sandbox but the client the adapters call is live
      { Demo, Live, "sandbox", "pichu", false, "pichu", false },
    };

  [Theory]
  [MemberData(nameof(Cases))]
  public void Effective_endpoint_and_target_binding_are_policed(
    string pay, string client, string binding, string target, bool live, string landscape, bool ok)
  {
    (AirwallexEndpointPolicy.Violation(Payment(pay, binding, target, true, live), Clients(client), landscape) is null)
      .Should()
      .Be(ok);
  }

  // TargetLandscape unset/empty/null follows App:Landscape; every other fence is unchanged
  [Theory]
  [InlineData("")]
  [InlineData(null)]
  public void Unset_target_follows_the_landscape(string? unset)
  {
    PaymentOption P(string address, string binding, bool live = false) => Payment(address, binding, unset!, true, live);
    bool Ok(PaymentOption p, string client, string landscape) =>
      AirwallexEndpointPolicy.Violation(p, Clients(client), landscape) is null;

    // any landscape, with no TargetLandscape at all
    foreach (var l in new[] { "pichu", "pikachu", "tauros", "lapras", "raichu" })
      Ok(P(Demo, "sandbox"), Demo, l).Should().BeTrue(l);
    Ok(P(Fixture, "fixture"), Fixture, "local").Should().BeTrue();
    Ok(P(Live, "live", live: true), Live, "raichu").Should().BeTrue();

    // binding / endpoint / live fences are untouched by an unset target
    Ok(P(Live, "live", live: false), Live, "raichu").Should().BeFalse();
    Ok(P(Live, "live", live: true), Live, "pikachu").Should().BeFalse();
    Ok(P(Demo, "sandbox", live: true), Demo, "pikachu").Should().BeFalse();
    Ok(P(Fixture, "fixture"), Fixture, "pikachu").Should().BeFalse();
    Ok(P(Demo, "fixture"), Demo, "pichu").Should().BeFalse();
    Ok(P(Demo, ""), Demo, "pichu").Should().BeFalse();
    Ok(P(Demo, "sandbox"), Live, "pichu").Should().BeFalse();
    AirwallexEndpointPolicy.Violation(P(Demo, "sandbox"), new Dictionary<string, HttpClientOption>(), "pichu")
      .Should().NotBeNull();
  }

  [Theory]
  [InlineData("pikachu", "pikachu", true)]
  [InlineData("PIKACHU", "pikachu", true)]
  [InlineData("raichu", "pikachu", false)]
  [InlineData("pichu", "pikachu", false)]
  [InlineData(" ", "pikachu", false)]
  [InlineData("pikachu ", "pikachu", false)]
  public void An_explicit_target_must_still_equal_the_landscape(string target, string landscape, bool ok)
  {
    (AirwallexEndpointPolicy.Violation(Payment(Demo, "sandbox", target), Clients(Demo), landscape) is null)
      .Should().Be(ok);
  }

  [Fact]
  public void Default_is_empty_and_no_checked_in_profile_pins_a_foreign_target()
  {
    new AirwallexOption().TargetLandscape.Should().BeEmpty();
    var dir = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "App", "Config");
    foreach (var file in Directory.GetFiles(dir, "settings*.yaml"))
    {
      var cfg = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddYamlFile(file).Build();
      // a profile either leaves it unset or pins it to its OWN landscape (what the policy accepts)
      var target = cfg["Payment:Airwallex:TargetLandscape"];
      (string.IsNullOrEmpty(target) || string.Equals(target, cfg["App:Landscape"], StringComparison.OrdinalIgnoreCase))
        .Should().BeTrue(Path.GetFileName(file));
    }
  }

  [Fact]
  public void Provider_absent_is_never_policed()
  {
    AirwallexEndpointPolicy.Violation(Payment(Live, "", "", enabled: false), Clients(Live), "pichu").Should().BeNull();
  }

  [Fact]
  public void The_checked_in_local_profile_satisfies_its_own_policy()
  {
    // settings.yaml + settings.local.yaml composed, as the app would at start
    var cfg = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
      .AddYamlFile(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "App", "Config", "settings.yaml"))
      .AddYamlFile(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "App", "Config", "settings.local.yaml"))
      .Build();
    var pay = cfg.GetSection("Payment").Get<PaymentOption>()!;
    var http = cfg.GetSection("HttpClient").Get<Dictionary<string, HttpClientOption>>()!;
    AirwallexEndpointPolicy.Violation(pay, http, cfg["App:Landscape"]!).Should().BeNull();
  }

  [Theory]
  [InlineData("tauros")]
  [InlineData("local")]
  [InlineData("lapras")]
  public void Checked_in_local_profiles_are_local_landscapes(string l) =>
    LandscapePolicy.IsLocal(l).Should().BeTrue();
}
