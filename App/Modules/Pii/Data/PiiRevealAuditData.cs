using System.ComponentModel.DataAnnotations;

namespace App.Modules.Pii.Data;

// One staff attempt to unmask a customer's personal data, append-only: a
// database trigger rejects UPDATE and DELETE. Holds ids and the staff
// username only, never customer personal data. SubjectUserId has no foreign
// key on purpose — an attempt on an unknown id is recorded too, and the row
// must outlive the user.
public class PiiRevealAuditData
{
  public Guid Id { get; set; }

  public DateTime CreatedAt { get; set; }

  [MaxLength(128)]
  public string ActorUserId { get; set; } = string.Empty;

  [MaxLength(256)]
  public string ActorUsername { get; set; } = string.Empty;

  [MaxLength(128)]
  public string SubjectUserId { get; set; } = string.Empty;

  // a reason CODE (fixed set), never free text
  [MaxLength(64)]
  public string Reason { get; set; } = string.Empty;

  // optional operator text; stored for the record, never returned by the list
  [MaxLength(200)]
  public string? Note { get; set; }

  // Domain.Pii.PiiRevealOutcome
  public byte Outcome { get; set; }

  [MaxLength(64)]
  public string? RequesterIp { get; set; }

  // Domain.Pii.PiiAccessKind (0 = username reveal)
  public byte Kind { get; set; }

  // set by the scoped doors (manual payout / booking access)
  public Guid? WithdrawalId { get; set; }

  public Guid? BookingId { get; set; }
}
