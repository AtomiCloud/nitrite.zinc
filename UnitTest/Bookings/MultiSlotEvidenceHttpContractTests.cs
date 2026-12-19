using System.Text.Json;
using CSharp_Result;
using Domain;
using Domain.Booking;
using Domain.Passenger;
using Domain.Timings;
using Domain.User;
using UnitTest.Cards;
using UnitTest.Pii;

namespace UnitTest.Bookings;

// The payload is the exact field set emitted by Tin's AttemptEvidenceReq in
// lib/zinc/multislot.go. Exercise MVC binding, authorization and response JSON
// together so the buyer/recoverer contract cannot drift behind a unit mapper.
public class MultiSlotEvidenceHttpContractTests
{
  private const string TinPayload = """
    {"kind":"verified","ktmbBookingNo":"KTMB-BOOKING-1","ktmbTicketNo":"KTMB-TICKET-1","time":"08:30:00","source":"buyer-complete"}
    """;

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task EvidenceRequiresAnExplicitTimeButAcceptsExplicitMidnight(bool supplied)
  {
    var service = Stub<IBookingService>.Make(out var stub);
    stub.Handlers[nameof(IBookingService.RecordAttemptEvidence)] = args =>
    {
      var request = (BookingAttemptEvidenceRequest)args[3]!;
      request.Train.Should().Be(TimeOnly.MinValue);
      return Task.FromResult(new BookingAttemptEvidence(Guid.NewGuid(), (Guid)args[0]!, (Guid)args[1]!,
        request.Train, request.BookingNumber, request.TicketNumber, "observed", DateTimeOffset.UtcNow, false).ToResult());
    };
    await using var host = await PiiHost.Start(service);
    var payload = new Dictionary<string, object>
    { ["ktmbBookingNo"] = "BK", ["ktmbTicketNo"] = "TK", ["kind"] = "observed" };
    if (supplied) payload["time"] = "00:00:00";
    var (status, body, raw, _) = await host.Send(HttpMethod.Post,
      $"/api/v1/Booking/machine/attempt-evidence/{Guid.NewGuid()}?attemptId={Guid.NewGuid()}", "tin-worker", "tin", payload);
    status.Should().Be(supplied ? 200 : 400, raw);
    if (supplied) body.GetProperty("time").GetString().Should().Be("00:00:00");
    else stub.Calls.Should().BeEmpty("omitting the time must not append an observation");
  }

