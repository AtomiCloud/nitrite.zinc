using App.StartUp.Database;
using CSharp_Result;
using Domain.Booking;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Bookings.Data;

public class BookingCancellationRepository(MainDbContext db, TimeProvider clock, ILogger<BookingCancellationRepository> logger)
  : IBookingCancellationOutbox
{
  private DateTime Now => clock.GetUtcNow().UtcDateTime;

  public async Task<Result<Unit>> Record(Guid bookingId)
  {
    try
    {
      var now = this.Now;
      await db.Database.ExecuteSqlRawAsync(
        "INSERT INTO \"BookingCancellations\" (\"Id\", \"CreatedAt\", \"Publishes\") VALUES ({0}, {1}, 0) ON CONFLICT (\"Id\") DO NOTHING",
        bookingId,
        now
      );
      return new Unit();
    }
    catch (Exception e)
    {
      logger.LogError("Failed to record the cancellation request ({Type})", e.GetType().Name);
      return e;
    }
  }

  public async Task<Result<Unit>> Confirm(Guid bookingId)
  {
    try
    {
      var now = this.Now;
      await db
        .BookingCancellations.Where(x => x.Id == bookingId && x.ConfirmedAt == null)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.ConfirmedAt, now));
      return new Unit();
    }
    catch (Exception e)
    {
      logger.LogError("Failed to confirm the cancellation request ({Type})", e.GetType().Name);
      return e;
    }
  }

  public async Task<Result<Unit>> Published(Guid bookingId)
  {
    try
    {
      var now = this.Now;
      var cur = await db.BookingCancellations.AsNoTracking().Where(x => x.Id == bookingId).Select(x => x.Publishes).FirstOrDefaultAsync();
      // 10 min, doubling, never more than 6 h apart
      var next = now.AddMinutes(Math.Min(10 * Math.Pow(2, Math.Min(cur, 6)), 360));
      await db
        .BookingCancellations.Where(x => x.Id == bookingId && x.ConfirmedAt == null)
        .ExecuteUpdateAsync(s =>
          s.SetProperty(x => x.Publishes, x => x.Publishes + 1).SetProperty(x => x.LastPublishedAt, now).SetProperty(x => x.NextPublishAt, next)
        );
      return new Unit();
    }
    catch (Exception e)
    {
      logger.LogError("Failed to count a cancellation publish ({Type})", e.GetType().Name);
      return e;
    }
  }

  public async Task<Result<IReadOnlyList<Guid>>> ListDue(DateTime olderThan, int limit)
  {
    try
    {
      var now = this.Now;
      IReadOnlyList<Guid> ids = await db
        .BookingCancellations.AsNoTracking()
        .Where(x => x.ConfirmedAt == null && x.CreatedAt < olderThan && (x.NextPublishAt == null || x.NextPublishAt <= now))
        .OrderBy(x => x.CreatedAt)
        .Select(x => x.Id)
        .Take(limit)
        .ToListAsync();
      return ids.ToResult();
    }
    catch (Exception e)
    {
      logger.LogError("Failed to list the cancellation requests ({Type})", e.GetType().Name);
      return e;
    }
  }
}
