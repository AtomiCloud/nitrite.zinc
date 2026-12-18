using App.Modules.Bookings.Data;
using App.StartUp.Email;
using App.StartUp.Options;
using App.StartUp.Smtp;
using CSharp_Result;
using Domain.Booking;
using Domain.Card;
using Domain.User;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace UnitTest.Cards;

// CARD-V1 section 2.7: the card-declined email
public class CardDeclinedEmailTests
{
  private sealed class Renderer : IEmailRenderer
  {
    public string? Id;
    public object? Vars;

    public Task<Result<string>> RenderEmail(string id, object variables)
    {
      this.Id = id;
      this.Vars = variables;
      return Task.FromResult("<html/>".ToResult());
    }
  }

  private sealed class Brand : IOptionsMonitor<BrandOptions>
  {
    public BrandOptions CurrentValue =>
      new() { Name = "SnatcherSeal", SiteUrl = "https://site.test/" };

    public BrandOptions Get(string? name) => this.CurrentValue;

    public IDisposable? OnChange(Action<BrandOptions, string?> listener) => null;
  }

  private static object Var(object vars, string name) =>
    vars.GetType().GetProperty(name)!.GetValue(vars)!;

  private static BookingEmailNotificationRequest Request(string? token) =>
    new()
    {
      User = new UserPrincipal { Id = "user-1", Record = new UserRecord { Username = "tester", Email = "t@example.com" } },
      Booking = BuyingHarness.MakeBooking(BookStatus.Pending, 26m, null).Principal,
      Type = BookingEmailNotificationType.CardDeclined,
      Card = new SavedCard
      {
        Id = Guid.NewGuid(),
        UserId = "user-1",
        Status = SavedCardStatus.Invalid,
        Last4 = "0002",
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow,
      },
      ReactivationToken = token,
    };

  private static (BookingEmailNotifierAdapter a, Renderer r) Make()
  {
    var r = new Renderer();
    return (new BookingEmailNotifierAdapter(null!, new Brand(), r, NullLogger<BookingEmailNotifierAdapter>.Instance), r);
  }

  [Fact]
  public async Task RendersTheCardDeclinedTemplateWithTheTokenButton()
  {
    // Arrange
    var (a, r) = Make();

    // Act
    var res = await a.Rendering(Request("tok.sig"));

    // Assert
    r.Id.Should().Be("card-declined");
    var (subject, _) = res.SuccessOrDefault();
    subject.Should().Be("Your card was declined: your SnatcherSeal booking is paused");
    Var(r.Vars!, "hasReactivate").Should().Be(true);
    Var(r.Vars!, "reactivateUrl").Should().Be("https://site.test/card/updated?t=tok.sig");
    Var(r.Vars!, "manageCardUrl").Should().Be("https://site.test/payment-methods");
    Var(r.Vars!, "cardLast4").Should().Be("0002");
  }

  [Fact]
  public async Task WithoutATokenThereIsNoReactivateButtonOnlyManageCard()
  {
    // Arrange
    var (a, r) = Make();

    // Act
    await a.Rendering(Request(null));

    // Assert
    Var(r.Vars!, "hasReactivate").Should().Be(false);
    Var(r.Vars!, "reactivateUrl").Should().Be("");
    Var(r.Vars!, "manageCardUrl").Should().Be("https://site.test/payment-methods");
  }

  [Fact]
  public void CardDeclinedIsAlwaysSentLikeTheTicketEmail()
  {
    // Arrange
    var optedOut = new UserRecord { Username = "u", Email = "a@b.c", EmailVerified = true, EmailNotifications = false };
    // Act
    BookingEmailPolicy.ShouldSend(optedOut, BookingEmailNotificationType.CardDeclined).Should().BeTrue();
    // Assert
    BookingEmailPolicy.AlwaysSent(BookingEmailNotificationType.CardDeclined).Should().BeTrue();
    BookingEmailPolicy.ShouldSend(optedOut with { Email = null }, BookingEmailNotificationType.CardDeclined).Should().BeFalse();
  }

  private sealed class Spy : IBookingEmailNotifier
  {
    public readonly List<BookingEmailNotificationRequest> Sent = [];

    public Task<Result<Unit>> SendNotification(BookingEmailNotificationRequest request)
    {
      this.Sent.Add(request);
      return Task.FromResult(new Unit().ToResult());
    }
  }

  [Fact]
  public async Task NotificationServiceSendsACardDeclinedRequestWithTheCardAndToken()
  {
    // Arrange
    var spy = new Spy();
    var svc = new CardNotificationService(spy, NullLogger<CardNotificationService>.Instance);
    var booking = BuyingHarness.MakeBooking(BookStatus.Pending, 26m, null);
    var req = Request("t");

    // Act
    await svc.NotifyCardDeclined(new CardDeclinedNotice { Booking = booking, Card = req.Card!, ReactivationToken = "t" });

    // Assert
    var sent = spy.Sent.Single();
    sent.Type.Should().Be(BookingEmailNotificationType.CardDeclined);
    sent.Card!.Last4.Should().Be("0002");
    sent.ReactivationToken.Should().Be("t");
    sent.User.Id.Should().Be("user-1");
  }

  [Fact]
  public async Task NotificationServiceSkipsAUserWithoutAnEmail()
  {
    // Arrange
    var spy = new Spy();
    var svc = new CardNotificationService(spy, NullLogger<CardNotificationService>.Instance);
    var booking = BuyingHarness.MakeBooking(BookStatus.Pending, 26m, null);
    booking = booking with { User = booking.User with { Record = booking.User.Record with { Email = null } } };

    // Act
    var r = await svc.NotifyCardDeclined(new CardDeclinedNotice { Booking = booking, Card = Request(null).Card! });

    // Assert
    r.IsSuccess().Should().BeTrue();
    spy.Sent.Should().BeEmpty();
  }
}
