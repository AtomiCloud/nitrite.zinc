using System.Text.Json;
using App.Modules.Bookings.API.V1;
using CSharp_Result;
using Domain;
using Domain.Booking;
using Domain.Card;
using Domain.Cost;
using Domain.Passenger;
using Domain.Schedule;
using Domain.Timings;
using Domain.User;
using Domain.Wallet;
using FluentAssertions;
using UnitTest.Cards;

namespace UnitTest.Bookings;

public class BookingSubmitTests
{
  internal static readonly DateOnly Travel = new(2050, 6, 1);
  internal static BookingSubmitLine Line(string passport = "P123", bool priority = false,
    string expected = "10") => new(new BookingRecord
    {
      Date = Travel,
      Time = new TimeOnly(8, 0),
      Direction = TrainDirection.WToJ,
      Passenger = new PassengerRecord
      {
        FullName = "Test Passenger",
        Gender = PassengerGender.M,
        PassportNumber = passport,
        PassportExpiry = new DateOnly(2060, 1, 1)
      },
    }, priority, expected);

  internal sealed class Clock : TimeProvider
  {
    public DateTimeOffset Now = new(2050, 5, 1, 0, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => this.Now;
  }

  private sealed class Passthrough : ITransactionManager
  {
    public bool Inside;
    public async Task<Result<T>> Start<T>(Func<Task<Result<T>>> func)
    {
      this.Inside = true;
      try { return await func(); } finally { this.Inside = false; }
    }
  }

  internal sealed class Rig
  {
    public SavedCard? Card = new()
    {
      Id = Guid.NewGuid(),
      UserId = "user",
      Status = SavedCardStatus.Active,
      CreatedAt = DateTime.UtcNow,
      UpdatedAt = DateTime.UtcNow,
      ExpYear = 2051,
      ExpMonth = 1
    };
    public PrioritySettingsRecord Policies = new()
    {
      Policies = [new PriorityPolicyRecord
      { Name = "priority", Allow = true, FeeValue = 2, SlotCap = 3 }]
    };
    public Clock Time = new();
    public bool Live = true, Existing, Runs = true;
    public int PriorityCount, Creates, Events, Attached, Stored;
    public string[]? PricedRoles;
    // multi-slot: the quoted final price per departure time (default 10 for every time), the records handed to
    // CreateCore and AlreadyBooked, the party rows created and the database passport guard
    public Func<TimeOnly, decimal>? PriceAt;
    // multi-slot: a timetable (only these times run) and a schedule exclusion (these times are cancelled that day)
    public TimeOnly[]? Timetable, Excluded;
    public readonly List<BookingRecord> Created = [], Checked = [];
    public int Parties, GuardReads;
    public bool GuardOn = true;
    public UserRecord User = new() { Username = "Test", Roles = ["target"], ExtraRoles = ["extra"] };
    public StoredBookingSubmission? Previous;
    public StoredPurchase? PreviousPurchase;
    public BookingPrincipal? PurchasedBooking;
    public int WalletLocks;
    public PaymentMethod ExpectedMethod = PaymentMethod.Card;
    public Stub<IBookingRepository> BookingStub;
    public Stub<IBookingSubmissionRepository> SubmissionStub;
    public Stub<IBookingCreateCore> CreatorStub;
    public SubmitService Service;
    public ICostCalculator Costs;
    public ITimingRepository Timings;
    public IScheduleRepository Schedules;
    public IPrioritySettingsRepository Settings;
    public IBookingCdcRepository Cdc;

