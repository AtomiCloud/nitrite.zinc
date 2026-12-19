using App.Modules.Bookings.Data;
using App.StartUp.Email;
using App.StartUp.Options;
using App.StartUp.Smtp;
using CSharp_Result;
using Domain.Booking;
using Domain.User;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UnitTest.Cards;

namespace UnitTest.Brand;

// The Brand contact settings ship as placeholders until the owner supplies real ones.
// A placeholder must never be shown to a customer: the email footer and the "contact
// us" lines only use a channel when its flag says the setting is real.
public class BrandEmailContactsTests
{
  [Theory]
  [InlineData("https://wa.me/0000000000", false)]
  [InlineData("https://wa.me/0000000000?text=hi", false)]
  [InlineData("https://t.me/snatcherseal.example", false)]
  [InlineData("support@snatcherseal.example", false)]
  [InlineData("SUPPORT@SnatcherSeal.EXAMPLE", false)]
  [InlineData("https://t.me/snatcherseal", false)]
  [InlineData("https://T.me/SnatcherSeal/", false)]
  [InlineData("", false)]
  [InlineData("   ", false)]
  [InlineData(null, false)]
  [InlineData("https://wa.me/6591234567", true)]
  [InlineData("https://t.me/snatcherseal_help", true)]
  [InlineData("help@snatcherseal.com", true)]
  public void IsReal_RejectsEmptyAndPlaceholderValues(string? value, bool expected)
  {
    // Arrange / Act
    var real = BrandEmailContacts.IsReal(value);

    // Assert
    real.Should().Be(expected);
  }

  [Fact]
  public void HasAny_IsFalseWhenEveryContactIsAPlaceholder()
  {
    // Arrange
    var o = new BrandOptions
    {
      WhatsAppUrl = "https://wa.me/0000000000",
      TelegramUrl = "https://t.me/snatcherseal.example",
      SupportEmail = "support@snatcherseal.example",
    };

    // Act / Assert
    BrandEmailContacts.HasAny(o).Should().BeFalse();
    o.SupportEmail = "help@snatcherseal.com";
    BrandEmailContacts.HasAny(o).Should().BeTrue();
  }

  // The contacts that actually ship as defaults (and as the chart settings) are placeholders.
  [Theory]
  [InlineData("App/Config/settings.yaml")]
  [InlineData("infra/api_chart/app/settings.yaml")]
  public void TheShippedDefaultContactsAreAllHidden(string file)
  {
    // Arrange
    var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
    var yaml = File.ReadAllText(Path.Combine(root, file));
    string Get(string key) =>
      System.Text.RegularExpressions.Regex.Match(yaml, $@"^\s+{key}:\s*['""]?([^'""\s#]+)", System.Text.RegularExpressions.RegexOptions.Multiline).Groups[1].Value;

    // Act
    var o = new BrandOptions
    {
      WhatsAppUrl = Get("WhatsAppUrl"),
      TelegramUrl = Get("TelegramUrl"),
      SupportEmail = Get("SupportEmail"),
    };

    // Assert
    o.WhatsAppUrl.Should().NotBeEmpty();
    o.TelegramUrl.Should().NotBeEmpty();
    o.SupportEmail.Should().NotBeEmpty();
    BrandEmailContacts.HasAny(o).Should().BeFalse();
  }

  private sealed class Renderer : IEmailRenderer
  {
    public object? Vars;

    public Task<Result<string>> RenderEmail(string id, object variables)
    {
      this.Vars = variables;
      return Task.FromResult("<html/>".ToResult());
    }
  }

  private sealed class Brand(BrandOptions value) : IOptionsMonitor<BrandOptions>
  {
    public BrandOptions CurrentValue => value;

    public BrandOptions Get(string? name) => value;

    public IDisposable? OnChange(Action<BrandOptions, string?> listener) => null;
  }

  private static T Var<T>(object vars, string name) => (T)vars.GetType().GetProperty(name)!.GetValue(vars)!;

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task EveryBookingEmailCarriesTheContactFlags(bool real)
  {
    // Arrange
    var o = new BrandOptions
    {
      Name = "SnatcherSeal",
      SiteUrl = "https://site.test",
      WhatsAppUrl = real ? "https://wa.me/6591234567" : "https://wa.me/0000000000",
      TelegramUrl = real ? "https://t.me/snatcherseal_help" : "https://t.me/snatcherseal.example",
      SupportEmail = real ? "help@snatcherseal.com" : "support@snatcherseal.example",
    };
    var r = new Renderer();
    var adapter = new BookingEmailNotifierAdapter(null!, new Brand(o), r, NullLogger<BookingEmailNotifierAdapter>.Instance);
    var request = new BookingEmailNotificationRequest
    {
      User = new UserPrincipal { Id = "user-1", Record = new UserRecord { Username = "tester", Email = "t@example.com" } },
      Booking = BuyingHarness.MakeBooking(BookStatus.Pending, 26m, null).Principal,
      Type = BookingEmailNotificationType.RequireManualIntervention,
    };

    // Act
    await adapter.Rendering(request);

    // Assert
    Var<bool>(r.Vars!, "hasWhatsApp").Should().Be(real);
    Var<bool>(r.Vars!, "hasTelegram").Should().Be(real);
    Var<bool>(r.Vars!, "hasSupportEmail").Should().Be(real);
    Var<bool>(r.Vars!, "hasContact").Should().Be(real);
  }
}
