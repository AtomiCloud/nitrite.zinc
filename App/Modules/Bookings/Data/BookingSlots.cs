using System.Transactions;
using App.Modules.Timings.Data;
using App.StartUp.Database;
using Domain.Booking;
using Domain.Timings;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Bookings.Data;

// ONE place for the per-slot (date / time / direction) guards every writer of the purchase queue shares: the legacy
// purchase, the separate-bookings submit and prioritize. The advisory lock serializes them; the reads that decide
// ("is this passenger already booked", "is the priority cap full") must then see what the previous holder COMMITTED,
// which a RepeatableRead snapshot taken before the lock wait cannot - so they run on their own connection, outside
// the ambient transaction.
public static class BookingSlots
{
  public static string Key(BookingRecord b) =>
    FormattableString.Invariant($"booking-slot:{b.Date:yyyy-MM-dd}:{b.Time:HH:mm:ss.fffffff}:{(int)b.Direction}");

  // one lock order for everybody (sorted), released at the end of the caller's transaction
  public static async Task Lock(MainDbContext db, IEnumerable<BookingRecord> records)
  {
    foreach (var slot in records.Select(Key).Distinct().Order(StringComparer.Ordinal))
      await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtextextended({0}, 0))", slot);
  }

  public static IReadOnlyList<byte> ActiveStatuses { get; } =
    [(byte)BookStatus.Pending, (byte)BookStatus.Buying, (byte)BookStatus.Completed, (byte)BookStatus.Recovering, (byte)BookStatus.RequireManualIntervention];

  public static IReadOnlyList<byte> QueuedStatuses { get; } = [(byte)BookStatus.Pending, (byte)BookStatus.Buying, (byte)BookStatus.Recovering];

  private sealed class Probe(string connection) : DbContext
  {
    protected override void OnConfiguring(DbContextOptionsBuilder b) => b.UseNpgsql(connection);
  }

  private static async Task<int> Count(MainDbContext db, string sql, params object[] args)
  {
    var connection = db.Database.GetConnectionString() ?? throw new InvalidOperationException("No connection string");
    using var outside = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
    await using var probe = new Probe(connection);
    return await probe.Database.SqlQueryRaw<int>(sql, args).SingleAsync();
  }

  // an ACTIVE booking of this passport on this train, whoever owns it (committed rows only)
  public static Task<int> ActiveBookings(MainDbContext db, BookingRecord line) =>
    Count(
      db,
      "SELECT COUNT(*)::int AS \"Value\" FROM \"Bookings\" WHERE \"Date\" = {0} AND \"Time\" = {1} AND \"Direction\" = {2} "
        + "AND UPPER(\"Passenger_PassportNumber\") = {3} AND \"Status\" = ANY({4})",
      line.Date,
      line.Time,
      line.Direction.ToData(),
      line.Passenger.PassportNumber.ToUpperInvariant(),
      ActiveStatuses.Select(x => (short)x).ToArray()
    );

  // priority bookings queued in the slot (committed rows only)
  public static Task<int> QueuedPriority(MainDbContext db, TrainDirection direction, DateOnly date, TimeOnly time) =>
    Count(
      db,
      "SELECT COUNT(*)::int AS \"Value\" FROM \"Bookings\" WHERE \"Date\" = {0} AND \"Time\" = {1} AND \"Direction\" = {2} "
        + "AND \"Priority\" AND \"Status\" = ANY({3})",
      date,
      time,
      direction.ToData(),
      QueuedStatuses.Select(x => (short)x).ToArray()
    );
}
