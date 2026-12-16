using System.Security.Claims;
using System.Text.Json;
using App.Error.V1;
using App.Modules.Bookings.API.V1;
using App.StartUp.Options;
using App.StartUp.Services.Auth;
using CSharp_Result;
using Domain.Booking;
using Domain.Exceptions;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace UnitTest.Bookings;

// POST Booking/{userId}/purchase with an Idempotency-Key: the SAME rules, lock and table as submit-lines.
public class BookingPurchaseIdempotencyTests
{
  private static BookingRecord Record() => BookingSubmitTests.Line().Booking;

  private static Task<Result<BookingPrincipal>> Purchase(BookingSubmitTests.Rig r, string key = "key",
    string hash = "hash", PaymentMethod method = PaymentMethod.Card)
  {
    r.ExpectedMethod = method;
    return r.Service.Purchase("user", key, hash, 10m, Record(), null, method);
  }

  [Fact]
  public async Task FirstCallCreatesOnceAndARetryReplaysTheSameBookingWithoutSideEffects()
  {
    var r = new BookingSubmitTests.Rig();
    var first = (await Purchase(r)).Get();
    var again = (await Purchase(r)).Get();
    again.Id.Should().Be(first.Id);
    r.Creates.Should().Be(1);
    r.Stored.Should().Be(1);
    r.Events.Should().Be(1, "CDC fires once for the create; a replay fires none");
  }

  [Fact]
  public async Task TheSameKeyWithADifferentBodyIs409AndCreatesNothingMore()
  {
    var r = new BookingSubmitTests.Rig();
    (await Purchase(r)).IsSuccess().Should().BeTrue();
    var conflict = await Purchase(r, hash: "other");
    var error = (BookingSubmitException)conflict.FailureOrDefault()!;
    error.Status.Should().Be(409);
    error.Code.Should().Be("idempotency_conflict");
    r.Creates.Should().Be(1);
    r.Events.Should().Be(1);
  }

  [Fact]
  public async Task AKeyFirstUsedBySubmitLinesConflictsWithAPurchaseThatUsesIt()
  {
    var r = new BookingSubmitTests.Rig();
    (await r.Submit(key: "shared", hash: "submit-hash")).IsSuccess().Should().BeTrue();
    var error = (BookingSubmitException)(await Purchase(r, "shared", "purchase-hash")).FailureOrDefault()!;
    error.Status.Should().Be(409);
    r.Creates.Should().Be(1);
  }

  public static TheoryData<string?> BadKeys => new() { null, "", "   ", new string('k', 129) };

  [Theory, MemberData(nameof(BadKeys))]
  public async Task AKeyOutsideOneTo128CharactersIs400BeforeAnyWork(string? key)
  {
    var r = new BookingSubmitTests.Rig();
    var error = (BookingSubmitException)(await r.Service.Purchase("user", key!, "hash", 10m, Record(), null,
      PaymentMethod.Card)).FailureOrDefault()!;
    error.Status.Should().Be(400);
    error.Code.Should().Be("invalid_idempotency_key");
    r.SubmissionStub.Calls.Should().BeEmpty();
    r.Creates.Should().Be(0);
  }

  [Fact]
  public async Task AKeyOf128CharactersIsAccepted()
  {
    var r = new BookingSubmitTests.Rig();
    (await Purchase(r, new string('k', 128))).IsSuccess().Should().BeTrue();
  }

  [Fact]
  public async Task AnUnavailableAccountCannotPurchaseOrReplay()
  {
    var r = new BookingSubmitTests.Rig { Live = false };
    var error = (BookingSubmitException)(await Purchase(r)).FailureOrDefault()!;
    error.Code.Should().Be("user_unavailable");
    r.Creates.Should().Be(0);
  }

  [Fact]
  public async Task AWalletPurchaseHoldsTheWalletRowACardPurchaseDoesNot()
  {
    var wallet = new BookingSubmitTests.Rig();
    (await Purchase(wallet, method: PaymentMethod.Wallet)).IsSuccess().Should().BeTrue();
    wallet.WalletLocks.Should().Be(1);
    var card = new BookingSubmitTests.Rig();
    (await Purchase(card)).IsSuccess().Should().BeTrue();
    card.WalletLocks.Should().Be(0);
  }

