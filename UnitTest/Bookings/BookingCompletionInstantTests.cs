using System.Text.Json;
using App.Modules.Bookings.API.V1;
using App.Modules.Bookings.Data;
using App.Modules.Timings.API.V1;
using App.StartUp.Email;
using App.StartUp.Options;
using App.Utility;
using CSharp_Result;
using Domain.Booking;
using Domain.Passenger;
using Domain.Timings;
using Domain.User;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace UnitTest.Bookings;

// ZINC-18 (completion): BookingStatus.CompletedAt, BookingKtmbCostMissing.CompletedAt and
// BookingSearch.BuyingBefore are DateTimeOffset instants in the domain. The database column
// and the public JSON are unchanged, so the conversion happens only at the adapter edges.
public class BookingCompletionInstantTests
{
  private static readonly DateTime StoredUtc = new(2026, 7, 1, 23, 30, 5, 678, DateTimeKind.Utc);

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
  public void A_stored_completion_is_read_as_the_same_utc_instant(DateTimeKind kind)
  {
    var data = Data(DateTime.SpecifyKind(StoredUtc, kind));

    var actual = data.ToStatus().CompletedAt;

    actual!.Value.Offset.Should().Be(TimeSpan.Zero);
    actual.Value.UtcDateTime.Should().Be(StoredUtc);
  }

  [Fact]
  public void A_local_stored_completion_is_converted_not_relabelled()
  {
    var actual = Data(StoredUtc.ToLocalTime()).ToStatus().CompletedAt;

    actual!.Value.Offset.Should().Be(TimeSpan.Zero);
    actual.Value.UtcDateTime.Should().Be(StoredUtc);
  }

  [Fact]
  public void An_unfulfilled_booking_has_no_completion_instant_either_way()
  {
    var data = Data(null);

    data.ToStatus().CompletedAt.Should().BeNull();
    data.UpdateData(new BookingStatus { Status = BookStatus.Buying, CompletedAt = null });
    data.CompletedAt.Should().BeNull();
  }

  [Fact]
  public void A_non_utc_completion_offset_is_persisted_as_the_same_utc_instant()
  {
    var sgt = new DateTimeOffset(2026, 7, 2, 7, 30, 5, 678, TimeSpan.FromHours(8));
    var data = Data(null);

    data.UpdateData(new BookingStatus { Status = BookStatus.Completed, CompletedAt = sgt });

    data.CompletedAt!.Value.Kind.Should().Be(DateTimeKind.Utc);
    data.CompletedAt.Value.Should().Be(StoredUtc);
    data.CompletedAt.Value.Ticks.Should().Be(StoredUtc.Ticks);
  }

  [Fact]
  public void A_completion_survives_a_write_and_read_with_identical_ticks()
  {
    var data = Data(StoredUtc);

    var status = data.ToStatus();
    var rewritten = Data(null);
    rewritten.UpdateData(status);

    rewritten.CompletedAt.Should().Be(data.CompletedAt);
    rewritten.CompletedAt!.Value.Ticks.Should().Be(StoredUtc.Ticks);
  }

  [Fact]
  public void The_public_completion_json_is_what_a_utc_datetime_produced_before()
  {
    var data = Data(StoredUtc);

    var actual = JsonSerializer.Serialize(data.ToPrincipal().ToRes());

    var p = data.ToPrincipal();
    var legacy = new BookingPrincipalRes(
      p.Id,
      p.UserId,
      p.Record.Date.ToStandardDateFormat(),
      p.Record.Time.ToStandardTimeFormat(),
      p.Record.Direction.ToRes(),
      p.Record.Passenger.ToRes(),
      data.CreatedAt,
      data.CompletedAt,
      p.Complete.Ticket,
      p.Complete.TicketNumber,
      p.Complete.BookingNumber,
      p.Status.Status.ToRes(),
      p.Priority,
      p.RecoveryRetries,
      data.FirstRecoveringAt
    );
    actual.Should().Be(JsonSerializer.Serialize(legacy));
    actual.Should().Contain("\"CompletedAt\":\"2026-07-01T23:30:05.678Z\"");
  }

  [Fact]
  public void The_public_completion_json_stays_utc_when_the_domain_offset_differs()
  {
    var principal = Data(StoredUtc).ToPrincipal();
    principal = principal with
    {
      Status = principal.Status with
      {
        CompletedAt = new DateTimeOffset(StoredUtc).ToOffset(TimeSpan.FromHours(8)),
      },
    };

    var actual = JsonSerializer.Serialize(principal.ToRes());

    actual.Should().Contain("\"CompletedAt\":\"2026-07-01T23:30:05.678Z\"");
    actual.Should().NotContain("+08:00");
  }

