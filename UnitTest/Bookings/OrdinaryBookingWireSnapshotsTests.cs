using App.Modules.Bookings.API.V1;
using CSharp_Result;
using Domain.Booking;
using Domain.Passenger;
using Domain.Timings;
using UnitTest.Cards;
using UnitTest.Pii;

namespace UnitTest.Bookings;

public class OrdinaryBookingWireSnapshotsTests
{
  private static readonly Guid Id = Guid.Parse("11111111-1111-1111-1111-111111111111");
  private static readonly Guid Attempt = Guid.Parse("22222222-2222-2222-2222-222222222222");

  private static BookingPrincipal Booking(BookStatus status) => new()
  {
    Id = Id, UserId = "u1", CreatedAt = new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero),
    Record = new BookingRecord
    {
      Date = new DateOnly(2026, 7, 20), Time = new TimeOnly(8, 30), Direction = TrainDirection.WToJ,
      Passenger = new PassengerRecord
      { FullName = "Pax", Gender = PassengerGender.M, PassportExpiry = new DateOnly(2030, 1, 1), PassportNumber = "P1" },
    },
    Status = new BookingStatus
    { Status = status, CompletedAt = status == BookStatus.Refunded
      ? new DateTimeOffset(2026, 7, 21, 0, 0, 0, TimeSpan.Zero) : null },
    Complete = new BookingComplete { Ticket = null, BookingNumber = null, TicketNumber = null },
    PaymentMethod = PaymentMethod.Card, PaymentAttemptId = status == BookStatus.Refunded ? null : Attempt,
  };

  [Theory]
  [InlineData("buying", "POST", "Buying", "null")]
  [InlineData("machine/booking", "GET", "Buying", "false")]
  [InlineData("machine/refund", "POST", "Refunded", "null")]
  public async Task OrdinaryCardEndpointKeepsItsOriginalJson(string route, string method, string status,
    string uncertain)
  {
    var state = Enum.Parse<BookStatus>(status);
    var principal = Booking(state) with
    { PaymentAttemptUncertain = uncertain == "false" ? false : null };
    var service = Stub<IBookingService>.Make(out var stub);
    stub.Handlers[nameof(IBookingService.Buying)] = _ =>
      Task.FromResult(((BookingPrincipal?)principal).ToResult());
    stub.Handlers[nameof(IBookingService.MachineGet)] = _ =>
      Task.FromResult(((BookingPrincipal?)principal).ToResult());
    stub.Handlers[nameof(IBookingService.Refund)] = _ => Task.FromResult(principal.ToResult());
    var enricher = Stub<IBookingImageEnricher>.Make(out var enrichment);
    enrichment.Handlers[nameof(IBookingImageEnricher.Enrich)] = args =>
      Task.FromResult(((BookingPrincipalRes)args[0]!).ToResult());
    await using var host = await PiiHost.Start(service, enricher);
    var (Status, Body, Raw, Response) = await host.Send(new HttpMethod(method), $"/api/v1/Booking/{route}/{Id}", "tin-worker", "tin");
    Status.Should().Be(200, Raw);

    // The original card wire fields, order and null handling, with the three
    // pre-existing status/attempt differences spelled out for each endpoint.
    var completed = state == BookStatus.Refunded ? "\"2026-07-21T00:00:00Z\"" : "null";
    var attempt = state == BookStatus.Refunded ? "null" : $"\"{Attempt}\"";
    var expected = "{\"id\":\"11111111-1111-1111-1111-111111111111\",\"userId\":\"u1\","
      + "\"date\":\"20-07-2026\",\"time\":\"08:30:00\",\"direction\":\"WToJ\","
      + "\"passenger\":{\"fullName\":\"Pax\",\"gender\":\"M\",\"passportExpiry\":\"01-01-2030\",\"passportNumber\":\"P1\"},"
      + "\"createdAt\":\"2026-07-01T00:00:00Z\",\"completedAt\":" + completed
      + ",\"ticketLink\":null,\"ticketNo\":null,\"bookingNo\":null,\"status\":\"" + status
      + "\",\"priority\":false,\"recoveryRetries\":0,\"firstRecoveringAt\":null,\"paymentMethod\":\"card\","
      + "\"paymentAttemptId\":" + attempt + ",\"paymentAttemptUncertain\":" + uncertain
      + ",\"paymentAttemptUncertainAt\":null,\"paymentState\":null,\"paymentAmount\":null,"
      + "\"cardBrand\":null,\"cardLast4\":null,\"refundState\":null,\"refundAmount\":null}";
    Raw.Should().Be(expected);
  }
}
