using System.Security.Claims;
using App.Error.V1;
using App.Modules.Bookings.API.V1;
using App.StartUp.Options;
using App.StartUp.Services.Auth;
using Domain.Booking;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace UnitTest.Bookings;

public class BookingSubmitControllerTests
{
  private sealed class Auth(bool admin) : IAuthHelper
  {
    public bool HasAll(ClaimsPrincipal? user, string field, params string[] scopes) => admin;
    public bool HasAny(ClaimsPrincipal? user, string field, params string[] scopes) => admin;
    public IEnumerable<string> FieldToScope(ClaimsPrincipal? user, string field) => ["caller"];
    public ILogger<IAuthHelper> Logger => NullLogger<IAuthHelper>.Instance;
  }

  private static BookingController Controller(string caller = "user", bool admin = false,
    bool card = true, bool cardBookings = true)
  {
    var ctl = new BookingController(null!, null!, new CreateBookingReqValidator(), null!, null!, null!,
      null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!,
      null!, null!, null!, null!, Options.Create(new PaymentOption
      { Card = new CardOption { Enabled = card, BookingsEnabled = cardBookings } }), new Auth(admin))
    {
      ControllerContext = new ControllerContext
      {
        HttpContext = new DefaultHttpContext
        { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, caller)], "test")) }
      }
    };
    return ctl;
  }

  private static BookingLineReq Line() => new("01-06-2050", "08:00:00", "WToJ",
    new BookingPassengerReq("Test Passenger", "M", "01-01-2060", "P123"), ExpectedCost: "10");
  private static IOptions<BookingOption> OptionsFor(bool enabled = true, int max = 10) =>
    Options.Create(new BookingOption { MultiTripSubmitEnabled = enabled, MaxLinesPerSubmit = max });
  private static int Status<T>(ActionResult<T> response) => response.Result switch
  { StatusCodeResult s => s.StatusCode, ObjectResult o => o.StatusCode ?? 200, _ => 200 };

  public static TheoryData<bool, bool, bool> Disabled => new()
    { { false, true, true }, { true, false, true }, { true, true, false } };

  [Theory, MemberData(nameof(Disabled))]
  public async Task EitherEndpointIs404UnlessAllRolloutGatesAreEnabled(bool multi, bool card, bool bookings)
  {
    var ctl = Controller(card: card, cardBookings: bookings);
    Status(await ctl.QuoteLines("user", new BookingLinesReq([Line()]), null!, OptionsFor(multi))).Should().Be(404);
    Status(await ctl.SubmitLines("user", new SubmitBookingLinesReq([Line()], "10"), null!, OptionsFor(multi), "key")).Should().Be(404);
  }

  [Fact]
  public void MultiTripRolloutIsOffByDefaultAndLimitDefaultsToTen()
  {
    new BookingOption().MultiTripSubmitEnabled.Should().BeFalse();
    new BookingOption().MaxLinesPerSubmit.Should().Be(10);
  }

  [Fact]
  public void SubmissionProblemCanBeDiscoveredByTheSharedErrorPortal()
  {
    var problem = (BookingSubmissionProblem)Activator.CreateInstance(typeof(BookingSubmissionProblem))!;
    problem.Id.Should().Be("booking_submission_problem");
    problem.Lines.Should().BeEmpty();
  }

  [Fact]
  public async Task OtherUsersAre403BeforeQuoteOrSubmit()
  {
    var ctl = Controller("other");
    Status(await ctl.QuoteLines("user", new BookingLinesReq([Line()]), null!, OptionsFor())).Should().Be(403);
    Status(await ctl.SubmitLines("user", new SubmitBookingLinesReq([Line()], "10"), null!, OptionsFor(), "key")).Should().Be(403);
  }

  public static TheoryData<bool> Callers => new() { false, true };

  [Theory, MemberData(nameof(Callers))]
  public async Task OwnerOrAdminCanQuoteAndSubmitAndPricingUsesTheTargetsRoles(bool admin)
  {
    var ctl = Controller(admin ? "admin" : "user", admin);
    var rig = new BookingSubmitTests.Rig();
    Status(await ctl.QuoteLines("user", new BookingLinesReq([Line()]), rig.Service, OptionsFor())).Should().Be(200);
    Status(await ctl.SubmitLines("user", new SubmitBookingLinesReq([Line()], "10"), rig.Service, OptionsFor(), "key")).Should().Be(200);
    rig.PricedRoles.Should().BeEquivalentTo(admin ? ["target", "extra"] : new[] { "caller", "extra" });
    rig.Events.Should().Be(1);
  }

  public static TheoryData<int, int> InvalidCounts => new() { { 0, 10 }, { 11, 10 }, { 3, 2 } };

  [Theory, MemberData(nameof(InvalidCounts))]
  public async Task InvalidLineCountsReturn400WithStableCode(int count, int max)
  {
    var ctl = Controller();
    var rig = new BookingSubmitTests.Rig();
    var lines = Enumerable.Repeat(Line(), count).ToArray();
    Status(await ctl.QuoteLines("user", new BookingLinesReq(lines), rig.Service, OptionsFor(max: max))).Should().Be(400);
    ((BookingSubmissionProblem)ctl.HttpContext.Items["DomainProblemContext"]!).Code.Should().Be("too_many_lines");
    Status(await ctl.SubmitLines("user", new SubmitBookingLinesReq(lines, "10"), rig.Service, OptionsFor(max: max), "key")).Should().Be(400);
    ((BookingSubmissionProblem)ctl.HttpContext.Items["DomainProblemContext"]!).Code.Should().Be("too_many_lines");
    rig.Creates.Should().Be(0);
  }

  [Fact]
  public async Task LineProblemsAre422WithTheirLineIndexAndNoPassengerData()
  {
    var ctl = Controller();
    var rig = new BookingSubmitTests.Rig { Existing = true };
    Status(await ctl.SubmitLines("user", new SubmitBookingLinesReq([Line()], "10"), rig.Service, OptionsFor(), "key")).Should().Be(422);
    var problem = (BookingSubmissionProblem)ctl.HttpContext.Items["DomainProblemContext"]!;
    problem.Lines.Should().ContainSingle().Which.Index.Should().Be(0);
    problem.Lines[0].Problems.Should().Contain("already_booked");
    System.Text.Json.JsonSerializer.Serialize(problem).Should().NotContain("P123").And.NotContain("Test Passenger");
  }

  [Fact]
  public async Task ReusingAKeyWithADifferentBodyIs409()
  {
    var ctl = Controller();
    var rig = new BookingSubmitTests.Rig();
    var req = new SubmitBookingLinesReq([Line()], "10");
    Status(await ctl.SubmitLines("user", req, rig.Service, OptionsFor(), "key")).Should().Be(200);
    Status(await ctl.SubmitLines("user", req with { ExpectedTotal = "11" }, rig.Service, OptionsFor(), "key")).Should().Be(409);
    rig.Creates.Should().Be(1);
  }

  [Fact]
  public async Task ReusingAKeyWithAChangedBodyIs409EvenWhenTheNewBodyIsAlsoMalformed()
  {
    var ctl = Controller();
    var rig = new BookingSubmitTests.Rig();
    var req = new SubmitBookingLinesReq([Line()], "10");
    Status(await ctl.SubmitLines("user", req, rig.Service, OptionsFor(), "key")).Should().Be(200);

    Status(await ctl.SubmitLines("user", req with { ExpectedTotal = "not-a-number" }, rig.Service, OptionsFor(), "key")).Should().Be(409);
    rig.Creates.Should().Be(1);
  }

  [Fact]
  public async Task MissingExpectedCostOrIdempotencyKeyIs400()
  {
    var ctl = Controller();
    var rig = new BookingSubmitTests.Rig();
    Status(await ctl.SubmitLines("user", new SubmitBookingLinesReq([Line() with { ExpectedCost = null }], "10"),
      rig.Service, OptionsFor(), "key")).Should().Be(400);
    Status(await ctl.SubmitLines("user", new SubmitBookingLinesReq([Line()], "10"),
      rig.Service, OptionsFor(), null)).Should().Be(400);
    rig.Creates.Should().Be(0);
  }
}

// dotnet-ef (the migration bundle in the Docker build) refuses to run when the App assembly holds more than one DbContext
public class OneDbContextTests
{
  [Fact]
  public void TheAppAssemblyHoldsExactlyOneDbContext() =>
    typeof(App.StartUp.Database.MainDbContext)
      .Assembly.GetTypes()
      .Where(t => typeof(Microsoft.EntityFrameworkCore.DbContext).IsAssignableFrom(t) && !t.IsAbstract)
      .Should()
      .ContainSingle();
}
