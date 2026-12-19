using System.Text.Json.Serialization;
using CSharp_Result;

namespace Domain.Booking;

// A train observation is not proof of which purchase produced a ticket. Only the
// holder of the attempt's grant token can record verified evidence.
public record BookingAttemptEvidence(
  Guid Id,
  Guid BookingId,
  Guid AttemptId,
  [property: JsonPropertyName("time")] TimeOnly Train,
  [property: JsonPropertyName("ktmbBookingNo")] string BookingNumber,
  [property: JsonPropertyName("ktmbTicketNo")] string TicketNumber,
  string Kind,
  DateTimeOffset CreatedAt,
  bool Unreconciled
);

public record BookingAttemptEvidenceRequest(
  [property: JsonPropertyName("time"), JsonRequired] TimeOnly Train,
  [property: JsonPropertyName("ktmbBookingNo")] string BookingNumber,
  [property: JsonPropertyName("ktmbTicketNo")] string TicketNumber,
  string Kind = "observed"
);

public static class MultiSlotBooking
{
  public static bool IsFeature(BookingPrincipal b) => b.SlotOptions != null || b.PartyId != null;

  public static BookingSubmitException Refuse(string code, string message) => new(409, code, message);

  public static Result<int> CheckAttempt(BookingPrincipal b, Guid? attemptId) =>
    attemptId != null && attemptId == b.BuyAttemptId
      ? 0
      : Refuse("stale", "The booking has moved on to another buy attempt");

  public static Result<int> CheckFence(BookingPrincipal b, bool acceptLoss = false) =>
    !IsFeature(b) || b.PayStartedAt == null
    || (acceptLoss && b.Status.Status == BookStatus.RequireManualIntervention)
      ? 0
      : Refuse("pay_started", "This attempt may have reached KTMB and cannot be reopened");

  public static TimeOnly Deadline(BookingPrincipal b) => b.LastSlotTime ?? b.Record.Time;
}
