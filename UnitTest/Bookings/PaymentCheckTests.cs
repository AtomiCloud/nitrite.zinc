using System.Text.Json;
using CSharp_Result;
using Domain.Booking;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using UnitTest.Cards;
using UnitTest.Pii;

namespace UnitTest.Bookings;

// The payment-check audit trail and the proven "KTMB did not take the money" resolution, without a database: the
// validation rules, the state check, the service flow around a fake repository and the HTTP contract tin codes against.
public class PaymentCheckTests
{
  private static readonly DateTimeOffset Now = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

  private static BookingPaymentCheckRequest Request(string? outcome = "waiting", string? reason = "ktmb_wallet_polled",
    string detail = """{"walletCents":1000}""") =>
    new(outcome, reason, detail == "" ? default : JsonDocument.Parse(detail).RootElement.Clone());

  // ------------------------------------------------------------------ payment-check input

  [Theory]
  [InlineData("waiting")]
  [InlineData("paid")]
  [InlineData("not_paid")]
  [InlineData("money_taken")]
  [InlineData("unclear")]
  [InlineData("limit_reached")]
  public void EverySpecifiedOutcomeIsAccepted(string outcome) =>
    BookingPaymentChecks.Problem(Request(outcome)).Should().BeNull();

  [Theory]
  [InlineData(null)]
  [InlineData("")]
  [InlineData("Waiting")]
  [InlineData("not-paid")]
  [InlineData("done")]
  [InlineData(" waiting")]
  public void AnyOtherOutcomeIsRefused(string? outcome) =>
    BookingPaymentChecks.Problem(Request(outcome)).Should().NotBeNull();

  [Theory]
  [InlineData("a")]
  [InlineData("ktmb_wallet_unchanged")]
  [InlineData("0_9_z")]
  public void AReasonOfLowercaseDigitsAndUnderscoreIsAccepted(string reason) =>
    BookingPaymentChecks.Problem(Request(reason: reason)).Should().BeNull();

  [Theory]
  [InlineData(null)]
  [InlineData("")]
  [InlineData("Upper")]
  [InlineData("has space")]
  [InlineData("dash-ed")]
  [InlineData("trailing_newline\n")]
  [InlineData("é")]
  public void AReasonOutsideThePatternIsRefused(string? reason) =>
    BookingPaymentChecks.Problem(Request(reason: reason)).Should().NotBeNull();

  [Fact]
  public void AReasonIsAtMost64Characters()
  {
    BookingPaymentChecks.Problem(Request(reason: new string('a', 64))).Should().BeNull();
    BookingPaymentChecks.Problem(Request(reason: new string('a', 65))).Should().NotBeNull();
  }

  [Theory]
  [InlineData("")]
  [InlineData("[]")]
  [InlineData("\"text\"")]
  [InlineData("1")]
  [InlineData("null")]
  [InlineData("true")]
  public void TheDetailMustBeAJsonObject(string detail) =>
    BookingPaymentChecks.Problem(Request(detail: detail)).Should().NotBeNull();

  [Fact]
  public void TheDetailIsBoundedByItsSerializedSize()
  {
    // {"k":"<n a's>"} is n + 8 bytes
    static string Of(int total) => $$"""{"k":"{{new string('a', total - 8)}}"}""";
    BookingPaymentChecks.Problem(Request(detail: Of(4096))).Should().BeNull();
    BookingPaymentChecks.Problem(Request(detail: Of(4097))).Should().NotBeNull();
    BookingPaymentChecks.Problem(Request(detail: "{}")).Should().BeNull("an empty object is a detail");
  }

  [Fact]
  public void TheSizeBoundIgnoresInsignificantWhitespaceInTheRequest()
  {
    var spaced = "{" + new string(' ', 5000) + "\"k\":1}";
    BookingPaymentChecks.Problem(Request(detail: spaced)).Should().BeNull();
  }

  [Fact]
  public void NonAsciiTextCountsAsItsUtf8BytesNotAnEscapedCopy()
  {
    // 1360 x 3-byte characters + 8 = 4088 bytes: within the bound; escaping them as \uXXXX would be 8168
    var inside = $$"""{"k":"{{new string('中', 1360)}}"}""";
    BookingPaymentChecks.Problem(Request(detail: inside)).Should().BeNull();
    var outside = $$"""{"k":"{{new string('中', 1370)}}"}""";
    BookingPaymentChecks.Problem(Request(detail: outside)).Should().NotBeNull();
  }