    public Rig()
    {
      var submissions = Stub<IBookingSubmissionRepository>.Make(out this.SubmissionStub);
      var creator = Stub<IBookingCreateCore>.Make(out this.CreatorStub);
      var bookings = Stub<IBookingRepository>.Make(out var bs);
      this.BookingStub = bs;
      var cards = Stub<ICardRepository>.Make(out var cs);
      var users = Stub<IUserRepository>.Make(out var us);
      this.Costs = Stub<ICostCalculator>.Make(out var cost);
      this.Timings = Stub<ITimingRepository>.Make(out var ts);
      this.Schedules = Stub<IScheduleRepository>.Make(out var ss);
      this.Settings = Stub<IPrioritySettingsRepository>.Make(out var ps);
      this.Cdc = Stub<IBookingCdcRepository>.Make(out var cdc);
      var transaction = new Passthrough();
      this.SubmissionStub.Handlers["LockUser"] = _ =>
      {
        transaction.Inside.Should().BeTrue();
        return Task.FromResult(new Result<bool>(this.Live));
      };
      this.SubmissionStub.Handlers["Get"] = _ => Task.FromResult(new Result<StoredIdempotency?>(
        this.Previous != null ? new StoredIdempotency(this.Previous.RequestHash, JsonSerializer.SerializeToElement(this.Previous.Result))
        : this.PreviousPurchase != null ? new StoredIdempotency(this.PreviousPurchase.RequestHash, JsonSerializer.SerializeToElement(this.PreviousPurchase.Result))
        : null));
      this.SubmissionStub.Handlers["CreatePurchase"] = a =>
      {
        this.Stored++;
        this.PreviousPurchase = (StoredPurchase)a[5]!;
        return Task.FromResult(new Unit().ToResult());
      };
      this.SubmissionStub.Handlers["LockWallet"] = _ => { this.WalletLocks++; return Task.FromResult(new Unit().ToResult()); };
      bs.Handlers["Get"] = a => Task.FromResult(new Result<Booking?>(
        this.PurchasedBooking != null && (Guid)a[1]! == this.PurchasedBooking.Id
          ? new Booking { Principal = this.PurchasedBooking, User = new UserPrincipal { Id = "user", Record = this.User }, Transaction = null!, Wallet = null! }
          : null));
      this.SubmissionStub.Handlers["LockSlots"] = _ => Task.FromResult(new Unit().ToResult());
      this.SubmissionStub.Handlers["AlreadyBooked"] = a => { this.Checked.Add((BookingRecord)a[1]!); return Task.FromResult(new Result<bool>(this.Existing)); };
      this.SubmissionStub.Handlers["LockPassportGuard"] = _ => { this.GuardReads++; return Task.FromResult(new Result<bool>(this.GuardOn)); };
      this.SubmissionStub.Handlers["CreateParty"] = _ => { this.Parties++; return Task.FromResult(new Result<Guid>(Guid.NewGuid())); };
      this.SubmissionStub.Handlers["Create"] = _ => { this.Stored++; return Task.FromResult(new Unit().ToResult()); };
      this.SubmissionStub.Handlers["Attach"] = _ => { this.Attached++; return Task.FromResult(new Unit().ToResult()); };
      this.SubmissionStub.Handlers["StoreResponse"] = a => { this.Previous = (StoredBookingSubmission)a[1]!; return Task.FromResult(new Unit().ToResult()); };
      this.CreatorStub.Handlers["CreateCore"] = a =>
      {
        transaction.Inside.Should().BeTrue();
        ((PaymentMethod)a[4]!).Should().Be(this.ExpectedMethod);
        this.Creates++;
        this.Created.Add((BookingRecord)a[2]!);
        var created = Principal((BookingRecord)a[2]!) with { PaymentMethod = this.ExpectedMethod };
        this.PurchasedBooking = created;
        return Task.FromResult(new Result<BookingPrincipal>(created));
      };
      bs.Handlers["CountSlotPriority"] = _ => Task.FromResult(new Result<int>(this.PriorityCount));
      cs.Handlers["GetCurrent"] = _ => Task.FromResult(new Result<SavedCard?>(this.Card));
      us.Handlers["GetById"] = _ => Task.FromResult(new Result<User?>(new User
      {
        Principal = new UserPrincipal { Id = "user", Record = this.User },
        Wallet = new WalletPrincipal
        {
          Id = Guid.NewGuid(),
          UserId = "user",
          Record = new WalletRecord
          { Usable = 0, WithdrawReserve = 0, BookingReserve = 0 }
        },
      }));
      cost.Handlers["BookingCostDetail"] = a =>
      {
        this.PricedRoles = (string[])a[1]!;
        return Task.FromResult(new Result<MaterializedCost>(new MaterializedCost
        { Cost = 10, Final = this.PriceAt?.Invoke(((BookingRecord)a[2]!).Time) ?? 10, Subtotal = 10, PolicyLines = [], Discounts = [] }));
      };
      ts.Handlers["Get"] = _ => Task.FromResult(new Result<Timing?>(this.Runs && this.Timetable == null ? null : new Timing
      {
        Principal = new TimingPrincipal
        {
          Direction = TrainDirection.WToJ,
          Record = new TimingRecord { Timings = this.Timetable ?? [] }
        },
      }));
      ss.Handlers["Get"] = _ => Task.FromResult(new Result<Schedule?>(this.Excluded == null ? null : new Schedule
      {
        Principal = new SchedulePrincipal
        {
          Date = Travel,
          Record = new ScheduleRecord { Confirmed = true, JToWExcluded = [], WToJExcluded = this.Excluded },
        },
      }));
      ps.Handlers["GetCurrent"] = _ => Task.FromResult(new Result<PrioritySettingsRecord>(this.Policies));
      cdc.Handlers["Add"] = _ => { transaction.Inside.Should().BeFalse(); this.Events++; return Task.FromResult(new Unit().ToResult()); };
      this.Service = new SubmitService(submissions, creator, bookings, cards, users, this.Costs,
        this.Timings, this.Schedules, this.Settings, transaction, this.Cdc, this.Time);
    }

