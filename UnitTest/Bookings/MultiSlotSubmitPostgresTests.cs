using System.Security.Cryptography;
using System.Text.Json;
using App.Modules.Bookings;
using App.Modules.Bookings.Data;
using App.Modules.Cards.Data;
using App.Modules.Timings.Data;
using App.Modules.Transactions.Data;
using App.Modules.Users.Data;
using App.Modules.Wallets.Data;
using App.StartUp.Database;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Booking;
using Domain.Card;
using Domain.Timings;
using Domain.Transaction;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using UnitTest.Cards;

namespace UnitTest.Bookings;

// Opt in with ZINC_TEST_PG. The one-ticket duplicate scope of the multi-slot plan section 4.1.6 against a real database:
// the requested sets, the widened statuses, the mixed ordinary pairs and the slot locks of every requested time.
[Collection("MultiSlotSafety")]
public class MultiSlotSubmitPostgresTests : IAsyncLifetime
{
  private static readonly string? Conn = Environment.GetEnvironmentVariable("ZINC_TEST_PG");
  private static TimeOnly T(int h, int m = 0) => new(h, m);

  public Task InitializeAsync() => Task.CompletedTask;

  public async Task DisposeAsync()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    await PgMigrate.Once(db);
    await db.MultiSlotSafety.Where(x => x.Id == 1).ExecuteUpdateAsync(s => s.SetProperty(x => x.PassportGuard, false));
  }

  private sealed class Monitor(Dictionary<string, DatabaseOption> value) : IOptionsMonitor<Dictionary<string, DatabaseOption>>
  {
    public Dictionary<string, DatabaseOption> CurrentValue => value;
    public Dictionary<string, DatabaseOption> Get(string? name) => value;
    public IDisposable? OnChange(Action<Dictionary<string, DatabaseOption>, string?> listener) => null;
  }

  private static MainDbContext NewDb(string? connection = null)
  {
    var conn = new NpgsqlConnectionStringBuilder(connection ?? Conn!);
    return new MainDbContext(new Monitor(new()
    {
      [MainDbContext.Key] = new DatabaseOption
      {
        Host = conn.Host!,
        Port = conn.Port,
        Database = conn.Database!,
        User = conn.Username!,
        Password = conn.Password!
      },
    }), NullLoggerFactory.Instance);
  }

  private static async Task<string> NewUser(MainDbContext db)
  {
    await PgMigrate.Once(db);
    await db.MultiSlotSafety.Where(x => x.Id == 1).ExecuteUpdateAsync(s => s
      .SetProperty(x => x.PassportGuard, true)
      .SetProperty(x => x.PassportKeyId, MultiSlotLifecyclePostgresTests.Keyer.Identity)
      .SetProperty(x => x.PassportBackfillAt, DateTime.UtcNow)
      .SetProperty(x => x.TicketBackfillAt, DateTime.UtcNow));
    var id = "ms_" + Guid.NewGuid().ToString("N");
    db.Users.Add(new UserData { Id = id, Username = id });
    db.Wallets.Add(new WalletData { Id = Guid.NewGuid(), UserId = id, Usable = 25 });
    await db.SaveChangesAsync();
    var cards = new CardRepository(db, TimeProvider.System, NullLogger<CardRepository>.Instance);
    (await cards.SaveCustomer(id, "customer_" + id)).IsSuccess().Should().BeTrue();
    var pending = (await cards.CreatePending(id)).Get();
    (await cards.Activate(pending.Id, new VerifiedCard
    {
      ConsentId = "test_" + Guid.NewGuid().ToString("N"),
      ExpYear = 9999,
      ExpMonth = 12
    })).IsSuccess().Should().BeTrue();
    return id;
  }

  private static DateOnly Day() => new DateOnly(2100, 1, 1).AddDays(Random.Shared.Next(0, 1_000_000));

  private enum Cancel { None, Open, Confirmed }

  private sealed record Seed(
    TimeOnly Time,
    BookStatus Status = BookStatus.Pending,
    TimeOnly[]? Options = null,
    bool Party = false,
    TimeOnly? Pin = null,
    string? BookingNo = null,
    bool EverBuying = false,
    bool PayStarted = false,
    bool FenceResolved = false,
    Cancel Cancellation = Cancel.None,
    PaymentMethod Method = PaymentMethod.Card);

  private static async Task<Guid> Insert(MainDbContext db, string user, string passport, DateOnly date, Seed s)
  {
    var wallet = await db.Wallets.AsNoTracking().SingleAsync(w => w.UserId == user);
    var tx = new TransactionData
    {
      Id = Guid.NewGuid(),
      CreatedAt = DateTime.UtcNow,
      Name = "t",
      Description = "t",
      TransactionType = (short)(s.Method == PaymentMethod.Card ? 16 : 0),
      Amount = 10m,
      From = "a",
      To = "b",
      WalletId = wallet.Id,
    };
    db.Transactions.Add(tx);
    Guid? party = null;
    if (s.Party)
    {
      party = Guid.NewGuid();
      db.BookingParties.Add(new BookingPartyData { Id = party.Value, UserId = user, PinnedTime = s.Pin, CreatedAt = DateTime.UtcNow });
    }
    var row = new BookingData
    {
      Id = Guid.NewGuid(),
      CreatedAt = DateTime.UtcNow,
      Status = (byte)s.Status,
      PaymentMethod = (byte)s.Method,
      Date = date,
      Time = s.Time,
      Direction = TrainDirection.WToJ.ToData(),
      SlotOptions = s.Options,
      LastSlotTime = s.Options?.Max(),
      PartyId = party,
      BookingNo = s.BookingNo,
      LastBuyingAt = s.EverBuying ? DateTime.UtcNow : null,
      PayStartedAt = s.PayStarted ? DateTime.UtcNow : null,
      FenceResolvedAt = s.FenceResolved ? DateTime.UtcNow : null,
      Passenger = new BookingPassengerData
      {
        FullName = "Pax",
        Gender = 0,
        PassportExpiry = new DateOnly(2200, 1, 1),
        PassportNumber = passport,
      },
      UserId = user,
      TransactionId = tx.Id,
    };
    db.Bookings.Add(row);
    if (s.Cancellation != Cancel.None)
      db.BookingCancellations.Add(new BookingCancellationData
      {
        Id = row.Id,
        CreatedAt = DateTime.UtcNow,
        ConfirmedAt = s.Cancellation == Cancel.Confirmed ? DateTime.UtcNow : null,
      });
    await db.SaveChangesAsync();
    return row.Id;
  }

  private static BookingRecord Line(DateOnly date, string passport, TimeOnly time, TimeOnly[]? options = null, bool party = false) =>
    BookingSubmitTests.Line(passport).Booking with
    {
      Date = date,
      Time = time,
      SlotOptions = options,
      LastSlotTime = options?.Max(),
      PartyId = party ? Guid.Empty : null,
    };

  private static async Task<bool> Blocked(MainDbContext db, string user, BookingRecord line) =>
    await BookingSlots.ActiveBookings(db, user, line) > 0;

  // ---- ordinary vs ordinary keeps today's exact rule ----

  [Fact]
  public async Task OrdinaryAgainstOrdinaryKeepsTheExactTimeAndTheOldStatuses()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var date = Day();
    await Insert(db, user, "P1", date, new Seed(T(8)));
    (await Blocked(db, user, Line(date, "P1", T(8)))).Should().BeTrue();
    (await Blocked(db, user, Line(date, "p1", T(8)))).Should().BeTrue("the passport compares case-insensitively");
    (await Blocked(db, user, Line(date, "P1", T(9)))).Should().BeFalse();
    // the widened statuses never apply to an ordinary pair, whatever happened to the old row
    await Insert(db, user, "P2", date, new Seed(T(8), BookStatus.Terminated, EverBuying: true));
    await Insert(db, user, "P3", date, new Seed(T(8), BookStatus.Refunded, EverBuying: true));
    await Insert(db, user, "P4", date, new Seed(T(8), BookStatus.Cancelled, EverBuying: true, PayStarted: true));
    foreach (var p in new[] { "P2", "P3", "P4" })
      (await Blocked(db, user, Line(date, p, T(8)))).Should().BeFalse(p);
  }

  [Fact]
  public async Task FeatureAdmissionComparesThePassportNormalizedAndOrdinaryPairsDoNot()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var date = Day();
    await Insert(db, user, "ab-12 3", date, new Seed(T(8), Options: [T(8), T(9)]));
    await Insert(db, user, "xy-99", date, new Seed(T(8)));
    // a feature row on one side: punctuation and case do not dodge the overlap
    (await Blocked(db, user, Line(date, "AB123", T(9)))).Should().BeTrue();
    (await Blocked(db, user, Line(date, " Ab 123 ", T(10), [T(10), T(9)]))).Should().BeTrue();
    // an ordinary stored row against a feature line: normalized too
    (await Blocked(db, user, Line(date, "XY99", T(9), [T(9), T(8)]))).Should().BeTrue();
    // ordinary against ordinary: today's exact upper-case match only
    (await Blocked(db, user, Line(date, "XY99", T(8)))).Should().BeFalse();
    (await Blocked(db, user, Line(date, "XY-99", T(8)))).Should().BeTrue();
  }

  [Fact]
  public async Task AnotherAccountsBookingIsNeverCounted()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var mine = await NewUser(db);
    var other = await NewUser(db);
    var date = Day();
    await Insert(db, other, "P1", date, new Seed(T(8), Options: [T(8), T(9)]));
    (await Blocked(db, mine, Line(date, "P1", T(8)))).Should().BeFalse();
    (await Blocked(db, mine, Line(date, "P1", T(9), [T(9), T(10)]))).Should().BeFalse();
    (await Blocked(db, other, Line(date, "P1", T(9)))).Should().BeTrue();
  }

  // ---- the requested sets ----

  [Fact]
  public async Task AStoredMultiSlotBookingBlocksEveryTimeItRequested()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var date = Day();
    await Insert(db, user, "P1", date, new Seed(T(8), Options: [T(8), T(9)]));
    // the legacy single-time purchase (an ordinary record) on the SECOND requested time is a duplicate
    (await Blocked(db, user, Line(date, "P1", T(9)))).Should().BeTrue();
    (await Blocked(db, user, Line(date, "P1", T(8)))).Should().BeTrue();
    (await Blocked(db, user, Line(date, "P1", T(10)))).Should().BeFalse();
    // a new multi-slot line overlaps on any shared time, whichever side it is on
    (await Blocked(db, user, Line(date, "P1", T(10), [T(10), T(9)]))).Should().BeTrue();
    (await Blocked(db, user, Line(date, "P1", T(10), [T(10), T(11)]))).Should().BeFalse();
    // a together line (no options) is a feature line: the same rule
    (await Blocked(db, user, Line(date, "P1", T(9), party: true))).Should().BeTrue();
  }

  [Fact]
  public async Task DisjointRequestsOfOnePassportStayAllowedAndOtherDaysAndDirectionsNeverCollide()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var date = Day();
    await Insert(db, user, "P1", date, new Seed(T(8), Options: [T(8), T(9)]));
    (await Blocked(db, user, Line(date, "P1", T(18)))).Should().BeFalse();
    (await Blocked(db, user, Line(date, "P1", T(18), [T(18), T(19)]))).Should().BeFalse();
    (await Blocked(db, user, Line(date.AddDays(1), "P1", T(8), [T(8), T(9)]))).Should().BeFalse();
    (await Blocked(db, user, Line(date, "P1", T(8), [T(8), T(9)]) with { Direction = TrainDirection.JToW })).Should().BeFalse();
    (await Blocked(db, user, Line(date, "OTHER", T(8), [T(8), T(9)]))).Should().BeFalse();
  }

  [Fact]
  public async Task ThePartyPinAndTheAttemptTimeNeverChangeWhatWasRequested()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var date = Day();
    // requested 08:00 and 09:00; the party is pinned to 08:00 and the booking is Pending again on Time 08:00
    await Insert(db, user, "P1", date, new Seed(T(8), Options: [T(8), T(9)], Party: true, Pin: T(8)));
    (await Blocked(db, user, Line(date, "P1", T(9)))).Should().BeTrue("09:00 was requested; a pin cannot shrink the set");
    // bought at 09:00 (Time moved to the train) the 08:00 request is still part of the one ticket
    await Insert(db, user, "P2", date, new Seed(T(9), BookStatus.Completed, Options: [T(8), T(9)], BookingNo: "B1"));
    (await Blocked(db, user, Line(date, "P2", T(8)))).Should().BeTrue();
    // a party-only row (no options) keeps its single requested time
    await Insert(db, user, "P3", date, new Seed(T(8), Party: true, Pin: T(8)));
    (await Blocked(db, user, Line(date, "P3", T(9)))).Should().BeFalse();
    (await Blocked(db, user, Line(date, "P3", T(8)))).Should().BeTrue();
  }

  // ---- the widened statuses of a feature row ----

  [Fact]
  public async Task OnlyAnActiveFeatureRowOrAnUnresolvedOneBlocks()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var date = Day();
    var line = Line(date, "P1", T(9));
    foreach (var done in new[] { BookStatus.Cancelled, BookStatus.Refunded, BookStatus.Duplicate })
      await Insert(db, user, "P1", date, new Seed(T(8), done, Options: [T(8), T(9)]));
    (await Blocked(db, user, line)).Should().BeFalse("ended feature rows without a fence do not block");
    foreach (var active in new[] { BookStatus.Pending, BookStatus.Buying, BookStatus.Recovering, BookStatus.RequireManualIntervention, BookStatus.Completed })
    {
      var p = "A" + (int)active;
      await Insert(db, user, p, date, new Seed(T(8), active, Options: [T(8), T(9)]));
      (await Blocked(db, user, Line(date, p, T(9)))).Should().BeTrue(active.ToString());
    }
  }

  [Fact]
  public async Task ATerminatedFeatureRowBlocksUntilItsKtmbCancellationIsConfirmed()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var date = Day();
    await Insert(db, user, "OPEN", date, new Seed(T(8), BookStatus.Terminated, Options: [T(8), T(9)], BookingNo: "B", Cancellation: Cancel.Open));
    await Insert(db, user, "DONE", date, new Seed(T(8), BookStatus.Terminated, Options: [T(8), T(9)], BookingNo: "B", Cancellation: Cancel.Confirmed));
    await Insert(db, user, "NONE", date, new Seed(T(8), BookStatus.Terminated, Options: [T(8), T(9)], BookingNo: "B"));
    (await Blocked(db, user, Line(date, "OPEN", T(9)))).Should().BeTrue();
    (await Blocked(db, user, Line(date, "DONE", T(9)))).Should().BeFalse();
    (await Blocked(db, user, Line(date, "NONE", T(9)))).Should().BeFalse("a feature row's termination is tracked by its cancellation row only");
  }

  [Fact]
  public async Task AnEndedFeatureRowWithAnUnresolvedFenceKeepsBlockingUntilTheSweep()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var date = Day();
    await Insert(db, user, "FENCED", date, new Seed(T(8), BookStatus.Refunded, Options: [T(8), T(9)], PayStarted: true));
    await Insert(db, user, "SWEPT", date, new Seed(T(8), BookStatus.Refunded, Options: [T(8), T(9)], PayStarted: true, FenceResolved: true));
    await Insert(db, user, "TICKET", date, new Seed(T(8), BookStatus.Refunded, Options: [T(8), T(9)], PayStarted: true, BookingNo: "B"));
    (await Blocked(db, user, Line(date, "FENCED", T(9)))).Should().BeTrue();
    (await Blocked(db, user, Line(date, "SWEPT", T(9)))).Should().BeFalse();
    (await Blocked(db, user, Line(date, "TICKET", T(9)))).Should().BeFalse("a row with a booking number is tracked by its ticket, not the fence");
  }

  // ---- mixed pairs: a feature line against an ordinary row ----

  [Fact]
  public async Task AnOrdinaryWalletTerminationWithNoCancellationRowBlocksAFeatureLineUntilDeparture()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var date = Day();
    await Insert(db, user, "WALLET", date, new Seed(T(8), BookStatus.Terminated, BookingNo: "B", Method: PaymentMethod.Wallet));
    await Insert(db, user, "OPEN", date, new Seed(T(8), BookStatus.Terminated, BookingNo: "B", Cancellation: Cancel.Open));
    await Insert(db, user, "DONE", date, new Seed(T(8), BookStatus.Terminated, BookingNo: "B", Cancellation: Cancel.Confirmed));
    foreach (var p in new[] { "WALLET", "OPEN" })
      (await Blocked(db, user, Line(date, p, T(9), [T(9), T(8)]))).Should().BeTrue(p);
    (await Blocked(db, user, Line(date, "DONE", T(9), [T(9), T(8)]))).Should().BeFalse("a positive confirmation unblocks it");
    // ordinary vs ordinary never looks at the termination
    (await Blocked(db, user, Line(date, "WALLET", T(8)))).Should().BeFalse();
    // once its departure has passed the old ticket cannot be live on that train any more
    var past = new DateOnly(2020, 1, 1);
    await Insert(db, user, "GONE", past, new Seed(T(8), BookStatus.Terminated, BookingNo: "B", Method: PaymentMethod.Wallet));
    (await Blocked(db, user, Line(past, "GONE", T(9), [T(9), T(8)]))).Should().BeFalse();
  }

  [Fact]
  public async Task AnOrdinaryRowThatEverEnteredBuyingAndEndedWithoutATicketBlocksAFeatureLineUntilDeparture()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var date = Day();
    await Insert(db, user, "CANCELLED", date, new Seed(T(8), BookStatus.Cancelled, EverBuying: true));
    await Insert(db, user, "REFUNDED", date, new Seed(T(8), BookStatus.Refunded, EverBuying: true));
    await Insert(db, user, "NEVER", date, new Seed(T(8), BookStatus.Cancelled));
    await Insert(db, user, "TICKET", date, new Seed(T(8), BookStatus.Refunded, EverBuying: true, BookingNo: "B"));
    foreach (var p in new[] { "CANCELLED", "REFUNDED" })
      (await Blocked(db, user, Line(date, p, T(9), [T(9), T(8)]))).Should().BeTrue(p);
    (await Blocked(db, user, Line(date, "NEVER", T(9), [T(9), T(8)]))).Should().BeFalse("it never reached Buying, so no Pay can be in flight");
    (await Blocked(db, user, Line(date, "TICKET", T(9), [T(9), T(8)]))).Should().BeFalse();
    // only the overlapping time matters, and the legacy ordinary line keeps today's rule
    (await Blocked(db, user, Line(date, "REFUNDED", T(10), [T(10), T(11)]))).Should().BeFalse();
    (await Blocked(db, user, Line(date, "REFUNDED", T(8)))).Should().BeFalse();
    var past = new DateOnly(2020, 1, 1);
    await Insert(db, user, "OLD", past, new Seed(T(8), BookStatus.Cancelled, EverBuying: true));
    (await Blocked(db, user, Line(past, "OLD", T(9), [T(9), T(8)]))).Should().BeFalse();
  }

  // ---- locks ----

  [Fact]
  public async Task AMultiSlotLineHoldsTheSlotLockOfEveryRequestedTime()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var date = Day();
    await using var tx = await db.Database.BeginTransactionAsync();
    await BookingSlots.LockUserThenSlots(db, user, [Line(date, "P1", T(8), [T(8), T(9), T(7, 30)])]);
    await using var other = new NpgsqlConnection(Conn);
    await other.OpenAsync();
    async Task<bool> TryLock(TimeOnly time)
    {
      await using var cmd = new NpgsqlCommand("SELECT pg_try_advisory_xact_lock(hashtextextended($1, 0))", other);
      cmd.Parameters.Add(new NpgsqlParameter { Value = BookingSlots.Key(date, time, TrainDirection.WToJ) });
      await using var t = await other.BeginTransactionAsync();
      cmd.Transaction = t;
      var got = (bool)(await cmd.ExecuteScalarAsync())!;
      await t.RollbackAsync();
      return got;
    }
    (await TryLock(T(8))).Should().BeFalse();
    (await TryLock(T(9))).Should().BeFalse();
    (await TryLock(T(7, 30))).Should().BeFalse();
    (await TryLock(T(10))).Should().BeTrue("a time that was not requested stays free");
    await tx.RollbackAsync();
    (await TryLock(T(9))).Should().BeTrue();
  }

  // ---- end to end through the real repositories ----

  // Only inserts a transaction barrier AFTER the production repository acquired
  // the real shared guard lock and read the database state; it never stubs it.
  private sealed class PausedAdmission(BookingSubmissionRepository inner) : IBookingSubmissionRepository
  {
    public readonly TaskCompletionSource Locked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<Result<bool>> LockUser(string userId) => inner.LockUser(userId);
    public Task<Result<StoredIdempotency?>> Get(string userId, string key) => inner.Get(userId, key);
    public Task<Result<Unit>> LockSlots(IReadOnlyList<BookingSubmitLine> lines) => inner.LockSlots(lines);
    public Task<Result<bool>> AlreadyBooked(string userId, BookingRecord line) => inner.AlreadyBooked(userId, line);
    public async Task<Result<bool>> LockPassportGuard()
    {
      var result = await inner.LockPassportGuard();
      this.Locked.TrySetResult();
      await this.Release.Task.WaitAsync(TimeSpan.FromSeconds(30));
      return result;
    }
    public Task<Result<Guid>> CreateParty(string userId) => inner.CreateParty(userId);
    public Task<Result<Unit>> Create(Guid id, string userId, string key, Guid? cardId, StoredBookingSubmission response) =>
      inner.Create(id, userId, key, cardId, response);
    public Task<Result<Unit>> Attach(Guid bookingId, Guid submissionId, bool priority, decimal fee) =>
      inner.Attach(bookingId, submissionId, priority, fee);
    public Task<Result<Unit>> StoreResponse(Guid id, StoredBookingSubmission response) => inner.StoreResponse(id, response);
    public Task<Result<Unit>> CreatePurchase(Guid id, string userId, string key, Guid? cardId, decimal total, StoredPurchase response) =>
      inner.CreatePurchase(id, userId, key, cardId, total, response);
    public Task<Result<Unit>> LockWallet(string userId) => inner.LockWallet(userId);
  }

  private sealed class Events : IBookingCdcRepository
  {
    public Task<Result<Unit>> Add(string action) => Task.FromResult(new Unit().ToResult());
  }

  private static SubmitService Service(MainDbContext db, IBookingSubmissionRepository? submissions = null,
    Func<IBookingCreateCore, IBookingCreateCore>? decorateCreator = null,
    Domain.PayNow.IPayNowOrderRepository? payNowOrders = null)
  {
    var rig = new BookingSubmitTests.Rig();
    var events = new Events();
    var repository = new BookingRepository(db, NullLogger<BookingRepository>.Instance, events,
      MultiSlotLifecyclePostgresTests.Keyer);
    var users = new UserRepository(db, NullLogger<UserRepository>.Instance);
    var transaction = new App.Modules.System.TransactionManager(NullLogger<App.Modules.System.TransactionManager>.Instance);
    var legacy = new BookingService(repository, null!,
      new WalletRepository(db, NullLogger<WalletRepository>.Instance),
      new TransactionRepository(db, NullLogger<TransactionRepository>.Instance), transaction,
      new TransactionGenerator(), null!, null!, events, null!, rig.Settings, null!, users,
      NullLogger<BookingService>.Instance, rig.Time);
    return new SubmitService(submissions ?? new BookingSubmissionRepository(db), decorateCreator?.Invoke(legacy) ?? legacy, repository,
      new CardRepository(db, TimeProvider.System, NullLogger<CardRepository>.Instance), users,
      rig.Costs, rig.Timings, rig.Schedules, rig.Settings, transaction, events, rig.Time, payNowOrders);
  }

  private static string Hash(BookingSubmitRequest request) =>
    Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request)));

  private static Task<Result<Domain.PayNow.PayNowPayee?>> Payee() =>
    Task.FromResult(((Domain.PayNow.PayNowPayee?)new Domain.PayNow.PayNowPayee("Tan Wei Ming", "+6591234567")).ToResult());

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task AnUnpaidPayNowOrderBlocksOverlappingFeatureAdmissionUntilItIsCancelled(bool paid)
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var date = Day();
    var orders = new App.Modules.PayNow.Data.PayNowOrderRepository(db, TimeProvider.System,
      NullLogger<App.Modules.PayNow.Data.PayNowOrderRepository>.Instance);
    var service = Service(db, payNowOrders: orders);
    var ordinary = new BookingSubmitRequest([Submitted(date, "P1", T(8))], "10");
    var created = (await service.SubmitPayNow(user, "unpaid", "paynow:" + Hash(ordinary), ordinary,
      null, 10, Payee, TimeSpan.FromMinutes(10), "SGD")).Get();
    var feature = new BookingSubmitRequest([Submitted(date, "P1", T(9), false, T(8))], "10");
    var refused = await service.Submit(user, "overlap", Hash(feature), feature, null, 10, new SlotAdmission(true, true));
    refused.FailureOrDefault().Should().BeOfType<BookingSubmitException>().Which.Lines.Single().Problems.Should().Contain("already_booked");
    await using (var tx = await db.Database.BeginTransactionAsync())
    {
      if (paid)
      {
        (await orders.SetStatus(created.OrderId, Domain.PayNow.PayNowOrderStatus.Paid, DateTime.UtcNow, 10m)).IsSuccess().Should().BeTrue();
        (await orders.ActivateBookings(created.OrderId)).Get().Should().ContainSingle();
      }
      else
      {
        (await orders.SetStatus(created.OrderId, Domain.PayNow.PayNowOrderStatus.Expired, DateTime.UtcNow)).IsSuccess().Should().BeTrue();
        (await orders.CancelBookings(created.OrderId, DateTime.UtcNow)).Get().Should().Be(1);
      }
      await tx.CommitAsync();
    }
    if (!paid)
      (await service.Submit(user, "released", Hash(feature), feature, null, 10, new SlotAdmission(true, true)))
        .IsSuccess().Should().BeTrue("expiry released the unpaid passenger reservation");
    var pending = await db.Bookings.AsNoTracking().Where(x => x.UserId == user && x.Status == (byte)BookStatus.Pending).ToListAsync();
    pending.Should().ContainSingle("payment promotion never creates overlapping Pending requests");
    (pending.Single().SlotOptions != null).Should().Be(!paid);
  }

  [Fact]
  public async Task AFeatureBookingFirstRefusesAnOverlappingPayNowOrderBeforeAnyOrderIsCreated()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var date = Day();
    var orders = new App.Modules.PayNow.Data.PayNowOrderRepository(db, TimeProvider.System,
      NullLogger<App.Modules.PayNow.Data.PayNowOrderRepository>.Instance);
    var service = Service(db, payNowOrders: orders);
    var feature = new BookingSubmitRequest([Submitted(date, "P1", T(9), false, T(8))], "10");
    (await service.Submit(user, "feature", Hash(feature), feature, null, 10, new SlotAdmission(true, true)))
      .IsSuccess().Should().BeTrue();
    var ordinary = new BookingSubmitRequest([Submitted(date, "P1", T(8))], "10");
    var refused = await service.SubmitPayNow(user, "paynow", "paynow:" + Hash(ordinary), ordinary,
      null, 10, Payee, TimeSpan.FromMinutes(10), "SGD");
    refused.FailureOrDefault().Should().BeOfType<BookingSubmitException>().Which.Lines.Single().Problems.Should().Contain("already_booked");
    (await db.PayNowOrders.AsNoTracking().CountAsync(x => x.UserId == user)).Should().Be(0);
    (await db.Bookings.AsNoTracking().CountAsync(x => x.UserId == user)).Should().Be(1);
  }

  private static BookingSubmitLine Submitted(DateOnly date, string passport, TimeOnly time, bool together = false, params TimeOnly[] alternatives) =>
    BookingSubmitTests.Line(passport) with
    {
      Booking = BookingSubmitTests.Line(passport).Booking with { Date = date, Time = time },
      AlternativeTimes = alternatives.Length == 0 ? null : alternatives,
      Together = together,
    };

  [Fact]
  public async Task AGuardOffToggleWaitsForTheRealFeatureSubmitCommitAndThenSeesItsDrainRow()
  {
    if (Conn == null) return;
    await using var shared = NewDb();
    await PgMigrate.Once(shared);
    var database = "zinc_ms_guard_" + Guid.NewGuid().ToString("N");
    var connection = new NpgsqlConnectionStringBuilder(Conn) { Database = database }.ConnectionString;
    await using var admin = new NpgsqlConnection(Conn);
    await admin.OpenAsync();
    await using (var create = new NpgsqlCommand($"CREATE DATABASE \"{database}\"", admin))
      await create.ExecuteNonQueryAsync();
    try
    {
      await using var setup = NewDb(connection);
      await setup.Database.MigrateAsync();
      var user = await NewUser(setup);
      var initialSafety = new MultiSlotSafetyService(setup, MultiSlotLifecyclePostgresTests.Keyer, NullLogger<MultiSlotSafetyService>.Instance);
      (await initialSafety.Drain(DateTimeOffset.UtcNow, int.MaxValue)).Should().BeEmpty("the new booking must be the only possible drain blocker");
      var request = new BookingSubmitRequest([Submitted(Day(), "P1", T(8), false, T(9))], "10");
      await using var writer = NewDb(connection);
      var paused = new PausedAdmission(new BookingSubmissionRepository(writer));
      var submit = Service(writer, paused).Submit(user, "guard-race", Hash(request), request, null, 10, new SlotAdmission(true, true));
      await paused.Locked.Task.WaitAsync(TimeSpan.FromSeconds(30));
      await using var toggleDb = NewDb(connection);
      await toggleDb.Database.OpenConnectionAsync();
      var pid = await toggleDb.Database.SqlQueryRaw<int>("SELECT pg_backend_pid() AS \"Value\"").SingleAsync();
      var safety = new MultiSlotSafetyService(toggleDb, MultiSlotLifecyclePostgresTests.Keyer, NullLogger<MultiSlotSafetyService>.Instance);
      var toggle = safety.GuardOff("test", DateTimeOffset.UtcNow);
      try
      {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        bool waiting;
        do
        {
          waiting = await setup.Database.SqlQueryRaw<bool>(
            "SELECT EXISTS (SELECT 1 FROM pg_locks WHERE pid = {0} AND locktype = 'advisory' AND NOT granted) AS \"Value\"", pid).SingleAsync();
          if (!waiting) await Task.Delay(10);
        } while (!waiting && !toggle.IsCompleted && DateTime.UtcNow < deadline);
        waiting.Should().BeTrue("GuardOff needs the exclusive lock held shared by the uncommitted feature admission");
        paused.Release.TrySetResult();
        var accepted = (await submit).Get();
        ((BookingSubmitException)(await toggle).FailureOrDefault()!).Code.Should().Be("drain_not_empty");
        (await safety.State()).PassportGuard.Should().BeTrue();
        (await safety.Drain(DateTimeOffset.UtcNow, int.MaxValue)).Should().Contain(x => x.Id == accepted.BookingIds.Single());
      }
      finally
      {
        paused.Release.TrySetResult();
        await submit;
        await toggle;
      }
    }
    finally
    {
      await using var cleanup = NewDb(connection);
      NpgsqlConnection.ClearPool((NpgsqlConnection)cleanup.Database.GetDbConnection());
      await using var drop = new NpgsqlCommand($"DROP DATABASE \"{database}\" WITH (FORCE)", admin);
      await drop.ExecuteNonQueryAsync();
    }
  }

  [Fact]
  public async Task AnOrdinaryAuthorisationRacingAnotherAccountsFeatureSubmitLosesAdoptionAndVoidsExactlyItsHold()
  {
    if (Conn == null) return;
    await using var setup = NewDb();
    var user = await NewUser(setup);
    var date = Day();
    var passport = "RACE" + Guid.NewGuid().ToString("N");
    var ordinary = await MultiSlotLifecyclePostgresTests.Seed(setup, passport, date, feature: false);
    var gateway = new FakePayGateway();
    var held = new MultiSlotPaymentLifecyclePostgresTests.HeldGateway(gateway, CardAuthKind.Authorized);
    var buying = MultiSlotLifecyclePostgresTests.Buy(ordinary.Id, T(8, 30), held);
    await held.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));
    await using var writer = NewDb();
    var paused = new PausedAdmission(new BookingSubmissionRepository(writer));
    var request = new BookingSubmitRequest([Submitted(date, passport, T(8, 30), false, T(9))], "10");
    var submit = Service(writer, paused).Submit(user, "ordinary-race", Hash(request), request, null, 10, new SlotAdmission(true, true));
    try
    {
      await paused.Locked.Task.WaitAsync(TimeSpan.FromSeconds(30));
      (await setup.Bookings.AsNoTracking().SingleAsync(x => x.Id == ordinary.Id)).Status.Should().Be((byte)BookStatus.Pending);
      paused.Release.TrySetResult();
      var feature = (await submit).Get().BookingIds.Single();
      var winner = await MultiSlotLifecyclePostgresTests.Buy(feature, T(9));
      winner.IsSuccess().Should().BeTrue(winner.FailureOrDefault()?.ToString());
      held.Release.TrySetResult();
      (await buying).IsFailure().Should().BeTrue("the final ordinary adoption rechecks the newly admitted feature passenger");
      await using var check = NewDb();
      (await check.Bookings.AsNoTracking().SingleAsync(x => x.Id == ordinary.Id)).Status.Should().Be((byte)BookStatus.Pending);
      (await check.Bookings.AsNoTracking().SingleAsync(x => x.Id == feature)).Status.Should().Be((byte)BookStatus.Buying);
      var losing = await check.CardCharges.AsNoTracking().SingleAsync(x => x.Id == held.ChargeId);
      losing.State.Should().Be((byte)CardChargeState.Voided);
      gateway.Voids.Should().Equal(losing.IntentId);
      var winning = await check.CardCharges.AsNoTracking().SingleAsync(x => x.Id == winner.Get()!.BuyAttemptId);
      winning.State.Should().Be((byte)CardChargeState.Authorized);
      winning.BookingId.Should().Be(feature);
    }
    finally
    {
      paused.Release.TrySetResult();
      held.Release.TrySetResult();
      await submit;
      await buying;
    }
  }

  [Fact]
  public async Task AStaleAdmissionCannotInsertAFeatureWithAnotherPassportKeyIdentity()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var different = new PassportKeyer(Options.Create(new BookingOption
    { PassportKeySecret = new string('H', 32) }));
    await db.MultiSlotSafety.Where(x => x.Id == 1).ExecuteUpdateAsync(s =>
      s.SetProperty(x => x.PassportKeyId, different.Identity));
    var request = new BookingSubmitRequest([Submitted(Day(), "P1", T(8), false, T(9))], "10");
    var result = await Service(db).Submit(user, "stale-identity", Hash(request), request, null, 10,
      new SlotAdmission(true, true));
    var failure = result.FailureOrDefault().Should().BeOfType<BookingSubmitException>().Subject;
    failure.Code.Should().Be("line_problems");
    failure.Lines.Single().Problems.Should().Contain("multi_slot_unavailable");
    (await db.Bookings.AsNoTracking().CountAsync(x => x.UserId == user)).Should().Be(0);
    (await db.BookingSubmissions.AsNoTracking().CountAsync(x => x.UserId == user)).Should().Be(0);
  }

  private sealed class WithdrawReadiness(IBookingCreateCore inner) : IBookingCreateCore
  {
    public async Task<Result<BookingPrincipal>> CreateCore(string userId, decimal cost, BookingRecord record,
      BookingPriceBreakdown? breakdown, PaymentMethod paymentMethod)
    {
      using (var separateWriter = new System.Transactions.TransactionScope(
        System.Transactions.TransactionScopeOption.Suppress, System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
      {
        await using var sweep = NewDb();
        await sweep.MultiSlotSafety.Where(x => x.Id == 1)
          .ExecuteUpdateAsync(s => s.SetProperty(x => x.PassportBackfillAt, (DateTime?)null));
        separateWriter.Complete();
      }
      return await inner.CreateCore(userId, cost, record, breakdown, paymentMethod);
    }
  }

  [Fact]
  public async Task AFeatureSubmitRechecksReadinessWithdrawnAfterQuoteBeforeItsCreate()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var request = new BookingSubmitRequest([Submitted(Day(), "P1", T(8), false, T(9))], "10");
    var service = Service(db, decorateCreator: inner => new WithdrawReadiness(inner));
    var result = await service.Submit(user, "withdrawn-readiness", Hash(request), request, null, 10,
      new SlotAdmission(true, true));
    var failure = result.FailureOrDefault().Should().BeOfType<BookingSubmitException>().Subject;
    failure.Code.Should().Be("line_problems");
    failure.Lines.Single().Problems.Should().Contain("multi_slot_unavailable");
    (await db.Bookings.AsNoTracking().CountAsync(x => x.UserId == user)).Should().Be(0);
    (await db.BookingSubmissions.AsNoTracking().CountAsync(x => x.UserId == user)).Should().Be(0);
  }

  [Fact]
  public async Task AFeatureSubmitPersistsTheRequestedSetsOnePartyAndRefusesAnOverlapOfTheSameAccount()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var date = Day();
    var service = Service(db);
    var slots = new SlotAdmission(true, true);
    var request = new BookingSubmitRequest(
      [Submitted(date, "ONE", T(8), true, T(9)), Submitted(date, "TWO", T(8), true, T(9)), Submitted(date, "THREE", T(18))], "30");
    var response = (await service.Submit(user, "k1", Hash(request), request, null, 10, slots)).Get();
    response.BookingIds.Should().HaveCount(3);

    await using var check = NewDb();
    var rows = await check.Bookings.Where(b => b.UserId == user).OrderBy(b => b.Time).ToListAsync();
    var together = rows.Where(b => b.SlotOptions != null).ToList();
    together.Should().HaveCount(2);
    var nine = T(9);
    var eight = T(8);
    together.Should().OnlyContain(b => b.PartyId != null && b.LastSlotTime == nine && b.Time == eight);
    together.Select(b => b.PartyId).Distinct().Should().ContainSingle();
    together[0].SlotOptions.Should().Equal(T(8), T(9));
    rows.Single(b => b.Time == T(18)).SlotOptions.Should().BeNull();
    rows.Single(b => b.Time == T(18)).PartyId.Should().BeNull();
    (await check.BookingParties.CountAsync(p => p.UserId == user)).Should().Be(1);

    // a later submit that shares ONE time with the stored request is refused, in either direction
    var overlap = new BookingSubmitRequest([Submitted(date, "ONE", T(10), false, T(9))], "10");
    var refused = await service.Submit(user, "k2", Hash(overlap), overlap, null, 10, slots);
    ((BookingSubmitException)refused.FailureOrDefault()!).Lines.Single().Problems.Should().Equal("already_booked");
    var legacy = new BookingSubmitRequest([Submitted(date, "TWO", T(9))], "10");
    var refusedLegacy = await service.Submit(user, "k3", Hash(legacy), legacy, null, 10, slots);
    ((BookingSubmitException)refusedLegacy.FailureOrDefault()!).Lines.Single().Problems.Should().Equal("already_booked");
    (await check.Bookings.CountAsync(b => b.UserId == user)).Should().Be(3);

    // a disjoint request of the same passport is still fine
    var disjoint = new BookingSubmitRequest([Submitted(date, "ONE", T(20))], "10");
    (await service.Submit(user, "k4", Hash(disjoint), disjoint, null, 10, slots)).IsSuccess().Should().BeTrue();
  }

  [Fact]
  public async Task TheLegacyPurchaseAppliesTheSameRequestedSetRule()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var date = Day();
    await Insert(db, user, "P1", date, new Seed(T(8), Options: [T(8), T(9)]));
    var repository = new BookingRepository(db, NullLogger<BookingRepository>.Instance, new Events());
    (await repository.AlreadyBookedCommitted(user, Line(date, "P1", T(9)))).Get().Should().BeTrue();
    (await repository.AlreadyBookedCommitted(user, Line(date, "P1", T(10)))).Get().Should().BeFalse();
  }

  [Fact]
  public async Task ACartRolledBackAtTheSecondLineLeavesNoPartyBooking()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var date = Day();
    FailSecondCreate? failure = null;
    var service = Service(db, decorateCreator: inner => failure = new FailSecondCreate(inner, db));
    // Both lines pass evaluation. The injected failure happens only after the
    // real first create has written a booking inside the cart transaction.
    var request = new BookingSubmitRequest(
      [Submitted(date, "ONE", T(8), true, T(9)), Submitted(date, "TWO", T(9), true, T(8))], "20");
    (await service.Submit(user, "k1", Hash(request), request, null, 10, new SlotAdmission(true, true))).IsFailure().Should().BeTrue();
    failure!.Calls.Should().Be(2);
    failure.FirstWritten.Should().BeTrue();
    await using var check = NewDb();
    (await check.Bookings.CountAsync(b => b.UserId == user)).Should().Be(0);
    (await check.BookingParties.CountAsync(p => p.UserId == user)).Should().Be(0);
    (await check.BookingSubmissions.CountAsync(s => s.UserId == user)).Should().Be(0);
  }

  private sealed class FailSecondCreate(IBookingCreateCore inner, MainDbContext db) : IBookingCreateCore
  {
    public int Calls;
    public bool FirstWritten;
    public async Task<Result<BookingPrincipal>> CreateCore(string userId, decimal cost, BookingRecord record,
      BookingPriceBreakdown? breakdown, PaymentMethod paymentMethod)
    {
      if (++this.Calls == 2)
        return new InvalidOperationException("Injected second-line create failure");
      var created = await inner.CreateCore(userId, cost, record, breakdown, paymentMethod);
      created.IsSuccess().Should().BeTrue(created.FailureOrDefault()?.ToString());
      this.FirstWritten = await db.Bookings.AnyAsync(b => b.Id == created.Get().Id);
      return created;
    }
  }
}
