using System.Globalization;
using System.Text.Json;
using App.Modules.Timings.Data;
using App.StartUp.Database;
using CSharp_Result;
using Domain.Booking;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Bookings.Data;

public class BookingSubmissionRepository(MainDbContext db) : IBookingSubmissionRepository
{
  private static async Task<Result<T>> Run<T>(Func<Task<Result<T>>> action)
  {
    try { return await action(); }
    catch (Exception e) { return e; }
  }

  public Task<Result<bool>> LockUser(string userId) => Run<bool>(async () =>
  {
    return await db.Database.ExecuteSqlRawAsync(
      "UPDATE \"Users\" SET \"Id\" = \"Id\" WHERE \"Id\" = {0} AND \"WipedAt\" IS NULL", userId) == 1;
  });

  public Task<Result<StoredIdempotency?>> Get(string userId, string key) => Run<StoredIdempotency?>(async () =>
  {
    var row = await db.BookingSubmissions.AsNoTracking()
      .SingleOrDefaultAsync(s => s.UserId == userId && s.IdempotencyKey == key);
    if (row == null) return (StoredIdempotency?)null;
    // submit-lines and purchase share the key space: read the envelope generically, the caller types the result
    using var doc = JsonDocument.Parse(row.Response);
    return new StoredIdempotency(
      doc.RootElement.GetProperty("RequestHash").GetString()!, doc.RootElement.GetProperty("Result").Clone());
  });

  public Task<Result<Unit>> LockSlots(IReadOnlyList<BookingSubmitLine> lines) => Run<Unit>(async () =>
  {
    // All writers use one lock order, including opposite-direction/multi-date forms.
    await BookingSlots.Lock(db, lines.Select(l => l.Booking));
    return new Unit();
  });

  public Task<Result<bool>> AlreadyBooked(string userId, BookingRecord line) => Run<bool>(async () =>
  {
    var passport = line.Passenger.PassportNumber.ToUpperInvariant();
    var direction = line.Direction.ToData();
    return await db.Bookings.AsNoTracking().AnyAsync(b =>
      b.UserId == userId && b.Date == line.Date && b.Time == line.Time && b.Direction == direction
      && b.Passenger.PassportNumber.ToUpper() == passport
      && (b.Status == (byte)BookStatus.Pending || b.Status == (byte)BookStatus.Buying
        || b.Status == (byte)BookStatus.Completed || b.Status == (byte)BookStatus.Recovering
        || b.Status == (byte)BookStatus.RequireManualIntervention || b.Status == (byte)BookStatus.AwaitingPayment));
  });

  public Task<Result<Unit>> Create(Guid id, string userId, string key, Guid? cardId,
    StoredBookingSubmission response) => Run<Unit>(async () =>
  {
    db.BookingSubmissions.Add(new BookingSubmissionData
    {
      Id = id,
      UserId = userId,
      IdempotencyKey = key,
      SavedCardId = cardId,
      LineCount = response.Result.LineCount,
      QuotedTotal = decimal.Parse(response.Result.Total, CultureInfo.InvariantCulture),
      Response = JsonSerializer.Serialize(response),
      CreatedAt = DateTime.UtcNow,
    });
    await db.SaveChangesAsync();
    return new Unit();
  });

  public Task<Result<Unit>> CreatePurchase(Guid id, string userId, string key, Guid? cardId, decimal total,
    StoredPurchase response) => Run<Unit>(async () =>
  {
    db.BookingSubmissions.Add(new BookingSubmissionData
    {
      Id = id,
      UserId = userId,
      IdempotencyKey = key,
      SavedCardId = cardId,
      LineCount = 1,
      QuotedTotal = total,
      Response = JsonSerializer.Serialize(response),
      CreatedAt = DateTime.UtcNow,
    });
    await db.SaveChangesAsync();
    return new Unit();
  });

  public Task<Result<Unit>> LockWallet(string userId) => Run<Unit>(async () =>
  {
    await db.Database.ExecuteSqlRawAsync("UPDATE \"Wallets\" SET \"Id\" = \"Id\" WHERE \"UserId\" = {0}", userId);
    return new Unit();
  });

  public Task<Result<Unit>> Attach(Guid bookingId, Guid submissionId, bool priority, decimal fee) => Run<Unit>(async () =>
  {
    await db.Bookings.Where(b => b.Id == bookingId).ExecuteUpdateAsync(u => u
      .SetProperty(b => b.SubmissionId, submissionId)
      .SetProperty(b => b.Priority, priority)
      .SetProperty(b => b.PriorityFee, priority ? fee : (decimal?)null)
      .SetProperty(b => b.PrioritizedAt, priority ? DateTime.UtcNow : (DateTime?)null));
    return new Unit();
  });

  public Task<Result<Unit>> StoreResponse(Guid id, StoredBookingSubmission response) => Run<Unit>(async () =>
  {
    var json = JsonSerializer.Serialize(response);
    await db.BookingSubmissions.Where(s => s.Id == id).ExecuteUpdateAsync(u => u.SetProperty(s => s.Response, json));
    return new Unit();
  });
}