    public Task<Result<BookingSubmitResponse>> Submit(IReadOnlyList<BookingSubmitLine>? lines = null,
      string total = "10", string hash = "hash", string key = "key", int max = 10, string[]? roles = null,
      SlotAdmission? slots = null) =>
      this.Service.Submit("user", key, hash, new BookingSubmitRequest(lines ?? [Line()], total), roles, max, slots);
  }

  internal static BookingPrincipal Principal(BookingRecord rec) => new()
  {
    Id = Guid.NewGuid(),
    UserId = "user",
    CreatedAt = DateTime.UtcNow,
    Record = rec,
    Status = new BookingStatus { Status = BookStatus.Pending, CompletedAt = null },
    Complete = new BookingComplete { Ticket = null, TicketNumber = null, BookingNumber = null },
    PaymentMethod = PaymentMethod.Card,
  };

  public static TheoryData<int, int, bool> Counts => new()
    { { 0, 10, false }, { 1, 10, true }, { 10, 10, true }, { 11, 10, false },
      { 3, 2, false }, { 2, 2, true }, { 11, 100, false } };

  [Theory, MemberData(nameof(Counts))]
  public void EnforcesLineLimits(int count, int max, bool valid) =>
    SubmitService.ValidateCount(count, max).IsSuccess().Should().Be(valid);

  [Fact]
  public async Task QuoteCreatesNothingAndPricesWithTargetRolesAndExtraRoles()
  {
    var r = new Rig();
    var quote = (await r.Service.Quote("user", [Line(), Line("P456", true, "12")], null, 10)).Get();
    quote.Total.Should().Be("22");
    quote.Message.Should().Be("2 separate bookings");
    quote.Lines[1].PriorityFee.Should().Be(2);
    quote.Lines[1].Price.Final.Should().Be(10);
    r.PricedRoles.Should().BeEquivalentTo("target", "extra");
    r.Creates.Should().Be(0);
    r.Stored.Should().Be(0);
    r.SubmissionStub.Calls.Should().NotContain(c => c.Name == "LockUser" || c.Name == "LockSlots");
  }

  [Fact]
  public async Task SelfPurchaseUsesTokenRolesInsteadOfPersistedRoles()
  {
    var r = new Rig();
    (await r.Submit(roles: ["token"])).IsSuccess().Should().BeTrue();
    r.PricedRoles.Should().BeEquivalentTo("token", "extra");
  }

  public static TheoryData<string> Problems => new()
    { "past_cutoff", "not_running", "duplicate_line", "already_booked", "card_expires_before_trip",
      "priority_full", "priority_unavailable", "price_changed" };

