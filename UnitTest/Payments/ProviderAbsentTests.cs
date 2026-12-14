using App.Modules.Payments.Airwallex;
using App.Modules.Payments.Data;
using App.Modules.Withdrawals.Data;
using App.StartUp.Options;
using Domain.Payment;
using Domain.Withdrawal;
using FluentAssertions;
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
