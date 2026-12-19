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
    // All writers use one lock order, including opposite-direction/multi-date forms. A multi-slot line takes the lock of
    // EVERY requested time, all in the one sorted list (the user row is already held).
    await BookingSlots.Lock(db, lines.Select(l => SubmitService.FeatureRecord(l, null)));
    return new Unit();
  });

  // The guard row is read under the SHARED guard advisory lock inside the submit transaction, so turning the guard off
  // (exclusive lock) can never straddle a feature admission.
  public Task<Result<bool>> LockPassportGuard() => Run<bool>(async () => await BookingMultiSlotSafety.LockGuard(db));

  // The party row that links the together lines of one submit; the lines point at it through BookingRecord.PartyId.
  public Task<Result<Guid>> CreateParty(string userId) => Run<Guid>(async () =>
  {
    var id = Guid.NewGuid();
    await db.Database.ExecuteSqlRawAsync(
      "INSERT INTO \"BookingParties\" (\"Id\", \"UserId\", \"CreatedAt\") VALUES ({0}, {1}, now())", id, userId);
    return id;
  });

  // committed rows only, read on their own connection after the slot locks (see BookingSlots.ActiveBookings for the rule,
  // widened to the requested sets once either side is a multi-slot or party row)
  public Task<Result<bool>> AlreadyBooked(string userId, BookingRecord line) => Run<bool>(async () =>
    await BookingSlots.ActiveBookings(db, userId, line) > 0);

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