  [Theory]
  [InlineData("""{"k":"a\u0000b"}""")]
  [InlineData("""{"a\u0000":1}""")]
  [InlineData("""{"k":[{"n":"\u0000"}]}""")]
  public void ANulCharacterIsRefusedBecauseJsonbCannotStoreIt(string detail) =>
    BookingPaymentChecks.Problem(Request(detail: detail)).Should().NotBeNull();

  [Theory]
  [InlineData("""{"n":1e31}""")]
  [InlineData("""{"n":1E+31}""")]
  [InlineData("""{"n":1e-31}""")]
  [InlineData("""{"n":1e400}""")]
  [InlineData("""{"n":-1e400}""")]
  [InlineData("""{"n":1e99999999999}""")]
  [InlineData("""{"a":[{"n":2.5e-300}]}""")]
  public void ANumberJsonbCannotHoldOrWouldExpandIsRefused(string detail) =>
    BookingPaymentChecks.Problem(Request(detail: detail)).Should().NotBeNull();

  [Theory]
  [InlineData("""{"n":1e30}""")]
  [InlineData("""{"n":1E+30}""")]
  [InlineData("""{"n":1e-30}""")]
  [InlineData("""{"n":12.5}""")]
  [InlineData("""{"n":-0.0}""")]
  [InlineData("""{"n":9007199254740993}""")]
  [InlineData("""{"a":[1,2.5e3,{"b":-7}]}""")]
  public void OrdinaryNumbersAreAccepted(string detail) =>
    BookingPaymentChecks.Problem(Request(detail: detail)).Should().BeNull();

  [Fact]
  public void ANullRequestIsRefused() => BookingPaymentChecks.Problem(null).Should().NotBeNull();

  // ------------------------------------------------------------------ the proof

  private static readonly DateTimeOffset PayStarted = Now.AddHours(-2);

  private static KtmbNotPaidProof Proof() => new()
  {
    WalletBeforeCents = 10_000, WalletAfterCents = 10_000, FareCents = 3_500, OtherDebitsCents = 0,
    ReadingAt = Now.AddMinutes(-5), HoldExpiresAt = Now.AddMinutes(-60), CleanScans = 3,
    FirstCleanScanAt = Now.AddMinutes(-40), LastCleanScanAt = Now.AddMinutes(-10),
  };

  [Fact]
  public void AWellFormedProofHolds() => Proof().Problem(PayStarted, Now).Should().BeNull();

  [Fact]
  public void TheBoundariesOfTheProofAreInclusive()
  {
    var p = Proof() with
    {
      HoldExpiresAt = PayStarted, FirstCleanScanAt = PayStarted, ReadingAt = PayStarted,
      LastCleanScanAt = PayStarted.AddMinutes(10), CleanScans = 2,
    };
    p.Problem(PayStarted, Now).Should().BeNull("every ordering is <= and the scan span is >= 10 minutes");
    (p with { LastCleanScanAt = Now.AddMinutes(1), ReadingAt = Now.AddMinutes(1) }).Problem(PayStarted, Now)
      .Should().BeNull("a minute of clock skew is allowed");
  }

  public static TheoryData<string, Func<KtmbNotPaidProof, KtmbNotPaidProof>> BrokenProofs => new()
  {
    { "zero fare", p => p with { FareCents = 0 } },
    { "negative fare", p => p with { FareCents = -1 } },
    { "negative other debits", p => p with { OtherDebitsCents = -1, WalletAfterCents = 10_001 } },
    { "other debits explained a fall", p => p with { OtherDebitsCents = 1_000, WalletAfterCents = 9_000 } },
    { "other debits with no fall", p => p with { OtherDebitsCents = 1 } },
    { "wallet fell by the fare", p => p with { WalletAfterCents = 6_500 } },
    { "wallet rose", p => p with { WalletAfterCents = 10_001 } },
    { "wallet differs by one cent", p => p with { WalletAfterCents = 9_999 } },
    { "extreme wallet figures", p => p with { WalletBeforeCents = long.MinValue, WalletAfterCents = long.MaxValue } },
    { "one clean scan", p => p with { CleanScans = 1 } },
    { "no clean scan", p => p with { CleanScans = 0 } },
    { "negative scans", p => p with { CleanScans = -3 } },
    { "hold expired before the pay started", p => p with { HoldExpiresAt = PayStarted.AddSeconds(-1) } },
    { "first scan before the hold expired", p => p with { FirstCleanScanAt = p.HoldExpiresAt.AddSeconds(-1) } },
    { "last scan before the first", p => p with { LastCleanScanAt = p.FirstCleanScanAt.AddSeconds(-1) } },
    { "last scan in the future", p => p with { LastCleanScanAt = Now.AddMinutes(1).AddSeconds(1) } },
    { "scans span 9m59s", p => p with { LastCleanScanAt = p.FirstCleanScanAt.AddMinutes(10).AddSeconds(-1) } },
    { "reading before the hold expired", p => p with { ReadingAt = p.HoldExpiresAt.AddSeconds(-1) } },
    { "reading in the future", p => p with { ReadingAt = Now.AddMinutes(1).AddSeconds(1) } },
  };