  [Theory, MemberData(nameof(Problems))]
  public async Task AnyBadLineRefusesEverythingWithIndexedProblems(string code)
  {
    var r = new Rig();
    var good = Line("FIRST");
    var bad = Line("SECOND");
    switch (code)
    {
      case "past_cutoff": bad = bad with { Booking = bad.Booking with { Date = new DateOnly(2040, 1, 1) } }; break;
      case "not_running": r.Runs = false; break;
      case "duplicate_line": bad = good; break;
      case "already_booked": r.Existing = true; break;
      case "card_expires_before_trip": r.Card = r.Card! with { ExpYear = 2049 }; break;
      case "priority_full": bad = bad with { Priority = true, ExpectedCost = "12" }; r.PriorityCount = 3; break;
      case "priority_unavailable": bad = bad with { Priority = true }; r.Policies = PrioritySettingsRecord.Default; break;
      case "price_changed": bad = bad with { ExpectedCost = "9" }; break;
    }
    var quote = (await r.Service.Quote("user", [good, bad], null, 10)).Get();
    quote.Lines[1].Problems.Should().Contain(code);
    var result = await r.Submit([good, bad], "20");
    var error = result.FailureOrDefault().Should().BeOfType<BookingSubmitException>().Subject;
    error.Status.Should().Be(422);
    error.Lines.Single(l => l.Index == 1).Problems.Should().Contain(code);
    r.Creates.Should().Be(0);
    r.Stored.Should().Be(0);
    r.Events.Should().Be(0);
  }

  [Fact]
  public async Task IncomingPriorityLinesTogetherMustFitTheCap()
  {
    var r = new Rig { PriorityCount = 2 };
    var result = await r.Submit([Line("ONE", true, "12"), Line("TWO", true, "12")], "24");
    var error = (BookingSubmitException)result.FailureOrDefault()!;
    error.Lines.Should().OnlyContain(l => l.Problems.Contains("priority_full"));
    r.Creates.Should().Be(0);
  }

  [Fact]
  public async Task SamePassportOnDifferentTrainsIsAllowed()
  {
    var r = new Rig();
    var second = Line() with { Booking = Line().Booking with { Time = new TimeOnly(9, 0) } };
    (await r.Submit([Line(), second], "20")).IsSuccess().Should().BeTrue();
    r.Creates.Should().Be(2);
    r.Attached.Should().Be(2);
    r.Events.Should().Be(1);
  }

  [Fact]
  public async Task SamePassportCaseIsADuplicate()
  {
    var result = await new Rig().Submit([Line("p123"), Line("P123")], "20");
    ((BookingSubmitException)result.FailureOrDefault()!).Lines.Should()
      .OnlyContain(l => l.Problems.Contains("duplicate_line"));
  }

  public static TheoryData<SavedCardStatus?> CardStates => new()
    { null, SavedCardStatus.Pending, SavedCardStatus.Invalid, SavedCardStatus.Removed, SavedCardStatus.Failed };

  [Theory, MemberData(nameof(CardStates))]
  public async Task RequiresAnActiveCard(SavedCardStatus? status)
  {
    var r = new Rig();
    r.Card = status == null ? null : r.Card! with { Status = status.Value };
    ((BookingSubmitException)(await r.Submit()).FailureOrDefault()!).Code.Should().Be("card_required");
    r.Creates.Should().Be(0);
  }

  [Fact]
  public async Task ExpiryMonthIncludesItsLastDay()
  {
    var r = new Rig();
    r.Card = r.Card! with { ExpYear = 2050, ExpMonth = 6 };
    (await r.Submit()).IsSuccess().Should().BeTrue();
  }

  [Fact]
  public async Task ReplaysStoredResponseEvenIfCardOrPricesHaveChanged()
  {
    var r = new Rig();
    var first = (await r.Submit()).Get();
    r.Card = null;
    r.Time.Now = r.Time.Now.AddYears(1);
    var replay = (await r.Submit()).Get();
    replay.Should().BeEquivalentTo(first);
    r.Creates.Should().Be(1);
    r.Events.Should().Be(1);
    r.SubmissionStub.Calls.First().Name.Should().Be("LockUser");
  }

  [Fact]
  public async Task DifferentBodyWithSameKeyIsConflict()
  {
    var r = new Rig();
    await r.Submit();
    var error = (BookingSubmitException)(await r.Submit(hash: "different")).FailureOrDefault()!;
    error.Status.Should().Be(409);
    r.Creates.Should().Be(1);
  }

  [Fact]
  public async Task ErasedUserCannotReplayOrCreate()
  {
    var r = new Rig { Live = false };
    ((BookingSubmitException)(await r.Submit()).FailureOrDefault()!).Code.Should().Be("user_unavailable");
    r.SubmissionStub.Calls.Should().ContainSingle(c => c.Name == "LockUser");
  }

