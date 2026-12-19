using System.Text.Json;
using App.Modules.Bookings.API.V1;
using App.Modules.Bookings.Data;
using CSharp_Result;
using Domain.Booking;
using Domain.Passenger;
using Domain.Timings;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace UnitTest.Bookings;

// Multi-slot plan §4.2 / §9, the part that needs no database: the shared pure rules, the EF twin of them, the service's
// cutoff hand-off to the repository, and the wire shape (an ordinary booking's JSON must not change).
public class BookingMultiSlotReadsTests
{
  private static readonly TimeOnly T0830 = new(8, 30);
  private static readonly TimeOnly T0900 = new(9, 0);
  private static readonly TimeOnly T0930 = new(9, 30);

  // ---- BookingSlotRules ----

  [Fact]
  public void Effective_options_are_the_pin_else_the_options_else_the_own_time()
  {
    BookingSlotRules.EffectiveOptions(T0830, null, null).Should().Equal(T0830);
    BookingSlotRules.EffectiveOptions(T0830, [T0830, T0900, T0930], null).Should().Equal(T0830, T0900, T0930);
    // a pin wins, whatever the options say (and a pinned member without options still reports the pin)
    BookingSlotRules.EffectiveOptions(T0830, [T0830, T0900, T0930], T0900).Should().Equal(T0900);
    BookingSlotRules.EffectiveOptions(T0830, null, T0900).Should().Equal(T0900);
    // empty options behave like none; duplicates collapse
    BookingSlotRules.EffectiveOptions(T0830, [], null).Should().Equal(T0830);
    BookingSlotRules.EffectiveOptions(T0830, [T0900, T0900], null).Should().Equal(T0900);
  }

  [Fact]
  public void Accepts_is_membership_of_the_effective_options()
  {
    BookingSlotRules.Accepts(T0830, [T0830, T0900], null, T0900).Should().BeTrue();
    BookingSlotRules.Accepts(T0830, [T0830, T0900], null, T0930).Should().BeFalse();
    BookingSlotRules.Accepts(T0830, [T0830, T0900], T0830, T0900).Should().BeFalse("the pin hides every other time");
  }

  [Fact]
  public void A_time_is_open_only_strictly_after_the_closing_buffer()
  {
    // 2026-07-20 06:00 UTC = 14:00 Singapore; with a 120 min buffer 16:00 is the first CLOSED minute (tin uses After)
    var now = new DateTimeOffset(2026, 7, 20, 6, 0, 0, TimeSpan.Zero);
    var date = new DateOnly(2026, 7, 20);
    BookingSlotRules.IsOpen(date, new TimeOnly(16, 0, 1), now).Should().BeTrue();
    BookingSlotRules.IsOpen(date, new TimeOnly(16, 0), now).Should().BeFalse("exactly the buffer is already closed");
    BookingSlotRules.IsOpen(date, new TimeOnly(15, 59), now).Should().BeFalse();
    BookingSlotRules.IsOpen(date.AddDays(1), new TimeOnly(0, 5), now).Should().BeTrue();
    BookingSlotRules.OpenAfterSingapore(now).Should().Be(new DateTime(2026, 7, 20, 16, 0, 0));
  }

  // ---- the EF predicate agrees with the pure rule, for every shape of booking ----

  private static BookingData Row(TimeOnly time, TimeOnly[]? options, TimeOnly? pin)
  {
    var party = pin == null ? null : new BookingPartyData { Id = Guid.NewGuid(), PinnedTime = pin };
    return new BookingData
    {
      Id = Guid.NewGuid(),
      Time = time,
      SlotOptions = options,
      PartyId = party?.Id,
      Party = party,
    };
  }

  public static TheoryData<TimeOnly, TimeOnly[]?, bool> Shapes() =>
    new()
    {
      { T0830, null, false },
      { T0830, [T0830, T0900], false },
      { T0900, [T0830, T0900, T0930], false },
      { T0830, [T0830, T0900, T0930], true },
      { T0930, null, true },
    };

  [Theory]
  [MemberData(nameof(Shapes))]
  public void The_ef_predicate_agrees_with_the_pure_rule(TimeOnly time, TimeOnly[]? options, bool pinned)
  {
    TimeOnly? pin = pinned ? T0900 : null;
    var row = Row(time, options, pin);
    foreach (var t in new[] { T0830, T0900, T0930, new TimeOnly(18, 0) })
      BookingAccepts.Accepts(t).Compile()(row).Should().Be(BookingSlotRules.Accepts(time, options, pin, t), $"t={t}");
  }

