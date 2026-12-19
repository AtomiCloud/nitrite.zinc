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
  public static string Key(BookingRecord b) => Key(b.Date, b.Time, b.Direction);

  public static string Key(DateOnly date, TimeOnly time, TrainDirection direction) =>
    FormattableString.Invariant($"booking-slot:{date:yyyy-MM-dd}:{time:HH:mm:ss.fffffff}:{(int)direction}");

  // the REQUESTED times of a record: its SlotOptions (a multi-slot booking), else its own Time. A multi-slot line takes
  // the slot lock of EVERY one of them, in the one sorted order, so a purchase or prioritize of any of those times
  // serializes with it (plan 4.1.8).
  public static IReadOnlyList<TimeOnly> RequestedTimes(BookingRecord b) =>
    b.SlotOptions is { Count: > 0 } options ? options.Prepend(b.Time).Distinct().ToArray() : [b.Time];

  // a row of the feature kind: a multi-slot or a party booking
  public static bool IsFeature(BookingRecord b) => b.SlotOptions is { Count: > 0 } || b.PartyId != null;

  // ONE lock order for every writer: the user's row, then the slots (sorted); released at the end of the transaction
  public static async Task LockUserThenSlots(MainDbContext db, string userId, IEnumerable<BookingRecord> records)
  {
    await db.Database.ExecuteSqlRawAsync("UPDATE \"Users\" SET \"Id\" = \"Id\" WHERE \"Id\" = {0}", userId);
    await Lock(db, records);
  }

  // slots only (sorted): the caller already holds the user's row
  public static async Task Lock(MainDbContext db, IEnumerable<BookingRecord> records)
  {
    foreach (var slot in records.SelectMany(r => RequestedTimes(r).Select(t => Key(r.Date, t, r.Direction))).Distinct().Order(StringComparer.Ordinal))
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

  // The statuses that end a ticket for good (Cancelled, Refunded, Duplicate) never block; Terminated blocks only while its KTMB
  // cancellation is unconfirmed (below).
  private const byte Terminated = (byte)BookStatus.Terminated;

  // An ACTIVE booking of this passport on this train owned by this account (committed rows only).
  //
  // The line is the record about to be created (or quoted): its REQUESTED set is SlotOptions, else Time, and it is a
  // feature line when SlotOptions or PartyId is set. Two ordinary rows keep today's exact rule (same Time, active
  // status). The moment EITHER side is a feature row the rule widens (multi-slot plan 4.1.6):
  //  - overlap is the intersection of the immutable REQUESTED sets (never a party pin, never the attempt Time);
  //  - a Terminated feature row whose KTMB cancellation is not confirmed still counts (an open BookingCancellations row);
  //  - an ended feature row that began Pay (PayStartedAt) and has no booking number counts until the fence sweep resolves
  //    it: its ticket may still be live;
  //  - a feature line also counts an ORDINARY row that has no fence: Terminated without a positive cancellation
  //    confirmation (a wallet termination has no row at all), or ended without a booking number after it ever entered
  //    Buying, both only while its departure has not passed.
  public static Task<int> ActiveBookings(MainDbContext db, string userId, BookingRecord line, DateTimeOffset? now = null)
  {
    var times = RequestedTimes(line).ToArray();
    var singapore = (now ?? DateTimeOffset.UtcNow).UtcDateTime.AddHours(8);
    return Count(
      db,
      "SELECT COUNT(*)::int FROM \"Bookings\" b WHERE b.\"Date\" = $1 AND b.\"Direction\" = $2 "
        + "AND b.\"UserId\" = $4 AND ("
        // ordinary vs ordinary: today's exact rule (upper-cased passport, same Time, active status)
        + "(NOT $6 AND UPPER(b.\"Passenger_PassportNumber\") = $3 AND b.\"SlotOptions\" IS NULL AND b.\"PartyId\" IS NULL "
        + "AND b.\"Time\" = $5 AND b.\"Status\" = ANY($7)) "
        // either side a feature row: the passport compares NORMALIZED (trim, upper, no whitespace or hyphen), the same
        // normalization as the passport key, so the admission rule cannot be dodged by punctuation
        + "OR (($6 OR b.\"SlotOptions\" IS NOT NULL OR b.\"PartyId\" IS NOT NULL) "
        + "AND UPPER(REGEXP_REPLACE(b.\"Passenger_PassportNumber\", '[[:space:]-]', '', 'g')) = $11 "
        + "AND COALESCE(b.\"SlotOptions\", ARRAY[b.\"Time\"]) && $8::time[] AND ("
        + "b.\"Status\" = ANY($7) "
        // a feature row: Terminated, cancellation not yet confirmed (an open row)
        + "OR ((b.\"SlotOptions\" IS NOT NULL OR b.\"PartyId\" IS NOT NULL) AND b.\"Status\" = $9 "
        + "AND EXISTS (SELECT 1 FROM \"BookingCancellations\" c WHERE c.\"Id\" = b.\"Id\" AND c.\"ConfirmedAt\" IS NULL)) "
        // a feature row: Pay began, no ticket tracked, fence not resolved (any status, ended rows included)
        + "OR ((b.\"SlotOptions\" IS NOT NULL OR b.\"PartyId\" IS NOT NULL) AND b.\"PayStartedAt\" IS NOT NULL "
        + "AND b.\"FenceResolvedAt\" IS NULL AND b.\"BookingNo\" IS NULL) "
        // mixed pair, ordinary row: Terminated without a positive cancellation confirmation, departure not passed
        + "OR ($6 AND b.\"SlotOptions\" IS NULL AND b.\"PartyId\" IS NULL AND b.\"Status\" = $9 "
        + "AND NOT EXISTS (SELECT 1 FROM \"BookingCancellations\" c WHERE c.\"Id\" = b.\"Id\" AND c.\"ConfirmedAt\" IS NOT NULL) "
        + "AND (b.\"Date\" + b.\"Time\") > $10) "
        // mixed pair, ordinary row: ever Buying and ended with no booking number, departure not passed
        + "OR ($6 AND b.\"SlotOptions\" IS NULL AND b.\"PartyId\" IS NULL AND b.\"LastBuyingAt\" IS NOT NULL "
        + "AND b.\"BookingNo\" IS NULL AND (b.\"Date\" + b.\"Time\") > $10)"
        + ")))",
      line.Date,
      line.Direction.ToData(),
      line.Passenger.PassportNumber.ToUpperInvariant(),
      userId,
      line.Time,
      IsFeature(line),
      ActiveStatuses.Select(x => (short)x).ToArray(),
      times,
      (short)Terminated,
      DateTime.SpecifyKind(singapore, DateTimeKind.Unspecified),
      PassportKeyer.Normalize(line.Passenger.PassportNumber)
    );
  }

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
