using App.Modules;
using App.Modules.Cards.Data;
using App.Modules.Payments.Airwallex;
using App.StartUp.Database;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Card;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace UnitTest.Cards;

// The card service graph resolves from the real registrations, and its
// settings come from Payment:Card:*
public class CardWiringTests
{
  private sealed class Auth : IGatewayAuthenticator
  {
    public Task<Result<string>> GetToken() => Task.FromResult("tok".ToResult());
  }

  private sealed class Http : IHttpClientFactory
  {
    public HttpClient CreateClient(string name) => new();
  }

  private sealed class Dbs : IOptionsMonitor<Dictionary<string, DatabaseOption>>
  {
    public Dictionary<string, DatabaseOption> CurrentValue =>
      new() { [MainDbContext.Key] = new DatabaseOption { Host = "h", Port = 1, Database = "d", User = "u", Password = "p" } };

    public Dictionary<string, DatabaseOption> Get(string? name) => this.CurrentValue;

    public IDisposable? OnChange(Action<Dictionary<string, DatabaseOption>, string?> l) => null;
  }

  private static ServiceProvider Build(PaymentOption o)
  {
    var s = new ServiceCollection();
    s.AddLogging();
    s.AddMemoryCache();
    s.AddSingleton(Options.Create(o));
    s.AddSingleton<IOptionsMonitor<PaymentOption>>(new OptionsMonitorStub(o));
    s.AddSingleton<IOptionsMonitor<Dictionary<string, DatabaseOption>>>(new Dbs());
    s.AddSingleton<ILoggerFactory>(new LoggerFactory());
    s.AddScoped<MainDbContext>();
    s.AddDomainServices(enablePaymentWorkers: false);
    s.Replace(ServiceDescriptor.Scoped<IGatewayAuthenticator, Auth>());
    s.Replace(ServiceDescriptor.Singleton<IHttpClientFactory, Http>());
    return s.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
  }

  private sealed class OptionsMonitorStub(PaymentOption v) : IOptionsMonitor<PaymentOption>
  {
    public PaymentOption CurrentValue => v;

    public PaymentOption Get(string? name) => v;

    public IDisposable? OnChange(Action<PaymentOption, string?> l) => null;
  }

  [Fact]
  public void CardServiceResolvesAndTakesItsSettingsFromPaymentCard()
  {
    // Arrange
    using var sp = Build(
      new PaymentOption
      {
        Card = new CardOption
        {
          Enabled = true,
          ReactivationsPerCard = 3,
          MaxSetupsPerDay = 7,
          EmailTokenKey = "wiring-test-email-token-key-1234",
          EmailTokenValidDays = 9,
        },
      }
    );
    // Act
    using var scope = sp.CreateScope();

    // Assert
    scope.ServiceProvider.GetRequiredService<ICardService>().Should().NotBeNull();
    scope.ServiceProvider.GetRequiredService<ICardRepository>().Should().NotBeNull();
    scope.ServiceProvider.GetRequiredService<ICardGateway>().Should().NotBeNull();
    var settings = scope.ServiceProvider.GetRequiredService<CardSettings>();
    settings.ReactivationsPerCard.Should().Be(3);
    settings.MaxSetupsPerDay.Should().Be(7);
    settings.TokenValidDays.Should().Be(9);
    settings.EmailTokenKey.Should().Be("wiring-test-email-token-key-1234");
  }

  public static TheoryData<bool, string, bool> CardEnabledNeedsAnEmailTokenKeyData =>
    new()
    {
      { false, "", true },
      { true, "", false },
      { true, "short", false },
      { true, "0123456789abcdef", true },
    };

  [Theory]
  [MemberData(nameof(CardEnabledNeedsAnEmailTokenKeyData))]
  public void CardEnabledNeedsAnEmailTokenKey(bool enabled, string key, bool valid)
  {
    // Arrange
    var o = new PaymentOption { Card = new CardOption { Enabled = enabled, EmailTokenKey = key } };
    // Act & Assert
    PaymentOption.CardTokenKeyIsSet(o).Should().Be(valid);
    PaymentOption.CardTokenKeyMessage.Should().Contain("EmailTokenKey");
  }
}

public class CardProviderGateTests
{
  public static TheoryData<bool, bool, bool> Cases =>
    new()
    {
      { false, false, true },
      { true, false, false },
      { true, true, true },
      { false, true, true },
    };

  [Theory]
  [MemberData(nameof(Cases))]
  public void CardEnabledNeedsTheAirwallexProvider(bool card, bool airwallex, bool valid)
  {
    // Arrange
    var o = new App.StartUp.Options.PaymentOption
    {
      Card = new App.StartUp.Options.CardOption { Enabled = card },
      Airwallex = new App.StartUp.Options.AirwallexOption { Enabled = airwallex },
    };
    // Act & Assert
    App.StartUp.Options.PaymentOption.CardHasProvider(o).Should().Be(valid);
  }
}