  [Fact]
  public void Ordinary_and_feature_rows_are_told_apart()
  {
    var ordinary = Row(T0830, null, null);
    var multi = Row(T0830, [T0830, T0900], null);
    var partyOnly = Row(T0830, null, T0830);
    BookingAccepts.IsOrdinary.Compile()(ordinary).Should().BeTrue();
    BookingAccepts.IsFeature.Compile()(ordinary).Should().BeFalse();
    BookingAccepts.IsFeature.Compile()(multi).Should().BeTrue();
    BookingAccepts.IsFeature.Compile()(partyOnly).Should().BeTrue();
    BookingAccepts.IsOrdinary.Compile()(multi).Should().BeFalse();
  }

  // ---- the service hands the repository the cutoff and passes slotAware through unchanged ----

  private sealed class FixedClock(DateTimeOffset now) : TimeProvider
  {
    public override DateTimeOffset GetUtcNow() => now;
  }

  private static BookingService Service(RecordingRepo repo, DateTimeOffset now) =>
    new(
      repo,
      null!,
      null!,
      null!,
      null!,
      null!,
      null!,
      null!,
      null!,
      null!,
      null!,
      null!,
      null!,
      NullLogger<BookingService>.Instance,
      new FixedClock(now)
    );

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task Reserve_passes_slot_aware_unchanged_with_the_singapore_cutoff(bool slotAware)
  {
    var repo = new RecordingRepo();
    var now = new DateTimeOffset(2026, 7, 20, 6, 0, 0, TimeSpan.Zero);

    await Service(repo, now).Reserve(TrainDirection.WToJ, new DateOnly(2026, 7, 20), T0830, [], slotAware);

    repo.Reserves.Should().ContainSingle();
    repo.Reserves[0].SlotAware.Should().Be(slotAware);
    repo.Reserves[0].After.Should().Be(new DateTime(2026, 7, 20, 16, 0, 0));
  }

  [Fact]
  public async Task Count_hands_the_cutoff_to_the_repository_and_keeps_the_ordinary_now()
  {
    var repo = new RecordingRepo();
    var now = new DateTimeOffset(2026, 7, 20, 6, 0, 0, TimeSpan.Zero);

    await Service(repo, now).Count();

    repo.Counts.Should().ContainSingle();
    repo.Counts[0].After.Should().Be(new DateTime(2026, 7, 20, 16, 0, 0));
    repo.Counts[0].FilterDate.Should().BeNull();
  }

  [Fact]
  public async Task The_four_argument_reserve_stays_the_old_buyers_query()
  {
    var repo = new RecordingRepo();
    await ((IBookingRepository)repo).Reserve(TrainDirection.WToJ, new DateOnly(2026, 7, 20), T0830, []);
    repo.Reserves.Should().BeEmpty("the legacy overload never reaches the slot-aware path");
    repo.LegacyReserves.Should().Be(1, "it stays the old buyer's query");
  }

  // ---- the wire shape ----

  private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