  [Fact]
  public async Task UserHardDeleteReportsRetainedEvidenceAsADomainRefusal()
  {
    var users = Stub<IUserService>.Make(out var stub);
    stub.Handlers[nameof(IUserService.Delete)] = _ => Task.FromResult((Result<Unit?>)
      MultiSlotBooking.Refuse("feature_protected", "Retained booking attempt evidence prevents hard deletion; erase personal data instead"));
    await using var host = await PiiHost.Start(users);
    var (status, _, raw, _) = await host.Send(HttpMethod.Delete, "/api/v1/User/account", "operator", "admin");
    status.Should().Be(409, raw);
    raw.Should().Contain("feature_protected");
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task RecoveryExpiryBindsTinsCommaSeparatedExclusionQueryAndKeepsAbsentBehavior(bool present)
  {
    var first = Guid.NewGuid();
    var second = Guid.NewGuid();
    var service = Stub<IBookingService>.Make(out var stub);
    stub.Handlers[nameof(IBookingService.ExpireRecovery)] = args =>
    {
      if (present)
        ((IReadOnlySet<Guid>)args[1]!).Should().BeEquivalentTo(new[] { first, second });
      else
        args[1].Should().BeNull("an absent exclude parameter keeps the existing sweep");
      return Task.FromResult(((IEnumerable<BookingPrincipal>)[]).ToResult());
    };
    await using var host = await PiiHost.Start(service);
    var query = present ? $"?exclude={first},{second}" : "";
    var (status, body, raw, _) = await host.Send(HttpMethod.Post,
      "/api/v1/Booking/recovery-expire" + query, "tin-worker", "tin");
    status.Should().Be(200, raw);
    body.GetArrayLength().Should().Be(0);
  }

  [Theory]
  [InlineData("?exclude=not-a-guid")]
  [InlineData("?exclude=")]
  [InlineData("?exclude=11111111-1111-1111-1111-111111111111,")]
  [InlineData("?exclude=11111111-1111-1111-1111-111111111111&exclude=22222222-2222-2222-2222-222222222222")]
  [InlineData("over-limit")]
  public async Task RecoveryExpiryRejectsMalformedOrOverLimitExclusionsBeforeCallingTheService(string query)
  {
    var service = Stub<IBookingService>.Make(out var stub);
    await using var host = await PiiHost.Start(service);
    if (query == "over-limit")
      query = "?exclude=" + string.Join(',', Enumerable.Range(0, 151).Select(_ => Guid.NewGuid()));
    var (status, _, raw, _) = await host.Send(HttpMethod.Post,
      "/api/v1/Booking/recovery-expire" + query, "tin-worker", "tin");
    status.Should().Be(400, raw);
    stub.Calls.Should().NotContain(c => c.Name == nameof(IBookingService.ExpireRecovery));
  }

  [Theory]
  [InlineData(150, false, 200)]
  [InlineData(151, false, 400)]
  [InlineData(500, true, 200)]
  [InlineData(501, true, 400)]
  public async Task RecoveryExpiryAcceptsTheWholeProtectedSetWithoutExceedingTheRequestLineLimit(int count, bool json, int expected)
  {
    var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
    var service = Stub<IBookingService>.Make(out var stub);
    stub.Handlers[nameof(IBookingService.ExpireRecovery)] = args =>
    {
      ((IReadOnlySet<Guid>)args[1]!).Should().BeEquivalentTo(ids);
      return Task.FromResult(((IEnumerable<BookingPrincipal>)[]).ToResult());
    };
    await using var host = await PiiHost.Start(service);
    var route = "/api/v1/Booking/recovery-expire" + (json ? "" : "?exclude=" + string.Join(',', ids));
    ("POST " + route + " HTTP/1.1").Length.Should().BeLessThan(8192);
    var (status, _, raw, _) = await host.Send(HttpMethod.Post, route, "tin-worker", "tin",
      json ? new { exclude = ids } : null);
    status.Should().Be(expected, raw);
    if (expected == 400)
      stub.Calls.Should().NotContain(c => c.Name == nameof(IBookingService.ExpireRecovery));
    else
      stub.Calls.Should().ContainSingle(c => c.Name == nameof(IBookingService.ExpireRecovery));
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task RecoveryExpiryRejectsMalformedBodyIdsOrMixedExclusionForms(bool mixed)
  {
    var service = Stub<IBookingService>.Make(out var stub);
    await using var host = await PiiHost.Start(service);
    var route = "/api/v1/Booking/recovery-expire" + (mixed ? "?exclude=" + Guid.NewGuid() : "");
    var (status, _, raw, _) = await host.Send(HttpMethod.Post, route, "tin-worker", "tin",
      new { exclude = new[] { mixed ? Guid.NewGuid().ToString() : "not-a-guid" } });
    status.Should().Be(400, raw);
    stub.Calls.Should().NotContain(c => c.Name == nameof(IBookingService.ExpireRecovery));
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task RecoveryExpiryKeepsLegacyEmptyJsonPostsWithoutAnExclusionSet(bool explicitNull)
  {
    var service = Stub<IBookingService>.Make(out var stub);
    stub.Handlers[nameof(IBookingService.ExpireRecovery)] = args =>
    {
      args[1].Should().BeNull();
      return Task.FromResult(((IEnumerable<BookingPrincipal>)[]).ToResult());
    };
    await using var host = await PiiHost.Start(service);
    var (status, _, raw, _) = await host.Send(HttpMethod.Post, "/api/v1/Booking/recovery-expire", "tin-worker", "tin",
      explicitNull ? new { exclude = (Guid[]?)null } : new { });
    status.Should().Be(200, raw);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task RecoveryExpiryRejectsLiteralJsonNullBeforeAnySweep(bool query)
  {
    var service = Stub<IBookingService>.Make(out var stub);
    await using var host = await PiiHost.Start(service);
    using var payload = JsonDocument.Parse("null");
    var route = "/api/v1/Booking/recovery-expire" + (query ? "?exclude=" + Guid.NewGuid() : "");
    var (status, _, raw, _) = await host.Send(HttpMethod.Post, route, "tin-worker", "tin", payload.RootElement);
    status.Should().Be(400, raw);
    stub.Calls.Should().NotContain(c => c.Name == nameof(IBookingService.ExpireRecovery));
  }

  [Fact]
  public async Task PayingReturnsTheCommittedGrantWithTinsExactFieldNames()
  {
    var id = Guid.NewGuid();
    var attempt = Guid.NewGuid();
    var token = Guid.NewGuid();
    var started = new DateTimeOffset(2026, 12, 19, 8, 0, 0, TimeSpan.Zero);
    var grant = new BookingPrincipal
    {
      Id = id, UserId = "u1", CreatedAt = started,
      Record = new BookingRecord
      {
        Date = new DateOnly(2026, 12, 20), Time = new TimeOnly(8, 30), Direction = TrainDirection.WToJ,
        Passenger = new PassengerRecord
        { FullName = "Pax", Gender = PassengerGender.M, PassportExpiry = new DateOnly(2030, 1, 1), PassportNumber = "P1" },
      },
      Status = new BookingStatus { Status = BookStatus.Buying, CompletedAt = null },
      Complete = new BookingComplete { Ticket = null, BookingNumber = null, TicketNumber = null },
      SlotOptions = [new TimeOnly(8, 30), new TimeOnly(9, 30)],
      BuyAttemptId = attempt, PayToken = token, PayStartedAt = started,
    };
    var service = Stub<IBookingService>.Make(out var stub);
    stub.Handlers[nameof(IBookingService.Paying)] = args =>
    {
      args[0].Should().Be(id);
      args[1].Should().Be(attempt);
      args[2].Should().Be(token);
      return Task.FromResult(((BookingPrincipal?)grant).ToResult());
    };
    await using var host = await PiiHost.Start(service);
    var (status, body, raw, response) = await host.Send(HttpMethod.Post,
      $"/api/v1/Booking/machine/paying/{id}?attemptId={attempt}&payToken={token}", "tin-worker", "tin");
    status.Should().Be(200, raw);
    response.Headers.Location.Should().BeNull("the grant endpoint never redirects");
    body.GetProperty("payStartedAt").GetDateTimeOffset().Should().Be(started);
    body.GetProperty("attemptId").GetGuid().Should().Be(attempt);
    body.GetProperty("payToken").GetGuid().Should().Be(token);
    body.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("payStartedAt", "attemptId", "payToken");
  }

  [Theory]
  [InlineData("verified")]
  [InlineData("observed")]
  public async Task TinPayloadBindsAndPostAndGetUseTheKindActuallyStoredAndTheSameTicketFieldNames(string storedKind)
  {
    var id = Guid.NewGuid();
    var attempt = Guid.NewGuid();
    var token = Guid.NewGuid();
    var service = Stub<IBookingService>.Make(out var stub);
    BookingAttemptEvidenceRequest? captured = null;
    BookingAttemptEvidence? stored = null;
    stub.Handlers[nameof(IBookingService.RecordAttemptEvidence)] = args =>
    {
      args[0].Should().Be(id);
      args[1].Should().Be(attempt);
      args[2].Should().Be(token);
      captured = (BookingAttemptEvidenceRequest)args[3]!;
      stored = new BookingAttemptEvidence(Guid.NewGuid(), id, attempt, captured.Train,
        captured.BookingNumber, captured.TicketNumber, storedKind,
        new DateTimeOffset(2026, 12, 19, 8, 0, 0, TimeSpan.Zero), false);
      return Task.FromResult(stored.ToResult());
    };
    stub.Handlers[nameof(IBookingService.AttemptEvidence)] = args =>
    {
      args[0].Should().Be(id);
      args[1].Should().Be(attempt);
      return Task.FromResult(((IReadOnlyList<BookingAttemptEvidence>)[stored!]).ToResult());
    };
    await using var host = await PiiHost.Start(service);
    using var payload = JsonDocument.Parse(TinPayload);
    var (Status, Body, Raw, Response) = await host.Send(HttpMethod.Post,
      $"/api/v1/Booking/machine/attempt-evidence/{id}?attemptId={attempt}&payToken={token}",
      "tin-worker", "tin", payload.RootElement);
    Status.Should().Be(200, Raw);
    captured.Should().NotBeNull();
    captured!.Train.Should().Be(new TimeOnly(8, 30));
    captured.BookingNumber.Should().Be("KTMB-BOOKING-1");
    captured.TicketNumber.Should().Be("KTMB-TICKET-1");
    captured.Kind.Should().Be("verified");
    AssertTinFields(Body, attempt, storedKind);

    var get = await host.Send(HttpMethod.Get,
      $"/api/v1/Booking/machine/attempt-evidence/{id}?attemptId={attempt}", "tin-worker", "tin");
    get.Status.Should().Be(200, get.Raw);
    get.Body.GetArrayLength().Should().Be(1);
    AssertTinFields(get.Body[0], attempt, storedKind);
  }

  private static void AssertTinFields(JsonElement evidence, Guid attempt, string storedKind)
  {
    evidence.GetProperty("kind").GetString().Should().Be(storedKind);
    evidence.GetProperty("attemptId").GetGuid().Should().Be(attempt);
    evidence.GetProperty("time").GetString().Should().Be("08:30:00");
    evidence.GetProperty("ktmbBookingNo").GetString().Should().Be("KTMB-BOOKING-1");
    evidence.GetProperty("ktmbTicketNo").GetString().Should().Be("KTMB-TICKET-1");
    evidence.TryGetProperty("train", out _).Should().BeFalse();
    evidence.TryGetProperty("bookingNumber", out _).Should().BeFalse();
    evidence.TryGetProperty("ticketNumber", out _).Should().BeFalse();
    evidence.TryGetProperty("payToken", out _).Should().BeFalse();
  }
}
