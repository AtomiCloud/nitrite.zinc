using CSharp_Result;
using Domain.Exceptions;
using Domain.Schedule;
using Domain.Timings;

namespace Domain.Booking;

// A booking must name a train that actually runs: its time has to be in the
// timetable for its direction, and not excluded for that date by the day's
// schedule. Without this a hand-edited or stale purchase link (e.g. a WToJ-only
// time sent with direction JToW) was accepted and queued for a train that does
// not exist.
//
// Pre-orders must never be blocked. A date KTMB has not released yet has
// either no schedule row, or (helium's walker) a row that excludes EVERY
// timetable time for the direction — KTMB shows unreleased dates as "no
// trains". Both mean "not released", so only the regular timetable applies.
// A missing timetable (fresh environment) fails open.
public static class BookingTimeslot
{
  public static bool Runs(BookingRecord record, TimingRecord? timing, ScheduleRecord? schedule)
  {
    if (timing != null && !timing.Timings.Contains(record.Time))
      return false;

    if (schedule == null)
      return true;

    var excluded =
      record.Direction == TrainDirection.JToW ? schedule.JToWExcluded : schedule.WToJExcluded;

    if (Unreleased(timing, excluded))
      return true;

    return !excluded.Contains(record.Time);
  }

  // Every timetable time excluded = KTMB has not released this date/direction.
  private static bool Unreleased(TimingRecord? timing, IEnumerable<TimeOnly> excluded) =>
    timing != null && timing.Timings.Any() && timing.Timings.All(excluded.Contains);

  public static Result<BookingRecord> Validate(
    BookingRecord record,
    TimingRecord? timing,
    ScheduleRecord? schedule
  )
  {
    if (Runs(record, timing, schedule))
      return record;

    return new InvalidBookingOperationException(
      $"There is no {record.Direction} train at {record.Time:HH\\:mm} on {record.Date:yyyy-MM-dd}",
      BookStatus.Pending,
      BookingOperations.Purchase
    );
  }
}
