using Domain.User;

namespace Domain.Booking;

public enum BookingEmailNotificationType
{
  Completed,
  Cancelled,
  Terminated,
  Refunded,
  Duplicate,
  RequireManualIntervention,

  // the saved card was declined when a seat was found (CARD-V1 section 2.7)
  CardDeclined,

  // the gateway accepted the refund to the saved card (CARD-V1 section 2.6)
  CardRefundSent,

  // a PayNow order was paid: ONE receipt for all its bookings (Booking = the first of them)
  PayNowReceipt,
}

// Paid = this booking's whole-cent share of the charge (PayNowAmounts.Allocate); null = Amount + PriorityFee
public record PayNowReceiptLine(BookingRecord Booking, decimal Amount, decimal PriorityFee, decimal? Paid = null);

public record PayNowReceiptDetails
{
  public required Guid OrderId { get; init; }
  public required decimal Total { get; init; }
  public required DateTime PaidAt { get; init; }

  // masked ("+65 ****4567"): an email is not the place for the full number
  public required string PayeePhoneMasked { get; init; }
  public required IReadOnlyList<PayNowReceiptLine> Lines { get; init; }
}

public record BookingEmailNotificationRequest
{
  public required UserPrincipal User { get; init; }
  public required BookingPrincipal Booking { get; init; }
  public required BookingEmailNotificationType Type { get; init; }

  // CardDeclined only: the card, and the signed "I have updated my card" token
  // (null once the card used its one reactivation: the email then has no such button)
  public Domain.Card.SavedCard? Card { get; init; }
  public string? ReactivationToken { get; init; }

  // Terminated / CardRefundSent for a card booking: what goes back to the card
  public decimal? RefundAmount { get; init; }

  // PayNowReceipt only
  public PayNowReceiptDetails? Receipt { get; init; }

  // The reactivation token is a BEARER credential and the card carries gateway ids: neither
  // may ever reach a log line, a trace or an exception message through ToString()/{@Request}.
  protected virtual bool PrintMembers(global::System.Text.StringBuilder builder)
  {
    builder.Append("UserId = ").Append(this.User.Id);
    builder.Append(", BookingId = ").Append(this.Booking.Id);
    builder.Append(", Type = ").Append(this.Type);
    builder.Append(", HasCard = ").Append(this.Card != null);
    builder.Append(", HasReactivationToken = ").Append(this.ReactivationToken != null);
    return true;
  }
}