  [Fact]
  public async Task StoredAuditHoldsTheBookingIdOnlyNeverThePassenger()
  {
    var r = new BookingSubmitTests.Rig();
    var booking = (await Purchase(r)).Get();
    var json = JsonSerializer.Serialize(r.PreviousPurchase);
    json.Should().Contain(booking.Id.ToString()).And.NotContain("P123").And.NotContain("Test Passenger");
  }

  [Fact]
  public async Task FindPurchaseAnswersAReplayWithoutALockOrAWriteAndNullForAFirstRequest()
  {
    var r = new BookingSubmitTests.Rig();
    (await r.Service.FindPurchase("user", "key", "hash")).Get().Should().BeNull();
    var first = (await Purchase(r)).Get();
    r.SubmissionStub.Calls.Clear();
    (await r.Service.FindPurchase("user", "key", "hash")).Get()!.Id.Should().Be(first.Id);
    r.SubmissionStub.Calls.Should().NotContain(c => c.Name == "LockUser" || c.Name == "CreatePurchase");
    var conflict = (BookingSubmitException)(await r.Service.FindPurchase("user", "key", "other")).FailureOrDefault()!;
    conflict.Status.Should().Be(409);
  }

  // ---- the controller: header handling and replay-before-validation ----

  private sealed class Auth : IAuthHelper
  {
    public bool HasAll(ClaimsPrincipal? user, string field, params string[] scopes) => false;
    public bool HasAny(ClaimsPrincipal? user, string field, params string[] scopes) => false;
    public IEnumerable<string> FieldToScope(ClaimsPrincipal? user, string field) => ["caller"];
    public ILogger<IAuthHelper> Logger => NullLogger<IAuthHelper>.Instance;
  }

