using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Bookings.Data;

public class BookingSubmissionData
{
  public Guid Id { get; set; }
  [MaxLength(128)] public string UserId { get; set; } = string.Empty;
  [MaxLength(128)] public string IdempotencyKey { get; set; } = string.Empty;
  public int LineCount { get; set; }
  [Precision(16, 8)] public decimal QuotedTotal { get; set; }
  // null for a purchase paid from the wallet
  public Guid? SavedCardId { get; set; }
  // Audit envelope: request hash and public response; never the request/passengers.
  [Column(TypeName = "jsonb")] public string Response { get; set; } = "{}";
  public DateTime CreatedAt { get; set; }
}
