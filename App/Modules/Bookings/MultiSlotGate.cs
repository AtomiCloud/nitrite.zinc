using App.Modules.Bookings.Data;
using App.StartUp.Database;
using App.StartUp.Options;
using Domain.Booking;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace App.Modules.Bookings;

// The ONE multi-slot gate (multi-slot plan §4.6), used by submit, quote, Payment/features and startup:
//  multiSlot     = MultiSlotEnabled AND SlotAwareBuyerConfirmed AND the database guard ready (guard on, passport-key
//                  and ticket-ownership backfills complete, this pod's secret identity = the guard's) AND the multi-trip submit gate (card on, card bookings on,
//                  multi-trip submit on)
//  partyTogether = PartyTogetherEnabled AND multiSlot
// Admission additionally re-reads the guard inside its own transaction (BookingMultiSlotSafety.LockGuard).
public interface IMultiSlotGate
{
  Task<SlotAdmission> Current();
}

public sealed record MultiSlotSafetyState(
  bool PassportGuard,
  DateTime? PassportBackfillAt,
  DateTime? TicketBackfillAt,
  // the guard's secret identity: internal, never serialized
  [property: global::System.Text.Json.Serialization.JsonIgnore] byte[]? PassportKeyId = null
)
{
  public static MultiSlotSafetyState Off { get; } = new(false, null, null);

  public bool KeyMatches(byte[]? identity) =>
    identity != null && this.PassportKeyId != null && this.PassportKeyId.AsSpan().SequenceEqual(identity);

  // ready on THIS pod: guard on, both backfills stamped, and this pod keys with the guard's secret
  public bool Ready(byte[]? identity) =>
    this.PassportGuard && this.PassportBackfillAt != null && this.TicketBackfillAt != null && this.KeyMatches(identity);
}

public sealed class MultiSlotGate(
  MainDbContext db,
  IOptions<BookingOption> booking,
  IOptions<PaymentOption> payment,
  IPassportKeyer keyer,
  ILogger<MultiSlotGate> logger
) : IMultiSlotGate
{
  public static bool MultiTripSubmit(BookingOption b, PaymentOption p) =>
    p.Card.Enabled && p.Card.BookingsEnabled && b.MultiTripSubmitEnabled;

  public static SlotAdmission Evaluate(BookingOption b, PaymentOption p, bool guardReady)
  {
    var multiSlot = b.MultiSlotEnabled && b.SlotAwareBuyerConfirmed && guardReady && MultiTripSubmit(b, p);
    var party = multiSlot && b.PartyTogetherEnabled;
    return multiSlot ? new SlotAdmission(true, party, b.MaxSlotsPerLine) : SlotAdmission.Off;
  }

  public static async Task<MultiSlotSafetyState> ReadState(MainDbContext db) =>
    await db
      .MultiSlotSafety.AsNoTracking()
      .Where(x => x.Id == MultiSlotSafetyData.SingletonId)
      .Select(x => new MultiSlotSafetyState(x.PassportGuard, x.PassportBackfillAt, x.TicketBackfillAt, x.PassportKeyId))
      .FirstOrDefaultAsync() ?? MultiSlotSafetyState.Off;

  public async Task<SlotAdmission> Current()
  {
    var b = booking.Value;
    // flags off: today's behaviour, no database read at all
    if (!b.MultiSlotEnabled || !b.SlotAwareBuyerConfirmed || !MultiTripSubmit(b, payment.Value))
      return SlotAdmission.Off;
    try
    {
      var state = await ReadState(db);
      if (state.PassportGuard && !state.KeyMatches(keyer.Identity))
        logger.LogError("Booking:PassportKeySecret on this pod differs from the passport guard's: multi-slot stays off here");
      return Evaluate(b, payment.Value, state.Ready(keyer.Identity));
    }
    catch (Exception e)
    {
      // fail closed: an unreadable guard is an off guard
      logger.LogError(e, "Failed to read the multi-slot guard; multi-slot stays off");
      return SlotAdmission.Off;
    }
  }
}