  [Theory]
  [MemberData(nameof(BrokenProofs))]
  public void ABrokenProofIsRefused(string rule, Func<KtmbNotPaidProof, KtmbNotPaidProof> break_)
  {
    rule.Should().NotBeEmpty();
    break_(Proof()).Problem(PayStarted, Now).Should().NotBeNull(rule);
  }

  // ------------------------------------------------------------------ the departure cutoff

  // 2026-12-20 09:00 Singapore time is 01:00 UTC
  private static readonly DateOnly TrainDate = new(2026, 12, 20);
  private static readonly TimeOnly TrainTime = new(9, 0);
  private static readonly DateTimeOffset Departs = new(2026, 12, 20, 1, 0, 0, TimeSpan.Zero);
  private static readonly TimeSpan Buffer = TimeSpan.FromMinutes(15);
  private static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);

  [Theory]
  [InlineData(-25 * 60, true)]
  [InlineData(-24 * 60 - 1, true)]
  [InlineData(-24 * 60, false)]
  [InlineData(-23 * 60, false)]
  [InlineData(0, false)]
  public void AFenceOlderThanTheLimitIsTooOld(int minutesFromNow, bool tooOld) =>
    KtmbNotPaidRules.TooOld(Now.AddMinutes(minutesFromNow), Now, MaxAge).Should().Be(tooOld);

  [Fact]
  public void TheAgeLimitFollowsTheConfiguredHours()
  {
    KtmbNotPaidRules.TooOld(Now.AddHours(-2), Now, TimeSpan.FromHours(1)).Should().BeTrue();
    KtmbNotPaidRules.TooOld(Now.AddHours(-2), Now, TimeSpan.FromHours(3)).Should().BeFalse();
  }

  [Theory]
  [InlineData(-120, false)]
  [InlineData(-16, false)]
  [InlineData(-15, true)]
  [InlineData(-1, true)]
  [InlineData(0, true)]
  [InlineData(10, true)]
  [InlineData(120, true)]
  public void TheCutoffIsInclusiveAndUsesTheSingaporeDeparture(int minutesAfterDeparture, bool past)
  {
    var now = Departs.AddMinutes(minutesAfterDeparture);
    KtmbNotPaidRules.PastCutoff(TrainDate, TrainTime, now, Buffer).Should().Be(past, $"{minutesAfterDeparture} min after departure");
  }

  [Fact]
  public void TheCutoffIsNotTheUtcClockTime()
  {
    // the 09:00 train is 01:00 UTC: the cutoff is 00:45 UTC, not 08:45 UTC
    KtmbNotPaidRules.PastCutoff(TrainDate, TrainTime, new DateTimeOffset(2026, 12, 20, 0, 44, 59, TimeSpan.Zero), Buffer).Should().BeFalse();
    KtmbNotPaidRules.PastCutoff(TrainDate, TrainTime, new DateTimeOffset(2026, 12, 20, 0, 45, 0, TimeSpan.Zero), Buffer).Should().BeTrue("exactly at the buffer is within it");
    KtmbNotPaidRules.PastCutoff(TrainDate, TrainTime, new DateTimeOffset(2026, 12, 20, 8, 50, 0, TimeSpan.FromHours(8)), Buffer).Should().BeTrue("an offset clock reading is the same instant");
  }

  [Fact]
  public void AZeroBufferStillRefusesADepartedTrain()
  {
    KtmbNotPaidRules.PastCutoff(TrainDate, TrainTime, Departs.AddSeconds(1), TimeSpan.Zero).Should().BeTrue();
    KtmbNotPaidRules.PastCutoff(TrainDate, TrainTime, Departs.AddSeconds(-1), TimeSpan.Zero).Should().BeFalse();
  }

  [Fact]
  public void ThePastCutoffRefusalIsA409WithItsCode() =>
    KtmbNotPaidRules.PastCutoffRefusal().Should().Match<BookingSubmitException>(e => e.Status == 409 && e.Code == "past_cutoff");

  [Fact]
  public void TheProofReadsTheWireFieldNamesTinSends()
  {
    var json = """
      {"walletBeforeCents":10000,"walletAfterCents":10000,"fareCents":3500,"otherDebitsCents":0,
       "readingAt":"2026-12-19T11:55:00Z","holdExpiresAt":"2026-12-19T11:00:00Z","cleanScans":3,
       "firstCleanScanAt":"2026-12-19T11:20:00+00:00","lastCleanScanAt":"2026-12-19T19:50:00+08:00"}
      """;
    var proof = JsonSerializer.Deserialize<KtmbNotPaidProof>(json)!;
    proof.WalletBeforeCents.Should().Be(10_000);
    proof.CleanScans.Should().Be(3);
    proof.LastCleanScanAt.Should().Be(Now.AddMinutes(-10));
    proof.Problem(PayStarted, Now).Should().BeNull();
  }

  [Theory]
  [InlineData("walletBeforeCents")]
  [InlineData("walletAfterCents")]
  [InlineData("fareCents")]
  [InlineData("otherDebitsCents")]
  [InlineData("readingAt")]
  [InlineData("holdExpiresAt")]
  [InlineData("cleanScans")]
  [InlineData("firstCleanScanAt")]
  [InlineData("lastCleanScanAt")]
  public void EveryProofFieldIsRequired(string field)
  {
    var node = JsonSerializer.SerializeToElement(Proof());
    var without = node.EnumerateObject().Where(p => p.Name != field).ToDictionary(p => p.Name, p => p.Value);
    var act = () => JsonSerializer.Deserialize<KtmbNotPaidProof>(JsonSerializer.Serialize(without));
    act.Should().Throw<JsonException>();
  }

  // ------------------------------------------------------------------ the state it may reopen

  private static readonly Guid Attempt = Guid.NewGuid();
  private static readonly Guid Token = Guid.NewGuid();

  private static BookingPrincipal Row(Func<BookingPrincipal, BookingPrincipal>? change = null)
  {
    var b = BuyingHarness.MakeBooking(BookStatus.Recovering, 10, null).Principal with
    {
      SlotOptions = [new TimeOnly(8, 30), new TimeOnly(9, 0)], LastSlotTime = new TimeOnly(9, 0),
      BuyAttemptId = Attempt, PayStartedAt = PayStarted, PayToken = Token,
    };
    return change == null ? b : change(b);
  }

  [Fact]
  public void ARecoveringFencedFeatureRowOfThatAttemptAndTokenMayBeReopened() =>
    KtmbNotPaidRules.CheckState(Row(), Attempt, Token).IsSuccess().Should().BeTrue();

  [Fact]
  public void AFencedPartyRowWithoutSlotOptionsIsAFeatureRowToo() =>
    KtmbNotPaidRules.CheckState(Row(b => b with { SlotOptions = null, PartyId = Guid.NewGuid() }), Attempt, Token)
      .IsSuccess().Should().BeTrue();

  public static TheoryData<string, Func<BookingPrincipal, BookingPrincipal>, Guid, Guid> StaleRows()
  {
    var data = new TheoryData<string, Func<BookingPrincipal, BookingPrincipal>, Guid, Guid>
    {
      { "ordinary row", b => b with { SlotOptions = null, PartyId = null }, Attempt, Token },
      { "booking number set", b => b with { Complete = b.Complete with { BookingNumber = "BK1" } }, Attempt, Token },
      { "another attempt asked", b => b, Guid.NewGuid(), Token },
      { "another attempt on the row", b => b with { BuyAttemptId = Guid.NewGuid() }, Attempt, Token },
      { "no attempt on the row", b => b with { BuyAttemptId = null }, Attempt, Token },
      { "fence not started", b => b with { PayStartedAt = null }, Attempt, Token },
      { "another token", b => b, Attempt, Guid.NewGuid() },
      { "no token on the row", b => b with { PayToken = null }, Attempt, Token },
      { "empty attempt", b => b, Guid.Empty, Token },
      { "empty token", b => b with { PayToken = null }, Attempt, Guid.Empty },
    };
    foreach (var status in Enum.GetValues<BookStatus>().Where(s => s != BookStatus.Recovering))
      data.Add("status " + status, b => b with { Status = b.Status with { Status = status } }, Attempt, Token);
    return data;
  }

  [Theory]
  [MemberData(nameof(StaleRows))]
  public void AnyOtherStateIsStale(string why, Func<BookingPrincipal, BookingPrincipal> change, Guid attempt, Guid token)
  {
    why.Should().NotBeEmpty();
    var r = KtmbNotPaidRules.CheckState(Row(change), attempt, token);
    r.FailureOrDefault().Should().BeOfType<BookingSubmitException>().Which.Should().Match<BookingSubmitException>(
      e => e.Code == "stale" && e.Status == 409, why);
  }

  // ------------------------------------------------------------------ the service flow around a repository

  private static (BookingService Service, BookingRepoProxy Repo) Rig(Func<BookingPrincipal, BookingPrincipal>? change = null)
  {
    var booking = BuyingHarness.MakeBooking(BookStatus.Recovering, 10, null);
    booking = booking with { Principal = Row(change) with { Id = booking.Principal.Id } };
    var proxy = BookingRepoProxy.Make(booking, out var repo);
    // no card settlement: BeginCardVoid has nothing to claim and the void is a no-op
    var service = new BookingService(repo, null!, null!, null!, new PassThroughTx(), null!, null!, null!, null!,
      null!, null!, null!, null!, NullLogger<BookingService>.Instance);
    return (service, proxy);
  }

  [Fact]
  public async Task AReopenedRowGoesBackToPendingThroughTheRowUpdate()
  {
    var (service, repo) = Rig();
    var result = await service.KtmbNotPaid(repo.Booking!.Principal.Id, Attempt, Token, Proof(), Buffer, MaxAge);
    result.IsSuccess().Should().BeTrue(result.FailureOrDefault()?.ToString());
    repo.ResolveCalls.Should().Be(1);
    repo.UpdateCalls.Should().Be(1, "the one status write is what commits the CDC outbox row for a feature row");
    repo.LastStatus.Should().Be(BookStatus.Pending);
    result.Get()!.Status.Status.Should().Be(BookStatus.Pending);
  }

  [Fact]
  public async Task AStaleRowIsRefusedBeforeAnythingIsWritten()
  {
    var (service, repo) = Rig(b => b with { PayToken = Guid.NewGuid() });
    var result = await service.KtmbNotPaid(repo.Booking!.Principal.Id, Attempt, Token, Proof(), Buffer, MaxAge);
    result.FailureOrDefault().Should().BeOfType<BookingSubmitException>().Which.Code.Should().Be("stale");
    repo.ResolveCalls.Should().Be(0);
    repo.UpdateCalls.Should().Be(0);
  }

  [Theory]
  [InlineData("evidence_exists", 409)]
  [InlineData("invalid_proof", 400)]
  [InlineData("past_cutoff", 409)]
  public async Task ARefusedResolutionLeavesTheStatusAlone(string code, int status)
  {
    var (service, repo) = Rig();
    repo.ResolveResult = new BookingSubmitException(status, code, "refused");
    var result = await service.KtmbNotPaid(repo.Booking!.Principal.Id, Attempt, Token, Proof(), Buffer, MaxAge);
    result.FailureOrDefault().Should().BeOfType<BookingSubmitException>().Which.Code.Should().Be(code);
    repo.UpdateCalls.Should().Be(0);
  }

  [Fact]
  public async Task AnUnknownBookingIsNotFound()
  {
    var proxy = BookingRepoProxy.Make(null, out var repo);
    var service = new BookingService(repo, null!, null!, null!, new PassThroughTx(), null!, null!, null!, null!,
      null!, null!, null!, null!, NullLogger<BookingService>.Instance);
    var result = await service.KtmbNotPaid(Guid.NewGuid(), Attempt, Token, Proof(), Buffer, MaxAge);
    result.IsFailure().Should().BeTrue();
    proxy.ResolveCalls.Should().Be(0);
  }

  // ------------------------------------------------------------------ the HTTP contract

  private static readonly object Body = new
  {
    walletBeforeCents = 10_000L, walletAfterCents = 10_000L, fareCents = 3_500L, otherDebitsCents = 0L,
    readingAt = Now.AddMinutes(-5), holdExpiresAt = Now.AddMinutes(-60), cleanScans = 3,
    firstCleanScanAt = Now.AddMinutes(-40), lastCleanScanAt = Now.AddMinutes(-10),
  };

  private static Action<IServiceCollection> Flag(bool on) =>
    s => s.Configure<App.StartUp.Options.BookingOption>(o =>
    {
      o.KtmbNotPaidEnabled = on;
      o.KtmbNotPaidDepartureBufferMinutes = 40;
      o.KtmbNotPaidMaxHours = 36;
    });

  private static string NotPaidRoute(Guid id, Guid attempt, Guid token) =>
    $"/api/v1/Booking/machine/ktmb-not-paid/{id}?attemptId={attempt}&payToken={token}";

  [Fact]
  public void TheFlagDefaultsToOffInCodeAndInTheSettingsFile()
  {
    new App.StartUp.Options.BookingOption().KtmbNotPaidEnabled.Should().BeFalse();
    new App.StartUp.Options.BookingOption().KtmbNotPaidDepartureBufferMinutes.Should().Be(15);
    new App.StartUp.Options.BookingOption().KtmbNotPaidMaxHours.Should().Be(24);
    var yaml = new ConfigurationBuilder()
      .AddYamlFile(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "App", "Config", "settings.yaml")).Build();
    yaml["Booking:KtmbNotPaidEnabled"].Should().Be("false");
    yaml["Booking:KtmbNotPaidDepartureBufferMinutes"].Should().Be("15");
    yaml["Booking:KtmbNotPaidMaxHours"].Should().Be("24");
    var charts = new[] { "api_chart", "migration_chart" }.Select(c => new ConfigurationBuilder()
      .AddYamlFile(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "infra", c, "app", "settings.yaml")).Build());
    foreach (var chart in charts)
    {
      chart["Booking:KtmbNotPaidEnabled"].Should().Be("false");
      chart["Booking:KtmbNotPaidDepartureBufferMinutes"].Should().Be("15");
      chart["Booking:KtmbNotPaidMaxHours"].Should().Be("24");
    }
  }

  [Fact]
  public async Task WithTheFlagOffItIs409FeatureDisabledAndNothingReachesTheService()
  {
    var service = Stub<IBookingService>.Make(out var stub);
    await using var host = await PiiHost.StartWithConfiguration(Flag(false), service);
    var (status, body, raw, _) = await host.Send(HttpMethod.Post, NotPaidRoute(Guid.NewGuid(), Attempt, Token),
      "tin-worker", "tin", Body);
    status.Should().Be(409, raw);
    raw.Should().Contain("feature_disabled");
    stub.Calls.Should().BeEmpty();
    body.ValueKind.Should().NotBe(JsonValueKind.Undefined);
  }

  [Fact]
  public async Task WithTheFlagOnTheProofAndTheIdsReachTheServiceAndTheRowComesBack()
  {
    var id = Guid.NewGuid();
    var service = Stub<IBookingService>.Make(out var stub);
    KtmbNotPaidProof? seen = null;
    stub.Handlers[nameof(IBookingService.KtmbNotPaid)] = args =>
    {
      args[0].Should().Be(id);
      args[1].Should().Be(Attempt);
      args[2].Should().Be(Token);
      seen = (KtmbNotPaidProof)args[3]!;
      args[4].Should().Be(TimeSpan.FromMinutes(40), "the configured buffer is passed to the service");
      args[5].Should().Be(TimeSpan.FromHours(36), "the configured maximum age is passed to the service");
      var pending = BuyingHarness.MakeBooking(BookStatus.Pending, 10, null).Principal with { Id = id };
      return Task.FromResult(((BookingPrincipal?)pending).ToResult());
    };
    await using var host = await PiiHost.StartWithConfiguration(Flag(true), service);
    var (status, body, raw, _) = await host.Send(HttpMethod.Post, NotPaidRoute(id, Attempt, Token),
      "tin-worker", "tin", Body);
    status.Should().Be(200, raw);
    body.GetProperty("id").GetGuid().Should().Be(id);
    seen!.FareCents.Should().Be(3_500);
    seen.CleanScans.Should().Be(3);
    seen.LastCleanScanAt.Should().Be(Now.AddMinutes(-10));
  }

  [Theory]
  [InlineData("stale", 409)]
  [InlineData("evidence_exists", 409)]
  [InlineData("past_cutoff", 409)]
  [InlineData("invalid_proof", 400)]
  public async Task TheDomainRefusalsKeepTheirStatusAndCode(string code, int expected)
  {
    var service = Stub<IBookingService>.Make(out var stub);
    stub.Handlers[nameof(IBookingService.KtmbNotPaid)] = _ =>
      Task.FromResult((Result<BookingPrincipal?>)new BookingSubmitException(expected, code, "refused"));
    await using var host = await PiiHost.StartWithConfiguration(Flag(true), service);
    var (status, _, raw, _) = await host.Send(HttpMethod.Post, NotPaidRoute(Guid.NewGuid(), Attempt, Token),
      "tin-worker", "tin", Body);
    status.Should().Be(expected, raw);
    raw.Should().Contain(code);
  }

  [Fact]
  public async Task AnUnknownBookingIs404()
  {
    var service = Stub<IBookingService>.Make(out var stub);
    stub.Handlers[nameof(IBookingService.KtmbNotPaid)] = _ =>
      Task.FromResult(((BookingPrincipal?)null).ToResult());
    await using var host = await PiiHost.StartWithConfiguration(Flag(true), service);
    var (status, _, raw, _) = await host.Send(HttpMethod.Post, NotPaidRoute(Guid.NewGuid(), Attempt, Token),
      "tin-worker", "tin", Body);
    status.Should().Be(404, raw);
  }

  [Theory]
  [InlineData("admin")]
  [InlineData("")]
  public async Task OnlyTinMayResolveAndRecordAndReadTheAttempt(string roles)
  {
    var service = Stub<IBookingService>.Make(out var stub);
    await using var host = await PiiHost.StartWithConfiguration(Flag(true), service);
    var id = Guid.NewGuid();
    var calls = new[]
    {
      (HttpMethod.Post, NotPaidRoute(id, Attempt, Token), (object?)Body),
      (HttpMethod.Post, $"/api/v1/Booking/machine/payment-check/{id}?attemptId={Attempt}",
        new { outcome = "waiting", reason = "x", detail = new { } }),
      (HttpMethod.Get, $"/api/v1/Booking/machine/payment-check/{id}?attemptId={Attempt}", null),
    };
    foreach (var (method, route, json) in calls)
    {
      var (status, _, raw, _) = await host.Send(method, route, "someone", roles, json);
      status.Should().BeOneOf([401, 403], raw);
    }
    stub.Calls.Should().BeEmpty();
  }

  [Fact]
  public async Task TheHistoryRouteIsAdminOnly()
  {
    var service = Stub<IBookingService>.Make(out var stub);
    stub.Handlers[nameof(IBookingService.PaymentChecks)] = _ =>
      Task.FromResult(((IReadOnlyList<BookingPaymentCheck>)[]).ToResult());
    await using var host = await PiiHost.Start(service);
    var route = $"/api/v1/Booking/{Guid.NewGuid()}/payment-checks";
    (await host.Send(HttpMethod.Get, route, "tin-worker", "tin")).Status.Should().BeOneOf([401, 403]);
    (await host.Send(HttpMethod.Get, route, "someone", "")).Status.Should().BeOneOf([401, 403]);
    stub.Calls.Should().BeEmpty();
    (await host.Send(HttpMethod.Get, route, "operator", "admin")).Status.Should().Be(200);
  }

  [Theory]
  [InlineData("")]
  [InlineData("&attemptId=not-a-guid")]
  public async Task TheIdsAreRequiredOnTheQuery(string suffix)
  {
    var service = Stub<IBookingService>.Make(out var stub);
    await using var host = await PiiHost.StartWithConfiguration(Flag(true), service);
    var id = Guid.NewGuid();
    foreach (var route in new[]
    {
      $"/api/v1/Booking/machine/ktmb-not-paid/{id}?payToken={Token}{suffix}",
      $"/api/v1/Booking/machine/ktmb-not-paid/{id}?attemptId={Attempt}",
      $"/api/v1/Booking/machine/ktmb-not-paid/{id}?attemptId=x&payToken={Token}",
    })
      (await host.Send(HttpMethod.Post, route, "tin-worker", "tin", Body)).Status.Should().Be(400, route);
    var (status, _, raw, _) = await host.Send(HttpMethod.Get, $"/api/v1/Booking/machine/payment-check/{id}", "tin-worker", "tin");
    status.Should().Be(400, raw);
    stub.Calls.Should().BeEmpty();
  }

  [Theory]
  [InlineData("""{"walletBeforeCents":1}""")]
  [InlineData("[]")]
  [InlineData("\"x\"")]
  [InlineData("null")]
  [InlineData("""{"walletBeforeCents":"10000","walletAfterCents":10000,"fareCents":3500,"otherDebitsCents":0,"readingAt":"2026-12-19T11:55:00Z","holdExpiresAt":"2026-12-19T11:00:00Z","cleanScans":3,"firstCleanScanAt":"2026-12-19T11:20:00Z","lastCleanScanAt":"2026-12-19T11:50:00Z"}""")]
  [InlineData("""{"walletBeforeCents":10000,"walletAfterCents":10000,"fareCents":3500,"otherDebitsCents":0,"readingAt":"yesterday","holdExpiresAt":"2026-12-19T11:00:00Z","cleanScans":3,"firstCleanScanAt":"2026-12-19T11:20:00Z","lastCleanScanAt":"2026-12-19T11:50:00Z"}""")]
  public async Task AMissingOrMistypedProofFieldIsTheCodedInvalidProofBeforeTheService(string body)
  {
    var service = Stub<IBookingService>.Make(out var stub);
    await using var host = await PiiHost.StartWithConfiguration(Flag(true), service);
    var (status, _, raw, _) = await host.Send(HttpMethod.Post, NotPaidRoute(Guid.NewGuid(), Attempt, Token),
      "tin-worker", "tin", JsonDocument.Parse(body).RootElement);
    status.Should().Be(400, raw);
    raw.Should().Contain("invalid_proof");
    stub.Calls.Should().BeEmpty();
  }

  [Fact]
  public async Task WithTheFlagOffEvenAnInvalidBodyIs409FeatureDisabled()
  {
    var service = Stub<IBookingService>.Make(out var stub);
    await using var host = await PiiHost.StartWithConfiguration(Flag(false), service);
    var (status, _, raw, _) = await host.Send(HttpMethod.Post, NotPaidRoute(Guid.NewGuid(), Attempt, Token),
      "tin-worker", "tin", JsonDocument.Parse("""{"walletBeforeCents":"x"}""").RootElement);
    status.Should().Be(409, raw);
    raw.Should().Contain("feature_disabled");
    stub.Calls.Should().BeEmpty();
  }

  [Fact]
  public async Task APaymentCheckIsCreatedWithTheRowAndItsDetailAsTinReadsItBack()
  {
    var id = Guid.NewGuid();
    var attempt = Guid.NewGuid();
    var service = Stub<IBookingService>.Make(out var stub);
    BookingPaymentCheckRequest? seen = null;
    stub.Handlers[nameof(IBookingService.RecordPaymentCheck)] = args =>
    {
      args[0].Should().Be(id);
      args[1].Should().Be(attempt);
      seen = (BookingPaymentCheckRequest)args[2]!;
      return Task.FromResult(new BookingPaymentCheck(Guid.NewGuid(), id, attempt, Now, seen.Outcome!, seen.Reason!, seen.Detail).ToResult());
    };
    stub.Handlers[nameof(IBookingService.PaymentChecks)] = args =>
    {
      args[0].Should().Be(id);
      args[1].Should().Be(attempt);
      return Task.FromResult(((IReadOnlyList<BookingPaymentCheck>)[
        new(Guid.NewGuid(), id, attempt, Now, "waiting", "ktmb_wallet_polled", JsonDocument.Parse("""{"n":1}""").RootElement.Clone())]).ToResult());
    };
    await using var host = await PiiHost.Start(service);
    var (status, body, raw, _) = await host.Send(HttpMethod.Post,
      $"/api/v1/Booking/machine/payment-check/{id}?attemptId={attempt}", "tin-worker", "tin",
      JsonDocument.Parse("""{"outcome":"waiting","reason":"ktmb_wallet_polled","detail":{"walletCents":1000,"nested":{"a":[1,2]}}}""").RootElement);
    status.Should().Be(201, raw);
    seen!.Outcome.Should().Be("waiting");
    seen.Detail.GetProperty("nested").GetProperty("a").GetArrayLength().Should().Be(2);
    body.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(
      "id", "bookingId", "attemptId", "checkedAt", "outcome", "reason", "detail");
    body.GetProperty("bookingId").GetGuid().Should().Be(id);
    body.GetProperty("attemptId").GetGuid().Should().Be(attempt);
    body.GetProperty("checkedAt").GetDateTimeOffset().Should().Be(Now);
    body.GetProperty("detail").GetProperty("walletCents").GetInt32().Should().Be(1000);

    var get = await host.Send(HttpMethod.Get, $"/api/v1/Booking/machine/payment-check/{id}?attemptId={attempt}", "tin-worker", "tin");
    get.Status.Should().Be(200, get.Raw);
    get.Body.GetArrayLength().Should().Be(1);
    get.Body[0].GetProperty("detail").GetProperty("n").GetInt32().Should().Be(1);
  }

  [Theory]
  [InlineData("""{"outcome":"waiting","reason":"x"}""")]
  [InlineData("""{"reason":"x","detail":{}}""")]
  [InlineData("""{"outcome":123,"reason":"x","detail":{}}""")]
  [InlineData("""{"outcome":"waiting","reason":["x"],"detail":{}}""")]
  [InlineData("""{"outcome":"waiting","reason":"x","detail":"text"}""")]
  [InlineData("""{"outcome":"waiting","reason":"x","detail":[]}""")]
  [InlineData("[]")]
  [InlineData("null")]
  public async Task APaymentCheckWithAMissingOrMistypedFieldIsTheCodedInvalidPaymentCheckBeforeTheService(string payload)
  {
    var service = Stub<IBookingService>.Make(out var stub);
    await using var host = await PiiHost.Start(service);
    var (status, _, raw, _) = await host.Send(HttpMethod.Post,
      $"/api/v1/Booking/machine/payment-check/{Guid.NewGuid()}?attemptId={Guid.NewGuid()}", "tin-worker", "tin",
      JsonDocument.Parse(payload).RootElement);
    status.Should().Be(400, raw);
    raw.Should().Contain("invalid_payment_check");
    stub.Calls.Should().BeEmpty();
  }
}
