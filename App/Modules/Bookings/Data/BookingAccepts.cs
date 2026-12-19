using System.Linq.Expressions;

namespace App.Modules.Bookings.Data;

// The ONE "which times does this booking accept" predicate (multi-slot plan §3), as an EF expression like
// BookingQueue.AheadOf. Reserve, the demand counts, the queue position and `buying` all use it so they can never
// disagree. Effective options = the party's pinned time when the party is pinned, else SlotOptions, else the
// booking's own Time. Its pure twin is Domain.Booking.BookingSlotRules.EffectiveOptions — keep them identical.
public static class BookingAccepts
{
  // x accepts departure time t. Translates to SQL; an ordinary booking reduces to `Time = t`.
  public static Expression<Func<BookingData, bool>> Accepts(TimeOnly t) =>
    x =>
      x.PartyId != null && x.Party!.PinnedTime != null
        ? x.Party.PinnedTime == t
        : x.SlotOptions != null
          ? x.SlotOptions.Contains(t)
          : x.Time == t;

  // a multi-slot or party booking ("feature row"); everything else is ordinary and keeps today's queries exactly
  public static Expression<Func<BookingData, bool>> IsFeature => x => x.SlotOptions != null || x.PartyId != null;

  public static Expression<Func<BookingData, bool>> IsOrdinary => x => x.SlotOptions == null && x.PartyId == null;
}
