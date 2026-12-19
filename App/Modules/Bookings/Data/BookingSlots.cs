using System.Transactions;
using App.Modules.Timings.Data;
using App.StartUp.Database;
using Domain.Booking;
using Domain.Timings;
using Microsoft.EntityFrameworkCore;
using Npgsql;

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

  // ONE lock order for every writer: the user's row, then the slots (sorted); released at the end of the transaction
  public static async Task LockUserThenSlots(MainDbContext db, string userId, IEnumerable<BookingRecord> records)
  {
    await db.Database.ExecuteSqlRawAsync("UPDATE \"Users\" SET \"Id\" = \"Id\" WHERE \"Id\" = {0}", userId);
    await Lock(db, records);
  }

  // slots only (sorted): the caller already holds the user's row
  public static async Task Lock(MainDbContext db, IEnumerable<BookingRecord> records)
  {
    foreach (var slot in records.Select(Key).Distinct().Order(StringComparer.Ordinal))
      await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtextextended({0}, 0))", slot);
  }

  // an unpaid PayNow booking (AwaitingPayment) holds its passenger's place on the train until its order expires
  public static IReadOnlyList<byte> ActiveStatuses { get; } =
    [(byte)BookStatus.Pending, (byte)BookStatus.Buying, (byte)BookStatus.Completed, (byte)BookStatus.Recovering, (byte)BookStatus.RequireManualIntervention, (byte)BookStatus.AwaitingPayment];

  // the statuses that hold a PRIORITY place in the slot: the queue itself, plus an unpaid PayNow booking (its
  // priority was quoted and is being paid for; the place frees when the order expires)
  public static IReadOnlyList<byte> QueuedStatuses { get; } = [(byte)BookStatus.Pending, (byte)BookStatus.Buying, (byte)BookStatus.Recovering, (byte)BookStatus.AwaitingPayment];

  // a plain connection (NOT a DbContext: the migrations tooling would find it) opened outside the ambient transaction
  private static async Task<int> Count(MainDbContext db, string sql, params object[] args)
  {
    var connection = db.Database.GetConnectionString() ?? throw new InvalidOperationException("No connection string");
    using var outside = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
    await using var conn = new NpgsqlConnection(connection);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(sql, conn);
    foreach (var a in args)
      cmd.Parameters.Add(new NpgsqlParameter { Value = a });
    return Convert.ToInt32(await cmd.ExecuteScalarAsync());
  }

  // an ACTIVE booking of this passport on this train owned by this account (committed rows only)
  public static Task<int> ActiveBookings(MainDbContext db, string userId, BookingRecord line) =>
    Count(
      db,
      "SELECT COUNT(*)::int FROM \"Bookings\" WHERE \"Date\" = $1 AND \"Time\" = $2 AND \"Direction\" = $3 "
        + "AND UPPER(\"Passenger_PassportNumber\") = $4 AND \"UserId\" = $6 AND \"Status\" = ANY($5)",
      line.Date,
      line.Time,
      line.Direction.ToData(),
      line.Passenger.PassportNumber.ToUpperInvariant(),
      ActiveStatuses.Select(x => (short)x).ToArray(),
      userId
    );

  // priority bookings queued in the slot (committed rows only)
  public static Task<int> QueuedPriority(MainDbContext db, TrainDirection direction, DateOnly date, TimeOnly time) =>
    Count(
      db,
      "SELECT COUNT(*)::int FROM \"Bookings\" WHERE \"Date\" = $1 AND \"Time\" = $2 AND \"Direction\" = $3 "
        + "AND \"Priority\" AND \"Status\" = ANY($4)",
      date,
      time,
      direction.ToData(),
      QueuedStatuses.Select(x => (short)x).ToArray()
    );
}
