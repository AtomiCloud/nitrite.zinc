using CSharp_Result;
using Domain.Passenger;
using Domain.Booking;
using Domain.Exceptions;
using Domain.Schedule;
using Domain.Timings;
using FluentAssertions;

namespace UnitTest.Bookings;

public class BookingTimeslotTests
{
  private static readonly TimingRecord JToWTimetable = new()
  {
    Timings = [new TimeOnly(19, 0), new TimeOnly(20, 15), new TimeOnly(21, 30)],
  };

  private static BookingRecord Rec(TrainDirection dir, int h, int m) =>
    new()
    {
      Date = new DateOnly(2026, 12, 13),
      Time = new TimeOnly(h, m),
      Direction = dir,
      Passenger = new PassengerRecord
      {
        FullName = "A",
        Gender = PassengerGender.F,
        PassportExpiry = new DateOnly(2030, 1, 1),
        PassportNumber = "K1",
      },
    };

  private static ScheduleRecord Schedule(TimeOnly[]? jToW = null, TimeOnly[]? wToJ = null) =>
    new()
    {
      Confirmed = true,
      JToWExcluded = jToW ?? [],
      WToJExcluded = wToJ ?? [],
    };

  [Fact]
  public void Time_in_the_directions_timetable_runs()
  {
    BookingTimeslot.Runs(Rec(TrainDirection.JToW, 20, 15), JToWTimetable, Schedule()).Should().BeTrue();
  }

  [Fact]
  public void Time_from_the_other_direction_is_rejected()
  {
    // the 13 Dec incident: 20:00 is a WToJ train, sent with direction JToW
    var r = BookingTimeslot.Validate(Rec(TrainDirection.JToW, 20, 0), JToWTimetable, Schedule());
    r.IsSuccess().Should().BeFalse();
    r.FailureOrDefault().Should().BeOfType<InvalidBookingOperationException>();
  }

  [Fact]
  public void Time_excluded_by_the_days_schedule_is_rejected()
  {
    BookingTimeslot
      .Runs(Rec(TrainDirection.JToW, 19, 0), JToWTimetable, Schedule(jToW: [new TimeOnly(19, 0)]))
      .Should()
      .BeFalse();
  }

  [Fact]
  public void Exclusion_for_the_other_direction_does_not_apply()
  {
    BookingTimeslot
      .Runs(Rec(TrainDirection.JToW, 19, 0), JToWTimetable, Schedule(wToJ: [new TimeOnly(19, 0)]))
      .Should()
      .BeTrue();
  }

  [Fact]
  public void Unreleased_date_without_schedule_still_allows_timetable_times()
  {
    BookingTimeslot.Runs(Rec(TrainDirection.JToW, 21, 30), JToWTimetable, null).Should().BeTrue();
    BookingTimeslot.Runs(Rec(TrainDirection.JToW, 20, 0), JToWTimetable, null).Should().BeFalse();
  }

  [Fact]
  public void Missing_timetable_fails_open()
  {
    BookingTimeslot.Runs(Rec(TrainDirection.JToW, 20, 0), null, Schedule()).Should().BeTrue();
  }

  [Fact]
  public void Unreleased_date_stored_as_all_excluded_still_allows_preorders()
  {
    // helium stores a date KTMB has not released as "every time excluded"
    var unreleased = Schedule(jToW: [.. JToWTimetable.Timings]);
    BookingTimeslot.Runs(Rec(TrainDirection.JToW, 19, 0), JToWTimetable, unreleased).Should().BeTrue();
    BookingTimeslot
      .Validate(Rec(TrainDirection.JToW, 21, 30), JToWTimetable, unreleased)
      .IsSuccess()
      .Should()
      .BeTrue();
  }

  [Fact]
  public void Unreleased_date_still_rejects_times_not_in_the_timetable()
  {
    var unreleased = Schedule(jToW: [.. JToWTimetable.Timings]);
    BookingTimeslot.Runs(Rec(TrainDirection.JToW, 20, 0), JToWTimetable, unreleased).Should().BeFalse();
  }

  [Fact]
  public void Unreleased_other_direction_does_not_lift_this_directions_exclusion()
  {
    // WToJ unreleased, JToW released with 19:00 cancelled: 19:00 JToW stays blocked
    var s = Schedule(jToW: [new TimeOnly(19, 0)], wToJ: [.. JToWTimetable.Timings]);
    BookingTimeslot.Runs(Rec(TrainDirection.JToW, 19, 0), JToWTimetable, s).Should().BeFalse();
  }
}
