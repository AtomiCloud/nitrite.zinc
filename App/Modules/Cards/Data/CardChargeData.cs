using System.ComponentModel.DataAnnotations;
using App.Modules.Bookings.Data;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Cards.Data;

// CARD-V1 section 2.5: one row per authorisation attempt. State: 0 Authorizing,
// 1 Authorized, 2 Declined, 3 Unknown, 4 Voided, 5 Capturing, 6 Captured,
// 7 CaptureFailed, 8 Refunded, 9 Voiding. A unique partial index keeps at most ONE live
// (0, 1, 3, 5, 6) row per booking, so a booking can never be authorised twice.
public class CardChargeData
{
  public Guid Id { get; set; }

  public Guid BookingId { get; set; }

  public BookingData? Booking { get; set; }

  public Guid SavedCardId { get; set; }

  public SavedCardData? SavedCard { get; set; }

  [MaxLength(128)]
  public string UserId { get; set; } = string.Empty;

  // the booking's frozen total, SGD
  [Precision(16, 8)]
  public decimal Amount { get; set; }

  // gateway intent id, unique once known
  [MaxLength(128)]
  public string? IntentId { get; set; }

  public byte State { get; set; }

  [MaxLength(128)]
  public string? DeclineCode { get; set; }

  [MaxLength(512)]
  public string? DeclineMessage { get; set; }

  [Precision(16, 8)]
  public decimal CapturedAmount { get; set; }

  // when the card-declined email for this charge was sent (throttle: one per user per window)
  public DateTime? DeclineEmailSentAt { get; set; }

  // reconciliation back-off: a charge the gateway could not settle is retried later, not first in line forever
  public DateTime? NextAttemptAt { get; set; }

  public int ReconcileAttempts { get; set; }

  // CaptureFailed only: the gateway hold is still open and must be released
  public bool ReleasePending { get; set; }

  public DateTime CreatedAt { get; set; }

  public DateTime UpdatedAt { get; set; }
}
