using System.ComponentModel.DataAnnotations;
using App.Modules.Bookings.Data;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.PayNow.Data;

// One PayNow order (Domain.PayNow): ONE PaymentIntent / QR paying for the bookings whose SubmissionId = Id.
// Status: 0 AwaitingPayment, 1 Paid, 2 Expired, 3 Cancelled, 4 LatePaid, 5 RequireManualIntervention.
public class PayNowOrderData
{
  // = the booking submission's id
  public Guid Id { get; set; }

  [MaxLength(128)]
  public string UserId { get; set; } = string.Empty;

  // the quoted total of all lines (ticket + priority fee each)
  [Precision(16, 8)]
  public decimal Amount { get; set; }

  [MaxLength(3)]
  public string Currency { get; set; } = "SGD";

  public byte Status { get; set; }

  [MaxLength(128)]
  public string? IntentId { get; set; }

  // the intent's client secret (Airwallex element fallback); only ever shown to the order's owner
  [MaxLength(1024)]
  public string? ClientSecret { get; set; }

  // EMV PayNow payload
  [MaxLength(1024)]
  public string? QrCode { get; set; }

  [MaxLength(1024)]
  public string? QrPageUrl { get; set; }

  public DateTime ExpiresAt { get; set; }

  public DateTime? PaidAt { get; set; }

  [Precision(16, 8)]
  public decimal? PaidAmount { get; set; }

  // the refund target, snapshotted from the user's PayNow profile when the order was made
  [MaxLength(140)]
  public string PayeeLegalName { get; set; } = string.Empty;

  [MaxLength(16)]
  public string PayeePhone { get; set; } = string.Empty;

  public DateTime? ReceiptEmailSentAt { get; set; }

  // a sender holds the receipt until then (two workers never both send it; a crashed sender's claim runs out)
  public DateTime? ReceiptClaimUntil { get; set; }

  public DateTime? LastCheckedAt { get; set; }

  // an intent made after the order closed (its QR never shown), not yet cancelled at the gateway: the sweep retries it
  [MaxLength(128)]
  public string? OrphanIntentId { get; set; }

  public DateTime CreatedAt { get; set; }

  public DateTime UpdatedAt { get; set; }
}

// What ONE PayNow booking is owed (unique BookingId), sent by PayNow transfer to the order's payee.
// Status: 0 Due, 1 InFlight, 2 Settled, 3 Failed, 4 RequireManualIntervention, 5 ManuallyPaid.
// The gateway request id is derived ("ssp_{Id:N}", "_{Generation}" after an authoritative failure).
public class PayNowRefundData
{
  public Guid Id { get; set; }

  public Guid BookingId { get; set; }

  public BookingData? Booking { get; set; }

  public Guid OrderId { get; set; }

  public PayNowOrderData? Order { get; set; }

  [MaxLength(128)]
  public string UserId { get; set; } = string.Empty;

  [Precision(16, 8)]
  public decimal Amount { get; set; }

  public byte Reason { get; set; }

  public byte Status { get; set; }

  [MaxLength(140)]
  public string PayeeLegalName { get; set; } = string.Empty;

  [MaxLength(16)]
  public string PayeePhone { get; set; } = string.Empty;

  public int Generation { get; set; }

  [MaxLength(128)]
  public string? TransferId { get; set; }

  [MaxLength(256)]
  public string? FailureReason { get; set; }

  public int Attempts { get; set; }

  public DateTime? EmailSentAt { get; set; }

  // when the refund may be sent: at once for a booking that never got a ticket; for a Terminated one, when KTMB
  // confirmed the cancellation. null = not yet payable.
  public DateTime? PayableAt { get; set; }

  // back-off: the sender leaves it alone until then
  public DateTime? NextAttemptAt { get; set; }

  public DateTime? SettledAt { get; set; }

  // admin "paid by hand": the bank reference of that payment
  [MaxLength(128)]
  public string? ManualReference { get; set; }

  // when this generation's first payout create was attempted (reset with each new generation)
  public DateTime? SendingSince { get; set; }

  // the claiming worker owns its payout create until then (nobody else decides "not found" before)
  public DateTime? SendingUntil { get; set; }

  // bumped by every change; every transition is guarded on it (fencing)
  public int Version { get; set; }

  // a sender holds the refund email until then (two sweepers never both send it)
  public DateTime? EmailClaimUntil { get; set; }

  public DateTime CreatedAt { get; set; }

  public DateTime UpdatedAt { get; set; }
}
