using App.Utility;
using Domain.Passenger;
using Domain.Pii;

namespace App.Modules.Pii.API.V1;

public static class PiiMapper
{
  // the only accepted spellings of a kind: names, never numbers
  public static readonly string[] KindNames = Enum.GetNames<PiiAccessKind>();

  public static RevealedBookingPassengerRes ToRevealed(this PassengerRecord p) =>
    new(p.FullName, p.PassportNumber, p.PassportExpiry.ToStandardDateFormat());

  public static RevealedPassengerRes ToRes(this PassengerPrincipal p) =>
    new(
      p.Id,
      p.Record.FullName,
      p.Record.PassportNumber,
      p.Record.PassportExpiry.ToStandardDateFormat()
    );

  public static PiiRevealRes ToRes(this PiiReveal r, IReadOnlyDictionary<Guid, string?> ticketLinks) =>
    new(
      r.SubjectUserId,
      r.RevealedAt,
      r.ExpiresAt,
      r.Email,
      r.Passengers.Select(p => p.ToRes()).ToArray(),
      r.Bookings
        .Select(b => new RevealedBookingRes(
          b.BookingId,
          [b.Passenger.ToRevealed()],
          ticketLinks.GetValueOrDefault(b.BookingId)
        ))
        .ToArray(),
      r.BookingsTruncated,
      r.PayNow == null ? null : new RevealedPayNowRes(r.PayNow.LegalName, r.PayNow.Phone, r.PayNow.UpdatedAt)
    );

  public static PiiAuditRowRes ToRes(this PiiRevealAudit a) =>
    new(
      a.Id,
      a.Record.ActorUserId,
      a.Record.ActorUsername,
      a.Record.SubjectUserId,
      a.Record.Reason,
      a.Record.Outcome.ToString(),
      a.CreatedAt,
      a.Record.Kind.ToString(),
      a.Record.WithdrawalId,
      a.Record.BookingId
    );

  public static PiiAuditSearch ToDomain(this PiiAuditQuery q) =>
    new()
    {
      SubjectUserId = string.IsNullOrWhiteSpace(q.SubjectUserId) ? null : q.SubjectUserId.Trim(),
      ActorUserId = string.IsNullOrWhiteSpace(q.ActorUserId) ? null : q.ActorUserId.Trim(),
      Kind = KindNames.FirstOrDefault(n => string.Equals(n, q.Kind, StringComparison.OrdinalIgnoreCase)) is { } name
        ? Enum.Parse<PiiAccessKind>(name)
        : null,
      From = AsUtc(q.From),
      To = AsUtc(q.To),
      Page = q.Page ?? 1,
      PageSize = PiiRevealPolicy.PageSize,
    };

  private static DateTime? AsUtc(DateTime? value) =>
    value switch
    {
      null => null,
      { Kind: DateTimeKind.Unspecified } v => DateTime.SpecifyKind(v, DateTimeKind.Utc),
      { } v => v.ToUniversalTime(),
    };
}

public static class PiiScopedMapper
{
  public static PayoutDetailsRes ToRes(this PiiPayoutDetails d) =>
    new(d.WithdrawalId, d.UserId, d.PayNowNumber, d.Status, d.RevealedAt, d.ExpiresAt);

  public static PiiBookingPurpose ToPurpose(this string purpose) =>
    purpose switch
    {
      "manual_intervention" => PiiBookingPurpose.ManualIntervention,
      "ticket_repair" => PiiBookingPurpose.TicketRepair,
      _ => PiiBookingPurpose.TerminateRefund,
    };

  public static BookingPiiAccessRes ToRes(this PiiBookingAccess a, string? ticketLink) =>
    new(
      a.BookingId,
      a.UserId,
      a.Status,
      PiiScopedAccessService.Snake(a.Purpose),
      a.Passenger.ToRevealed(),
      ticketLink,
      a.RevealedAt,
      a.ExpiresAt
    );
}
