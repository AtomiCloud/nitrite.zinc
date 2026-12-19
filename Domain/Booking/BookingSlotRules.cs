namespace Domain.Booking;

// The pure rules of a multi-slot / party booking that every reader shares (multi-slot plan §3, §4.2):
// which times a booking accepts right now, and whether a time is still before its closing cutoff.
// The EF twin of EffectiveOptions is App.Modules.Bookings.Data.BookingAccepts — they must always agree.
public static class BookingSlotRules
{
  // minutes before departure after which tin's reserver and pollers stop working on a time (tin buffers.closing)
  // set once at startup from Booking:SlotClosingBufferMinutes (default 120); every reader and the buying guard share it
  public static TimeSpan ClosingBuffer { get; set; } = TimeSpan.FromMinutes(120);

  // Effective options = the party's pinned time when the party is pinned, else the requested SlotOptions, else the
  // booking's own Time. Always distinct, in the customer's order (a pin or a plain booking has exactly one).
  public static IReadOnlyList<TimeOnly> EffectiveOptions(
    TimeOnly time,
    IReadOnlyList<TimeOnly>? slotOptions,
    TimeOnly? partyPin
  )
  {
    if (partyPin is { } pin)
      return [pin];
    if (slotOptions is { Count: > 0 })
      return slotOptions.Distinct().ToArray();
    return [time];
  }

  public static bool Accepts(TimeOnly time, IReadOnlyList<TimeOnly>? slotOptions, TimeOnly? partyPin, TimeOnly t) =>
    EffectiveOptions(time, slotOptions, partyPin).Contains(t);

  // the Singapore wall-clock moment after which a departure is closed: now + ClosingBuffer. A time is open only
  // while its departure is STRICTLY after it (tin lib/count isReservable uses After).
  public static DateTime OpenAfterSingapore(DateTimeOffset now) =>
    now.UtcDateTime.AddHours(8).Add(ClosingBuffer);

  public static bool IsOpen(DateOnly date, TimeOnly time, DateTimeOffset now) =>
    date.ToDateTime(time, DateTimeKind.Unspecified) > OpenAfterSingapore(now);
}