  [Fact]
  public void The_ktmb_worklist_row_keeps_its_utc_json()
  {
    var row = new BookingKtmbCostMissing
    {
      Id = Guid.Parse("11111111-1111-1111-1111-111111111111"),
      BookingNo = "B1",
      TicketNo = "T1",
      CompletedAt = new DateTimeOffset(StoredUtc).ToOffset(TimeSpan.FromHours(8)),
    };

    var actual = JsonSerializer.Serialize(row.ToRes());

    actual.Should().Contain("\"CompletedAt\":\"2026-07-01T23:30:05.678Z\"");
    actual.Should().NotContain("+08:00");
  }

  [Fact]
  public void The_buying_cutoff_is_a_utc_instant_minutes_before_now()
  {
    var before = DateTimeOffset.UtcNow;

    var search = new SearchBookingQuery(
      null,
      null,
      null,
      null,
      null,
      null,
      null,
      15,
      null,
      null,
      null,
      null
    ).ToDomain();

    var after = DateTimeOffset.UtcNow;
    search.BuyingBefore!.Value.Offset.Should().Be(TimeSpan.Zero);
    search.BuyingBefore.Value.Should().BeOnOrAfter(before.AddMinutes(-15));
    search.BuyingBefore.Value.Should().BeOnOrBefore(after.AddMinutes(-15));
  }

  [Fact]
  public void No_stuck_window_means_no_buying_cutoff()
  {
    var search = new SearchBookingQuery(
      null,
      null,
      null,
      null,
      null,
      null,
      null,
      null,
      null,
      null,
      null,
      null
    ).ToDomain();

    search.BuyingBefore.Should().BeNull();
  }

  // 2026-07-01 23:30 UTC is already 2026-07-02 in Singapore: the email must say the SGT day
  [Fact]
  public async Task The_cancellation_email_says_the_singapore_day_of_the_utc_completion()
  {
    var renderer = new CapturingRenderer();
    var adapter = new BookingEmailNotifierAdapter(
      null!,
      new FixedOptions(new BrandOptions()),
      renderer,
      NullLogger<BookingEmailNotifierAdapter>.Instance
    );
    var principal = Data(StoredUtc).ToPrincipal();
    var request = new BookingEmailNotificationRequest
    {
      User = new UserPrincipal { Id = "user-1", Record = new UserRecord { Username = "tester", Email = "t@example.test" } },
      Booking = principal,
      Type = BookingEmailNotificationType.Cancelled,
    };

    await adapter.Rendering(request);

    renderer.Json.Should().Contain("\"cancellationDate\":\"Thu, Jul 02 2026\"");
  }

  [Fact]
  public async Task The_email_date_is_the_same_for_the_same_instant_in_any_offset()
  {
    var renderer = new CapturingRenderer();
    var adapter = new BookingEmailNotifierAdapter(
      null!,
      new FixedOptions(new BrandOptions()),
      renderer,
      NullLogger<BookingEmailNotifierAdapter>.Instance
    );
    var principal = Data(StoredUtc).ToPrincipal();
    principal = principal with
    {
      Status = principal.Status with
      {
        CompletedAt = new DateTimeOffset(StoredUtc).ToOffset(TimeSpan.FromHours(-8)),
      },
    };
    var request = new BookingEmailNotificationRequest
    {
      User = new UserPrincipal { Id = "user-1", Record = new UserRecord { Username = "tester", Email = "t@example.test" } },
      Booking = principal,
      Type = BookingEmailNotificationType.Cancelled,
    };

    await adapter.Rendering(request);

    renderer.Json.Should().Contain("\"cancellationDate\":\"Thu, Jul 02 2026\"");
  }

  private sealed class CapturingRenderer : IEmailRenderer
  {
    public string Json { get; private set; } = "";

    public Task<Result<string>> RenderEmail(string id, object variables)
    {
      this.Json = JsonSerializer.Serialize(variables);
      return Task.FromResult<Result<string>>("<html/>");
    }
  }

  private sealed class FixedOptions(BrandOptions value) : IOptionsMonitor<BrandOptions>
  {
    public BrandOptions CurrentValue => value;

    public BrandOptions Get(string? name) => value;

    public IDisposable? OnChange(Action<BrandOptions, string?> listener) => null;
  }

  private static BookingData Data(DateTime? completedAt) =>
    new()
    {
      Id = Guid.NewGuid(),
      UserId = "user-1",
      CreatedAt = StoredUtc.AddDays(-1),
      CompletedAt = completedAt,
      Status = (byte)BookStatus.Completed,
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
}
