using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace App.Modules.Bookings.Data;

// The passengers of one submit who must travel on one train (multi-slot plan §7.1). The first member whose buying
// wins on time T pins the party (PinnedTime = T); the pin is recomputed after every member transition and lifted
// only when no member can still hold a ticket on T.
public class BookingPartyData
{
  public Guid Id { get; set; }

  [MaxLength(128)]
  public string UserId { get; set; } = string.Empty;

  public TimeOnly? PinnedTime { get; set; }

  public Guid? PinnedByBookingId { get; set; }

  public DateTime CreatedAt { get; set; }
}

// The ONE database passport guard (multi-slot plan §4.3): a singleton row every zinc replica reads inside its own
// claim / admission transaction, under a shared advisory lock, so the guard does not depend on any pod's config.
// Toggling takes the exclusive lock. Never changed by configuration, only by the admin endpoints.
public class MultiSlotSafetyData
{
  public const int SingletonId = 1;

  [DatabaseGenerated(DatabaseGeneratedOption.None)]
  public int Id { get; set; }

  public bool PassportGuard { get; set; }

  // the identity of the passport-key secret the guard was turned on with (PassportKeyer.Identity); only booking keys
  // stamped with it count. Changes only through guard off (empty drain) -> re-key -> guard on.
  public byte[]? PassportKeyId { get; set; }

  // when the passport-key backfill last reported zero un-keyed protected rows
  public DateTime? PassportBackfillAt { get; set; }

  // when the KtmbTickets ownership backfill last covered every identifier-bearing booking
  public DateTime? TicketBackfillAt { get; set; }

  public DateTime UpdatedAt { get; set; }

  [MaxLength(128)]
  public string? UpdatedBy { get; set; }
}

// Ownership of one KTMB ticket (multi-slot plan §4.3): written under an advisory lock on the ticket key in the same
// transaction as completion / verified evidence, before any capture. A second ORDINARY owner is recorded with
// Ambiguous = true (today's behaviour: never refused); a feature claim with any other owner is refused.
public class KtmbTicketData
{
  public Guid Id { get; set; }

  [MaxLength(128)]
  public string BookingNumber { get; set; } = string.Empty;

  [MaxLength(128)]
  public string TicketNumber { get; set; } = string.Empty;

  public Guid BookingId { get; set; }

  public Guid? AttemptId { get; set; }

  public bool Ambiguous { get; set; }

  public DateTime CreatedAt { get; set; }
}

// Append-only evidence of what KTMB returned for one buy attempt (multi-slot plan §4.4). "verified" = written by the
// holder of the attempt's pay grant; anything else is "observed" and never proof. A database trigger refuses DELETE
// and every UPDATE except the fence sweep flipping Unreconciled from true to false.
public class BookingAttemptEvidenceData
{
  public const string Verified = "verified";
  public const string Observed = "observed";

  public Guid Id { get; set; }

  public Guid BookingId { get; set; }

  public Guid AttemptId { get; set; }

  public Guid? PayToken { get; set; }

  [MaxLength(16)]
  public string Kind { get; set; } = Observed;

  public TimeOnly Train { get; set; }

  [MaxLength(128)]
  public string BookingNumber { get; set; } = string.Empty;

  [MaxLength(128)]
  public string TicketNumber { get; set; } = string.Empty;

  public DateTime CreatedAt { get; set; }

  // stale proof (older attempt, or after staff ended the row): holds the party pin and the passport guard until the
  // fence sweep clears it after the latest requested departure; the evidence row itself is kept forever
  public bool Unreconciled { get; set; }
}

// Append-only audit trail of "did KTMB take our money?" for one buy attempt of a feature row: one line per check tin
// makes, plus the line a proven not-paid resolution writes. A database trigger refuses every UPDATE, DELETE and
// TRUNCATE. The booking cannot be deleted while a line exists (Restrict, like the attempt evidence).
public class BookingPaymentCheckData
{
  public Guid Id { get; set; }

  public Guid BookingId { get; set; }

  public Guid AttemptId { get; set; }

  public DateTime CheckedAt { get; set; }

  [MaxLength(32)]
  public string Outcome { get; set; } = string.Empty;

  [MaxLength(64)]
  public string Reason { get; set; } = string.Empty;

  // a JSON object of at most 4096 bytes
  [Column(TypeName = "jsonb")]
  public string Detail { get; set; } = "{}";
}
