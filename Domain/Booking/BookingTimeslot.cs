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
// Fails open only where we have nothing to check against: no timetable
// configured for the direction (fresh environment), or no schedule row for the
// date (KTMB has not released it yet — pre-orders stay allowed against the
// regular timetable).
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
    return !excluded.Contains(record.Time);
  }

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
