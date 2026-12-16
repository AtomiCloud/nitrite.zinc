using System.ComponentModel.DataAnnotations;
using App.Modules.Bookings.Data;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Cards.Data;

// CARD-V1 section 2.6: the refund to the card for ONE booking (unique BookingId).
// Status: 0 Due, 1 Requested, 2 Accepted, 3 Settled, 4 Failed. The gateway request id
// is derived ("ssr_{Id:N}"), so it is unique by construction.
public class CardRefundData
{
  public Guid Id { get; set; }

  public Guid CardChargeId { get; set; }

  public CardChargeData? CardCharge { get; set; }

  public Guid BookingId { get; set; }

  public BookingData? Booking { get; set; }

  [MaxLength(128)]
  public string UserId { get; set; } = string.Empty;

  // total - termination fee (D6), SGD
  [Precision(16, 8)]
  public decimal Amount { get; set; }

  public byte Status { get; set; }

  [MaxLength(128)]
  public string? AirwallexRefundId { get; set; }

  [MaxLength(64)]
  public string? Arn { get; set; }

  [MaxLength(128)]
  public string? FailureReason { get; set; }

  public DateTime? EmailSentAt { get; set; }

  public DateTime? NextAttemptAt { get; set; }

  // when the current wait on a provider refund began, and when it was last alerted (both cleared when the refund moves)
  public DateTime? WaitingSince { get; set; }

  public DateTime? StuckAlertedAt { get; set; }

  public int Attempts { get; set; }

  // the amount this request id sends when part of the entitlement was refunded elsewhere; null = Amount
  [Precision(16, 8)]
  public decimal? RequestedAmount { get; set; }

  // the KTMB-cancellation confirmation (tin's terminator run id + when) that made this refund payable
  [MaxLength(64)]
  public string? KtmbAttemptId { get; set; }

  public DateTime? KtmbConfirmedAt { get; set; }

  // request-id generation: 0 = "ssr_{Id}", n = "ssr_{Id}_{n}" (a new key only after an authoritative failure)
  public int Generation { get; set; }

  public DateTime CreatedAt { get; set; }

  public DateTime UpdatedAt { get; set; }
}