  private static BookingPrincipal Principal(bool feature) =>
    new()
    {
      Id = Guid.Parse("11111111-1111-1111-1111-111111111111"),
      UserId = "u1",
      CreatedAt = new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc),
      Record = new BookingRecord
      {
        Date = new DateOnly(2026, 7, 20),
        Time = T0830,
        Direction = TrainDirection.WToJ,
        Passenger = new PassengerRecord
        {
          FullName = "Pax",
          Gender = PassengerGender.M,
          PassportExpiry = new DateOnly(2030, 1, 1),
          PassportNumber = "P1",
        },
        SlotOptions = feature ? [T0830, T0900] : null,
      },
      Status = new Domain.Booking.BookingStatus { Status = BookStatus.Pending, CompletedAt = null },
      Complete = new BookingComplete { Ticket = null, BookingNumber = null, TicketNumber = null },
      PaymentAttemptId = Guid.Parse("22222222-2222-2222-2222-222222222222"),
      SlotOptions = feature ? [T0830, T0900] : null,
      AcceptedTimes = feature ? [T0900] : null,
      PartyId = feature ? Guid.Parse("33333333-3333-3333-3333-333333333333") : null,
      PartyPinnedTime = feature ? T0900 : null,
      LastSlotTime = feature ? T0900 : null,
      BuyAttemptId = feature ? Guid.Parse("44444444-4444-4444-4444-444444444444") : null,
      PayStartedAt = feature ? new DateTimeOffset(2026, 7, 20, 1, 0, 0, TimeSpan.Zero) : null,
    };

  [Fact]
  public void An_ordinary_booking_serialises_exactly_as_before()
  {
    // the JSON of a pre-release ordinary booking: the original properties, in the original order, nothing added
    const string original =
      "{\"id\":\"11111111-1111-1111-1111-111111111111\",\"userId\":\"u1\",\"date\":\"20-07-2026\",\"time\":\"08:30:00\","
      + "\"direction\":\"WToJ\",\"passenger\":{\"fullName\":\"Pax\",\"gender\":\"M\",\"passportExpiry\":\"01-01-2030\","
      + "\"passportNumber\":\"P1\"},\"createdAt\":\"2026-07-01T00:00:00Z\",\"completedAt\":null,\"ticketLink\":null,"
      + "\"ticketNo\":null,\"bookingNo\":null,\"status\":\"Pending\",\"priority\":false,\"recoveryRetries\":0,"
      + "\"firstRecoveringAt\":null,\"paymentMethod\":\"wallet\",\"paymentAttemptId\":\"22222222-2222-2222-2222-222222222222\","
      + "\"paymentAttemptUncertain\":null,\"paymentAttemptUncertainAt\":null,\"paymentState\":null,\"paymentAmount\":null,"
      + "\"cardBrand\":null,\"cardLast4\":null,\"refundState\":null,\"refundAmount\":null}";

    JsonSerializer.Serialize(Principal(false).ToRes(), Web).Should().Be(original);
  }

  [Fact]
  public void A_multi_slot_booking_reports_its_times_party_attempt_and_fence()
  {
    var json = JsonDocument.Parse(JsonSerializer.Serialize(Principal(true).ToRes(), Web)).RootElement;

    json.GetProperty("slotOptions").EnumerateArray().Select(x => x.GetString()).Should().Equal("08:30:00", "09:00:00");
    json.GetProperty("acceptedTimes").EnumerateArray().Select(x => x.GetString()).Should().Equal("09:00:00");
    json.GetProperty("partyId").GetString().Should().Be("33333333-3333-3333-3333-333333333333");
    json.GetProperty("partyPinnedTime").GetString().Should().Be("09:00:00");
    json.GetProperty("deadlineTime").GetString().Should().Be("09:00:00");
    json.GetProperty("payStartedAt").GetDateTime().Should().Be(new DateTime(2026, 7, 20, 1, 0, 0, DateTimeKind.Utc));
    // a feature booking's attempt id is its BuyAttemptId, not whatever the card path left on the principal
    json.GetProperty("paymentAttemptId").GetString().Should().Be("44444444-4444-4444-4444-444444444444");
    json.TryGetProperty("fenceResolvedAt", out _).Should().BeFalse("unset fields are omitted");
  }

  [Fact]
  public void A_party_only_booking_reports_the_pin_without_slot_options()
  {
    var p = Principal(true) with { SlotOptions = null, Record = Principal(true).Record with { SlotOptions = null } };

    var json = JsonDocument.Parse(JsonSerializer.Serialize(p.ToRes(), Web)).RootElement;

    json.TryGetProperty("slotOptions", out _).Should().BeFalse();
    json.GetProperty("acceptedTimes").EnumerateArray().Select(x => x.GetString()).Should().Equal("09:00:00");
    json.GetProperty("partyId").GetString().Should().NotBeNull();
  }

  [Fact]
  public void An_ordinary_card_booking_keeps_its_payment_attempt_id()
  {
    var attempt = Guid.NewGuid();
    var res = (Principal(false) with { PaymentMethod = PaymentMethod.Card, PaymentAttemptId = attempt }).ToRes();

    res.PaymentAttemptId.Should().Be(attempt);
    res.SlotOptions.Should().BeNull();
    res.AcceptedTimes.Should().BeNull();
    res.PayStartedAt.Should().BeNull();
  }

  [Fact]
  public void The_queue_response_omits_slots_for_an_ordinary_booking_and_lists_them_for_a_feature_one()
  {
    var ordinary = new BookingQueuePosition
    {
      Status = BookStatus.Pending,
      Position = 2,
      Total = 5,
      PriorityTotal = 1,
      NormalTotal = 4,
    };
    JsonSerializer
      .Serialize(ordinary.ToRes(), Web)
      .Should()
      .Be("{\"status\":\"Pending\",\"position\":2,\"total\":5,\"priorityTotal\":1,\"normalTotal\":4}");

    var feature = ordinary with
    {
      Slots =
      [
        new BookingQueueSlot
        {
          Time = T0830,
          Position = 2,
          Total = 5,
        },
        new BookingQueueSlot
        {
          Time = T0900,
          Position = 1,
          Total = 3,
        },
      ],
    };
    JsonSerializer
      .Serialize(feature.ToRes(), Web)
      .Should()
      .Contain("\"slots\":[{\"time\":\"08:30:00\",\"position\":2,\"total\":5},{\"time\":\"09:00:00\",\"position\":1,\"total\":3}]");
  }

  [Fact]
  public void The_admin_filters_reach_the_domain_search()
  {
    var party = Guid.NewGuid();
    var q = new SearchBookingQuery(null, null, null, null, null, null, null, null, null, null, null, null, true, party);

    var s = q.ToDomain();

    s.MultiSlot.Should().BeTrue();
    s.PartyId.Should().Be(party);
    new SearchBookingQuery(null, null, null, null, null, null, null, null, null, null, null, null).ToDomain().MultiSlot
      .Should()
      .BeNull();
  }

  [Fact]
  public void Capabilities_report_both_flags()
  {
    JsonSerializer
      .Serialize(new BookingCapabilitiesRes(true, true), Web)
      .Should()
      .Be("{\"multiSlot\":true,\"payFence\":true}");
  }

  // a repository that only records the read calls this feature adds
  private sealed class RecordingRepo : IBookingRepository
  {
    public List<(bool SlotAware, DateTime? After)> Reserves { get; } = [];
    public List<(DateOnly? FilterDate, DateTime? After)> Counts { get; } = [];
    public int LegacyReserves { get; private set; }

    public Task<Result<BookingPrincipal?>> Reserve(
      TrainDirection direction,
      DateOnly date,
      TimeOnly time,
      IReadOnlyCollection<Guid> exclude,
      bool slotAware,
      DateTime? featureAfterSgt = null
    )
    {
      Reserves.Add((slotAware, featureAfterSgt));
      return Task.FromResult((Result<BookingPrincipal?>)(BookingPrincipal?)null);
    }

    public Task<Result<IEnumerable<BookingCount>>> Count(
      DateOnly date,
      TimeOnly time,
      DateOnly? filterDate,
      TrainDirection? filterDirection,
      DateTime? featureAfterSgt
    )
    {
      Counts.Add((filterDate, featureAfterSgt));
      return Task.FromResult(((IEnumerable<BookingCount>)[]).ToResult());
    }

    public Task<Result<BookingPrincipal?>> Reserve(TrainDirection direction, DateOnly date, TimeOnly time) =>
    Task.FromResult(((BookingPrincipal?)null).ToResult()).ContinueWith(x => { LegacyReserves++; return x.Result; });

    public Task<Result<IEnumerable<BookingCount>>> Count(
      DateOnly date,
      TimeOnly time,
      DateOnly? filterDate,
      TrainDirection? filterDirection
    ) => throw new NotImplementedException();

    public Task<Result<IEnumerable<BookingPrincipal>>> Search(BookingSearch search) =>
      throw new NotImplementedException();

    public Task<Result<int>> SearchCount(BookingSearch search) => throw new NotImplementedException();

    public Task<Result<BookingQueuePosition?>> QueuePosition(string? userId, Guid id) =>
      throw new NotImplementedException();

    public Task<Result<IEnumerable<BookingStatRow>>> Stats(BookingStatsQuery query) =>
      throw new NotImplementedException();

    public Task<Result<IEnumerable<BookingPrincipal>>> RefundList(DateOnly date, TimeOnly time) =>
      throw new NotImplementedException();

    public Task<Result<Booking?>> Get(string? userId, Guid id) => throw new NotImplementedException();

    public Task<Result<BookingPrincipal>> Create(
      string userId,
      Guid transactionId,
      BookingRecord record,
      BookingPriceBreakdown? breakdown,
      PaymentMethod paymentMethod = PaymentMethod.Wallet
    ) => throw new NotImplementedException();

    public Task<Result<BookingPrincipal?>> Update(
      string? userId,
      Guid id,
      Domain.Booking.BookingStatus? status,
      BookingRecord? record,
      BookingComplete? complete
    ) => throw new NotImplementedException();

    public Task<Result<int>> CountSlotPriority(TrainDirection direction, DateOnly date, TimeOnly time) =>
      throw new NotImplementedException();

    public Task<Result<BookingPrincipal?>> Prioritize(string? userId, Guid id, decimal? fee, string? grantedBy) =>
      throw new NotImplementedException();

    public Task<Result<IEnumerable<BookingKtmbCostMissing>>> ListMissingKtmbCost(BookStatus status, int limit, int skip) =>
      throw new NotImplementedException();

    public Task<Result<IEnumerable<BookingKtmbCostMissing>>> ListMissingKtmbRefund(int limit, int skip) =>
      throw new NotImplementedException();

    public Task<Result<BookingPrincipal?>> IncrementRecoveryRetries(Guid id) => throw new NotImplementedException();

    public Task<Result<Unit?>> Delete(string? userId, Guid id) => throw new NotImplementedException();

    public Task<Result<string[]>> ListTicketKeys(string userId) => throw new NotImplementedException();

    public Task<Result<int>> WipePersonalData(string userId) => throw new NotImplementedException();
  }
}
