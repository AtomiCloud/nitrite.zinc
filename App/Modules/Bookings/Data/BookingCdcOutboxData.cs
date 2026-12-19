using System.ComponentModel.DataAnnotations;
using System.Transactions;
using App.StartUp.Database;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Bookings.Data;

// No passenger data or foreign key: a committed invalidation must survive any
// later booking deletion. The publisher may deliver more than once.
public sealed class BookingCdcOutboxData
{
  public Guid Id { get; set; }
  public Guid BookingId { get; set; }
  [MaxLength(16)] public string Action { get; set; } = "update";
  public DateTime CreatedAt { get; set; }
  public DateTime AvailableAt { get; set; }
  public int Attempts { get; set; }
}

public static class BookingCdcOutbox
{
  public static void Enqueue(MainDbContext db, Guid bookingId, string action)
  {
    if (Transaction.Current == null && db.Database.CurrentTransaction == null)
      throw new InvalidOperationException("Feature CDC must commit in the booking transaction");
    var pending = db.ChangeTracker.Entries<BookingCdcOutboxData>()
      .FirstOrDefault(e => e.State == EntityState.Added && e.Entity.BookingId == bookingId)?.Entity;
    if (pending != null)
    {
      if (action == "pin") pending.Action = action;
      return;
    }
    var now = DateTime.UtcNow;
    db.BookingCdcOutbox.Add(new BookingCdcOutboxData
    { Id = Guid.NewGuid(), BookingId = bookingId, Action = action, CreatedAt = now, AvailableAt = now });
  }
}