  private static BookingController Controller(string? header, IBookingService? service = null)
  {
    var http = new DefaultHttpContext
    { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "user")], "test")) };
    if (header != null) http.Request.Headers["Idempotency-Key"] = header;
    return new BookingController(service!, null!, new CreateBookingReqValidator(), null!, null!, null!, null!, null!,
      null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!,
      Options.Create(new PaymentOption { Card = new CardOption { Enabled = true, BookingsEnabled = true } }),
      new Auth())
    { ControllerContext = new ControllerContext { HttpContext = http } };
  }

  private static CreateBookingReq Req(string expected = "10") => new("01-06-2050", "08:00:00", "WToJ",
    new BookingPassengerReq("Test Passenger", "M", "01-01-2060", "P123"), expected, "card");

  private static int Status<T>(ActionResult<T> response) => response.Result switch
  { StatusCodeResult s => s.StatusCode, ObjectResult o => o.StatusCode ?? 200, _ => 200 };

  [Fact]
  public async Task AnEmptyOrOversizedHeaderIs400WithTheSharedProblemCode()
  {
    foreach (var header in new[] { "", new string('k', 129) })
    {
      var ctl = Controller(header);
      var rig = new BookingSubmitTests.Rig();
      Status(await ctl.Purchase("user", Req(), null!, rig.Service, header)).Should().Be(400);
      ((BookingSubmissionProblem)ctl.HttpContext.Items["DomainProblemContext"]!).Code.Should().Be("invalid_idempotency_key");
      rig.Creates.Should().Be(0);
    }
  }

  [Fact]
  public async Task ARetryReplaysTheStoredBookingEvenWhenThePriceNoLongerMatches()
  {
    var rig = new BookingSubmitTests.Rig();
    var req = Req();
    var created = (await rig.Service.Purchase("user", "key", BookingIdempotency.PurchaseHash(req), 10m,
      Record(), null, PaymentMethod.Card)).Get();
    var ctl = Controller("key");
    var res = await ctl.Purchase("user", req, null!, rig.Service, "key");
    Status(res).Should().Be(200);
    ((BookingPrincipalRes)((ObjectResult)res.Result!).Value!).Id.Should().Be(created.Id);
    rig.Creates.Should().Be(1);
  }

  [Fact]
  public async Task AReusedKeyWithAChangedAndAlsoMalformedBodyIs409Not400()
  {
    var rig = new BookingSubmitTests.Rig();
    await rig.Service.Purchase("user", "key", BookingIdempotency.PurchaseHash(Req()), 10m, Record(), null, PaymentMethod.Card);
    var ctl = Controller("key");
    var bad = Req() with { Date = "not-a-date" };
    Status(await ctl.Purchase("user", bad, null!, rig.Service, "key")).Should().Be(409);
    ((BookingSubmissionProblem)ctl.HttpContext.Items["DomainProblemContext"]!).Code.Should().Be("idempotency_conflict");
    // a malformed body under a fresh key is still the 400
    Status(await Controller("fresh").Purchase("user", bad, null!, new BookingSubmitTests.Rig().Service, "fresh")).Should().Be(400);
  }

  [Fact]
  public async Task TheSameKeyWithADifferentBodyIs409ThroughTheController()
  {
    var rig = new BookingSubmitTests.Rig();
    await rig.Service.Purchase("user", "key", BookingIdempotency.PurchaseHash(Req()), 10m, Record(), null, PaymentMethod.Card);
    var ctl = Controller("key");
    Status(await ctl.Purchase("user", Req("11"), null!, rig.Service, "key")).Should().Be(409);
    ((BookingSubmissionProblem)ctl.HttpContext.Items["DomainProblemContext"]!).Code.Should().Be("idempotency_conflict");
    rig.Creates.Should().Be(1);
  }

  // ---- prioritize: the approved fee is a server-side guard (409 booking_price_changed) ----

  private static (IBookingService Service, UnitTest.Cards.Stub<IBookingService> Stub) PrioritizeService(
    Func<string?, Result<BookingPrincipal?>> answer)
  {
    var svc = UnitTest.Cards.Stub<IBookingService>.Make(out var stub);
    stub.Handlers["Prioritize"] = a => Task.FromResult(answer((string?)a[4]));
    return (svc, stub);
  }

  [Fact]
  public async Task PrioritizePassesTheApprovedFeeToTheServiceAndAMismatchIs409()
  {
    var (svc, stub) = PrioritizeService(expected => expected == "0"
      ? new BookingPriceChangedException("0", "2.5") : BookingSubmitTests.Principal(Record()));
    var ctl = Controller(null, svc);
    ctl.Request.QueryString = new QueryString("?expectedPriorityFee=0");

    Status(await ctl.Prioritize(Guid.NewGuid(), "user", "0")).Should().Be(409);
    ctl.HttpContext.Items["DomainProblemContext"].Should().BeOfType<BookingPriceChanged>()
      .Which.Expected.Should().Be("0");
    stub.Calls.Single().Args[4].Should().Be("0");

    ctl.Request.QueryString = new QueryString("?expectedPriorityFee=2.5");
    Status(await ctl.Prioritize(Guid.NewGuid(), "user", "2.5")).Should().Be(200);
  }

  [Fact]
  public async Task PrioritizeWithoutAnExpectedFeeKeepsTheOldBehaviour()
  {
    var (svc, stub) = PrioritizeService(_ => BookingSubmitTests.Principal(Record()));
    Status(await Controller(null, svc).Prioritize(Guid.NewGuid(), "user")).Should().Be(200);
    stub.Calls.Single().Args[4].Should().BeNull();
  }

  [Theory]
  [InlineData("2.50")]
  [InlineData("-1")]
  [InlineData("abc")]
  [InlineData("")]
  public async Task PrioritizeRejectsANonCanonicalExpectedFeeWith400BeforeTheService(string fee)
  {
    var (svc, stub) = PrioritizeService(_ => BookingSubmitTests.Principal(Record()));
    var ctl = Controller(null, svc);
    ctl.Request.QueryString = new QueryString("?expectedPriorityFee=" + fee);
    // an empty value binds to null in ASP.NET; the present key still makes it malformed
    Status(await ctl.Prioritize(Guid.NewGuid(), "user", fee == "" ? null : fee)).Should().Be(400);
    stub.Calls.Should().BeEmpty();
  }

  [Fact]
  public void PurchaseAndSubmitHashesNeverCollide()
  {
    var req = Req();
    BookingIdempotency.PurchaseHash(req).Should().NotBe(
      new SubmitBookingLinesReq([new BookingLineReq(req.Date, req.Time, req.Direction, req.Passenger)], "10").RequestHash());
    BookingIdempotency.PurchaseHash(req).Should().Be(BookingIdempotency.PurchaseHash(Req()));
    BookingIdempotency.PurchaseHash(req).Should().NotBe(BookingIdempotency.PurchaseHash(Req("11")));
  }
}
