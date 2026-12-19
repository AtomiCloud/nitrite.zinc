using System.Data;
using App.Modules.Bookings.Data;
using App.StartUp.Database;
using Domain.Booking;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Bookings;

// Only outbox rows are locked while Redis is slow. Booking, user and party
// transactions never wait for the publisher or for a Redis command.
public sealed class BookingCdcOutboxPublisher(
  MainDbContext db, IBookingCdcRepository cdc, TimeProvider time, ILogger<BookingCdcOutboxPublisher> logger)
{
  public async Task<bool> PublishOne(CancellationToken ct = default, Guid? eventId = null)
  {
    await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
    var now = time.GetUtcNow().UtcDateTime;
    var candidates = eventId is { } id
      ? db.BookingCdcOutbox.FromSqlInterpolated($"SELECT * FROM \"BookingCdcOutbox\" WHERE \"Id\" = {id} AND \"AvailableAt\" <= {now} ORDER BY \"CreatedAt\", \"Id\" LIMIT 1 FOR UPDATE SKIP LOCKED")
      : db.BookingCdcOutbox.FromSqlInterpolated($"SELECT * FROM \"BookingCdcOutbox\" WHERE \"AvailableAt\" <= {now} ORDER BY \"CreatedAt\", \"Id\" LIMIT 1 FOR UPDATE SKIP LOCKED");
    var row = (await candidates.ToListAsync(ct)).SingleOrDefault();
    if (row == null) return false;
    var delivered = false;
    try
    {
      ct.ThrowIfCancellationRequested();
      // This legacy Redis API is bounded by the Redis client's command timeout.
      // It runs only here in the background, never on a buying response path.
      var result = await cdc.Add(row.Action);
      delivered = result.IsSuccess();
      if (!delivered) logger.LogError(result.FailureOrDefault(), "Feature CDC event {EventId} failed; retrying", row.Id);
    }
    catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
    {
      logger.LogError(e, "Feature CDC event {EventId} failed; retrying", row.Id);
    }
    if (delivered)
      db.BookingCdcOutbox.Remove(row);
    else
    {
      row.Attempts = Math.Min(row.Attempts, 15) + 1;
      row.AvailableAt = time.GetUtcNow().UtcDateTime.AddSeconds(Math.Min(60, Math.Pow(2, row.Attempts)));
    }
    await db.SaveChangesAsync(ct);
    await tx.CommitAsync(ct);
    return true;
  }
}

public sealed class BookingCdcOutboxWorker(
  IServiceScopeFactory scopes, TimeProvider time, ILogger<BookingCdcOutboxWorker> logger) : BackgroundService
{
  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    await Task.Yield();
    while (!stoppingToken.IsCancellationRequested)
    {
      var handled = false;
      try
      {
        await using var scope = scopes.CreateAsyncScope();
        handled = await scope.ServiceProvider.GetRequiredService<BookingCdcOutboxPublisher>().PublishOne(stoppingToken);
      }
      catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
      catch (Exception e) { logger.LogError(e, "Feature CDC outbox worker failed; retrying"); }
      if (!handled)
        await Task.Delay(TimeSpan.FromSeconds(1), time, stoppingToken);
    }
  }
}