  [Fact]
  public async Task TotalMustMatchAndNoPartialCreateIsAttempted()
  {
    var r = new Rig();
    ((BookingSubmitException)(await r.Submit(total: "11")).FailureOrDefault()!).Code.Should().Be("price_changed");
    r.Creates.Should().Be(0);
  }

  [Fact]
  public async Task PercentPriorityFeeIsQuotedOnTheTicketPriceAndAddedOnlyOnce()
  {
    var r = new Rig
    {
      Policies = new PrioritySettingsRecord
      {
        Policies = [new PriorityPolicyRecord
      { Name = "percent", Allow = true, FeeKind = PriorityFeeKind.Percent, FeeValue = 15 }]
      }
    };
    var quote = (await r.Service.Quote("user", [Line(priority: true, expected: "11.5")], null, 10)).Get();
    quote.Total.Should().Be("11.5");
    quote.Lines[0].PriorityFee.Should().Be(1.5m);
    (await r.Submit([Line(priority: true, expected: "11.5")], "11.5")).IsSuccess().Should().BeTrue();
    r.CreatorStub.Calls.Single(c => c.Name == "CreateCore").Args[1].Should().Be(10m);
  }

  [Fact]
  public async Task CutoffCrossedDuringCreateReturnsAnIndexed422AndNoCdc()
  {
    var r = new Rig();
    r.CreatorStub.Handlers["CreateCore"] = _ => Task.FromResult((Result<BookingPrincipal>)
      new Domain.Exceptions.InvalidBookingOperationException("Cutoff", BookStatus.Pending, BookingOperations.Purchase));
    var error = (BookingSubmitException)(await r.Submit()).FailureOrDefault()!;
    error.Status.Should().Be(422);
    error.Lines.Single(l => l.Index == 0).Problems.Should().Contain("past_cutoff");
    r.Events.Should().Be(0);
  }

  [Fact]
  public async Task DomainBoundaryAlsoRequiresExpectedQuotes()
  {
    var r = new Rig();
    var error = (BookingSubmitException)(await r.Submit([Line() with { ExpectedCost = null }])).FailureOrDefault()!;
    error.Code.Should().Be("invalid_quote");
    r.Creates.Should().Be(0);
  }

  public static TheoryData<string> Keys => new() { "", " ", new string('k', 129) };

  [Theory, MemberData(nameof(Keys))]
  public async Task IdempotencyKeyIsRequiredAndBounded(string key)
  {
    var r = new Rig();
    ((BookingSubmitException)(await r.Submit(key: key)).FailureOrDefault()!).Status.Should().Be(400);
    r.Creates.Should().Be(0);
  }

  [Fact]
  public void WireValidatorRequiresCanonicalPerLineAndTotalQuotes()
  {
    var line = new BookingLineReq("01-06-2050", "08:00:00", "WToJ",
      new BookingPassengerReq("Test Passenger", "M", "01-01-2060", "P123"));
    var validator = new SubmitBookingLinesReqValidator();
    validator.Validate(new SubmitBookingLinesReq([line], "10")).IsValid.Should().BeFalse();
    validator.Validate(new SubmitBookingLinesReq([line with { ExpectedCost = "10" }], "10")).IsValid.Should().BeTrue();
    validator.Validate(new SubmitBookingLinesReq([line with { ExpectedCost = "10.00" }], "10")).IsValid.Should().BeFalse();
    validator.Validate(new SubmitBookingLinesReq([line with { ExpectedCost = "10" }], "10.00")).IsValid.Should().BeFalse();
  }

  [Fact]
  public void RequestHashIncludesPassengerPriorityAndExpectedCosts()
  {
    var line = new BookingLineReq("01-06-2050", "08:00:00", "WToJ",
      new BookingPassengerReq("Test Passenger", "M", "01-01-2060", "P123"), ExpectedCost: "10");
    var request = new SubmitBookingLinesReq([line], "10");
    request.RequestHash().Should().Be(new SubmitBookingLinesReq([line], "10").RequestHash());
    request.RequestHash().Should().NotBe((request with { Lines = [line with { Priority = true }] }).RequestHash());
    request.RequestHash().Should().NotBe((request with { Lines = [line with { Passenger = line.Passenger with { PassportNumber = "P456" } }] }).RequestHash());
    request.RequestHash().Should().NotBe((request with { ExpectedTotal = "11" }).RequestHash());
  }
}
