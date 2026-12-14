using System.Text.Json;
using App.Modules.Bookings.API.V1;
using App.Modules.Bookings.Data;
using App.Modules.Timings.API.V1;
using App.Utility;
using Domain.Booking;

namespace UnitTest.Bookings;

// ZINC-18: Booking.CreatedAt, Status.FirstRecoveringAt and Status.LastBuyingAt are DateTimeOffset
// instants in the domain. The database column and the public JSON are
// unchanged, so the conversion happens only at the adapter edges.
public class BookingTimestampUtcTests
{
  private static readonly DateTime StoredUtc = new(2026, 7, 1, 3, 4, 5, 678, DateTimeKind.Utc);

  public sealed class StoredKinds : TheoryData<DateTimeKind>
  {
    public StoredKinds()
    {
      this.Add(DateTimeKind.Utc);
      this.Add(DateTimeKind.Unspecified);
    }
  }

  [Theory]
  [ClassData(typeof(StoredKinds))]
  public void A_stored_timestamp_is_read_as_the_same_utc_instant(DateTimeKind kind)
  {
    var stored = DateTime.SpecifyKind(StoredUtc, kind);

    var actual = stored.ToInstant();

    actual.Offset.Should().Be(TimeSpan.Zero);
    actual.UtcDateTime.Should().Be(StoredUtc);
  }

  [Fact]
  public void A_local_timestamp_is_converted_not_relabelled()
  {
    var local = StoredUtc.ToLocalTime();

    var actual = local.ToInstant();

    actual.Offset.Should().Be(TimeSpan.Zero);
    actual.UtcDateTime.Should().Be(StoredUtc);
  }

  [Fact]
  public void A_null_timestamp_stays_null_in_both_directions()
  {
    ((DateTime?)null).ToInstant().Should().BeNull();
    ((DateTimeOffset?)null).ToUtc().Should().BeNull();
  }

  [Fact]
  public void A_non_utc_offset_is_normalised_to_the_same_instant_when_persisted()
  {
    var sgt = new DateTimeOffset(2026, 7, 1, 11, 4, 5, 678, TimeSpan.FromHours(8));

    var actual = sgt.ToUtc();

    actual.Kind.Should().Be(DateTimeKind.Utc);
    actual.Should().Be(StoredUtc);
  }

  [Fact]
  public void The_data_mapper_exposes_utc_instants_and_round_trips_the_stored_values()
  {
    var data = Data(StoredUtc, StoredUtc.AddMinutes(5));

    var principal = data.ToPrincipal();

    principal.CreatedAt.Offset.Should().Be(TimeSpan.Zero);
    principal.CreatedAt.UtcDateTime.Should().Be(StoredUtc);
    principal.Status.FirstRecoveringAt!.Value.Offset.Should().Be(TimeSpan.Zero);
    // back to what the database holds: identical ticks, Kind=Utc
    var back = principal.CreatedAt.ToUtc();
    back.Should().Be(data.CreatedAt);
    back.Ticks.Should().Be(data.CreatedAt.Ticks);
    back.Kind.Should().Be(DateTimeKind.Utc);
    principal.Status.FirstRecoveringAt.ToUtc().Should().Be(data.FirstRecoveringAt);
  }

  [Fact]
  public void A_row_parked_before_the_stamp_existed_has_no_first_recovering_instant()
  {
    var principal = Data(StoredUtc, null).ToPrincipal();

    principal.Status.FirstRecoveringAt.Should().BeNull();
  }

  [Fact]
  public void The_public_json_is_byte_for_byte_what_a_utc_datetime_produced_before()
  {
    var data = Data(StoredUtc, StoredUtc.AddMinutes(5));
    var principal = data.ToPrincipal();

    var actual = JsonSerializer.Serialize(principal.ToRes());

    var legacy = Res(data);
    actual.Should().Be(JsonSerializer.Serialize(legacy));
    actual.Should().Contain("\"CreatedAt\":\"2026-07-01T03:04:05.678Z\"");
    actual.Should().Contain("\"FirstRecoveringAt\":\"2026-07-01T03:09:05.678Z\"");
  }

  [Fact]
  public void The_public_json_stays_utc_even_when_the_domain_instant_carries_another_offset()
  {
    var principal = Data(StoredUtc, null).ToPrincipal() with
    {
      CreatedAt = new DateTimeOffset(StoredUtc).ToOffset(TimeSpan.FromHours(8)),
    };

    var actual = JsonSerializer.Serialize(principal.ToRes());

    actual.Should().Contain("\"CreatedAt\":\"2026-07-01T03:04:05.678Z\"");
    actual.Should().NotContain("+08:00");
  }

  [Theory]
  [ClassData(typeof(StoredKinds))]
  public void A_stored_last_buying_stamp_is_read_as_the_same_utc_instant(DateTimeKind kind)
  {
    var data = Data(StoredUtc, null);
    data.LastBuyingAt = DateTime.SpecifyKind(StoredUtc, kind);

    var actual = data.ToPrincipal().Status.LastBuyingAt;

    actual!.Value.Offset.Should().Be(TimeSpan.Zero);
    actual.Value.UtcDateTime.Should().Be(StoredUtc);
  }

  [Fact]
  public void A_row_that_predates_the_last_buying_column_has_no_instant()
  {
    Data(StoredUtc, null).ToPrincipal().Status.LastBuyingAt.Should().BeNull();
  }

  [Fact]
  public void Entering_buying_stamps_a_utc_instant_that_reads_back_as_now()
  {
    var data = Data(StoredUtc, null);
    data.Status = (byte)BookStatus.Pending;
    var before = DateTimeOffset.UtcNow;

    var stamped = data.UpdateData(
      new BookingStatus { Status = BookStatus.Buying, CompletedAt = null }
    );

    stamped.LastBuyingAt!.Value.Kind.Should().Be(DateTimeKind.Utc);
    var read = data.ToPrincipal().Status.LastBuyingAt!.Value;
    read.Offset.Should().Be(TimeSpan.Zero);
    read.Should().BeOnOrAfter(before).And.BeOnOrBefore(DateTimeOffset.UtcNow);
  }

  private static BookingData Data(DateTime createdAt, DateTime? firstRecoveringAt) =>
    new()
    {
      Id = Guid.NewGuid(),
      UserId = "user-1",
      CreatedAt = createdAt,
      FirstRecoveringAt = firstRecoveringAt,
      Status = (byte)BookStatus.Recovering,
      Date = new DateOnly(2026, 7, 3),
      Time = new TimeOnly(8, 0),
      Direction = 2,
      Passenger = new BookingPassengerData
      {
        FullName = "Test Passenger",
        Gender = 0,
        PassportExpiry = new DateOnly(2030, 1, 1),
        PassportNumber = "P1234567",
      },
    };

  // the response as the DateTime-typed domain produced it: raw stored values, no conversion
  private static BookingPrincipalRes Res(BookingData data)
  {
    var p = data.ToPrincipal();
    return new BookingPrincipalRes(
      p.Id,
      p.UserId,
      p.Record.Date.ToStandardDateFormat(),
      p.Record.Time.ToStandardTimeFormat(),
      p.Record.Direction.ToRes(),
      p.Record.Passenger.ToRes(),
      data.CreatedAt,
      p.Status.CompletedAt,
      p.Complete.Ticket,
      p.Complete.TicketNumber,
      p.Complete.BookingNumber,
      p.Status.Status.ToRes(),
      p.Priority,
      p.RecoveryRetries,
      data.FirstRecoveringAt
    );
  }
}
