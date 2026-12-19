using System.Text.Json;
using CSharp_Result;
using Domain.Booking;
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

  [Fact]
  public async Task TinPayloadBindsAndPostAndGetUseTheSameTicketFieldNames()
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
        captured.BookingNumber, captured.TicketNumber, captured.Kind,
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
    AssertTinFields(Body, attempt);

    var get = await host.Send(HttpMethod.Get,
      $"/api/v1/Booking/machine/attempt-evidence/{id}?attemptId={attempt}", "tin-worker", "tin");
    get.Status.Should().Be(200, get.Raw);
    get.Body.GetArrayLength().Should().Be(1);
    AssertTinFields(get.Body[0], attempt);
  }

  private static void AssertTinFields(JsonElement evidence, Guid attempt)
  {
    evidence.GetProperty("kind").GetString().Should().Be("verified");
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
