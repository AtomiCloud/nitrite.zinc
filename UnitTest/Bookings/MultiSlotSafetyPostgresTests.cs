using System.Data;
using System.Data.Common;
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
using Domain.Exceptions;
using Domain.Timings;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using UnitTest.Cards;

namespace UnitTest.Bookings;

// Opt in with ZINC_TEST_PG. The multi-slot database safety foundation (multi-slot plan §4.3, §4.4, §7.1) against a real
// database: the one lock order, the claim guard, the passport guard and its toggle, the party pin, KTMB ticket ownership,
// the append-only evidence and the fence sweep. The guard is a global singleton, so this class shares the serialized
// MultiSlotSafety collection and always restores the guard to OFF.
[Collection("MultiSlotSafety")]
public class MultiSlotSafetyPostgresTests
{
  private static readonly string? Conn = Environment.GetEnvironmentVariable("ZINC_TEST_PG");
  private static TimeOnly T(int h, int m = 0) => new(h, m);
  private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

  private sealed class Monitor(Dictionary<string, DatabaseOption> value) : IOptionsMonitor<Dictionary<string, DatabaseOption>>
  {
    public Dictionary<string, DatabaseOption> CurrentValue => value;
    public Dictionary<string, DatabaseOption> Get(string? name) => value;
    public IDisposable? OnChange(Action<Dictionary<string, DatabaseOption>, string?> listener) => null;
  }

  private static MainDbContext NewDb(params IInterceptor[] interceptors)
  {
    var conn = new NpgsqlConnectionStringBuilder(Conn!);
    var options = new Monitor(new()
    {
      [MainDbContext.Key] = new DatabaseOption
      {
        Host = conn.Host!,
        Port = conn.Port,
        Database = conn.Database!,
        User = conn.Username!,
        Password = conn.Password ?? "",
      },
    });
    return interceptors.Length == 0 ? new MainDbContext(options, NullLoggerFactory.Instance)
      : new InterceptedDb(options, interceptors);
  }

  private sealed class InterceptedDb(IOptionsMonitor<Dictionary<string, DatabaseOption>> options,
    IInterceptor[] interceptors) : MainDbContext(options, NullLoggerFactory.Instance)
  {
    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
      base.OnConfiguring(optionsBuilder);
      optionsBuilder.AddInterceptors(interceptors);
    }
  }

  private sealed class FailCleanup : DbCommandInterceptor
  {
    public int Calls;
    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
      CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
      if (command.CommandText.Contains("SET \"PassportKey\" = NULL", StringComparison.Ordinal))
      {
        this.Calls++;
        throw new InvalidOperationException("Injected erased-key cleanup failure");
      }
      return ValueTask.FromResult(result);
    }
  }

  [Fact]
  public async Task AFailedErasedKeyCleanupStillRechecksAndWithdrawsStaleReadiness()
  {
    if (Conn == null) return;
    await using var setup = NewDb();
    var user = await NewUser(setup);
    var erased = await Insert(setup, user, Passport(), Past(), new Seed(T(8), BookStatus.Refunded));
    await setup.Bookings.Where(x => x.Id == erased).ExecuteUpdateAsync(s => s.SetProperty(x => x.Passenger.PassportNumber, ""));
    await Insert(setup, user, Passport(), Future(), new Seed(T(8), KeyedBy: OtherKeyer));
    await SetGuard(true);
    await setup.MultiSlotSafety.Where(x => x.Id == 1).ExecuteUpdateAsync(s => s.SetProperty(x => x.PassportBackfillAt, DateTime.UtcNow));
    try
    {
      var failure = new FailCleanup();
      await using var pod = NewDb(failure);
      var service = new MultiSlotSafetyService(pod, new FailingStamp(), NullLogger<MultiSlotSafetyService>.Instance);
      var result = await service.Sweep(Now);
      failure.Calls.Should().Be(1);
      result.KeysCleared.Should().Be(0);
      (await service.State()).PassportBackfillAt.Should().BeNull();
      (await setup.Bookings.AsNoTracking().SingleAsync(x => x.Id == erased)).PassportKey.Should().NotBeNull();
    }
    finally { await SetGuard(false); }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task UserHardDeletionKeepsTheBookingAndNamesTheMoreSpecificRefusal(bool retained)
  {
    if (Conn == null) return;
    await using var setup = NewDb();
    var user = await NewUser(setup);
    var id = await Insert(setup, user, Passport(), Future(), new Seed(T(8),
      Options: retained ? [T(8), T(9)] : null));
    if (retained)
    {
      setup.BookingAttemptEvidence.Add(new BookingAttemptEvidenceData
      {
        Id = Guid.NewGuid(), BookingId = id, AttemptId = Guid.NewGuid(), Kind = "observed", Train = T(8),
        BookingNumber = "retained", TicketNumber = "retained", CreatedAt = DateTime.UtcNow, Unreconciled = true,
      });
      await setup.SaveChangesAsync();
    }
    await using var deleting = NewDb();
    var result = await new UserRepository(deleting, NullLogger<UserRepository>.Instance).Delete(user);
    // a booking is a money record and never goes with its account; retained
    // attempt evidence on it is the more specific refusal
    if (retained)
      Code(result).Should().Be("feature_protected");
    else
      result.FailureOrDefault().Should().BeOfType<UserHasRecordsException>().Which.UserId.Should().Be(user);
    (await setup.Users.AsNoTracking().AnyAsync(x => x.Id == user)).Should().BeTrue();
    (await setup.Bookings.AsNoTracking().AnyAsync(x => x.Id == id)).Should().BeTrue();
    (await setup.BookingAttemptEvidence.AsNoTracking().CountAsync(x => x.BookingId == id)).Should().Be(retained ? 1 : 0);
  }

  private sealed class EvidenceAfterDeleteProbe(Guid booking) : DbCommandInterceptor
  {
    public bool Inserted;
    public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command,
      CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
    {
      if (!this.Inserted && command.CommandText.Contains("FROM \"BookingAttemptEvidence\"", StringComparison.Ordinal))
      {
        // The preflight SELECT already has its statement snapshot. Commit a
        // separate reporter before the later DELETE reaches its FK check.
        this.Inserted = true;
        await using var reporter = NewDb();
        reporter.BookingAttemptEvidence.Add(new BookingAttemptEvidenceData
        {
          Id = Guid.NewGuid(), BookingId = booking, AttemptId = Guid.NewGuid(), Kind = "observed", Train = T(8),
          BookingNumber = "raced", TicketNumber = "raced", CreatedAt = DateTime.UtcNow, Unreconciled = true,
        });
        await reporter.SaveChangesAsync(cancellationToken);
      }
      return result;
    }
  }

  [Fact]
  public async Task EvidenceCommittingAfterTheDeletePreflightStillRefusesDeletionAndSurvives()
  {
    if (Conn == null) return;
    await using var setup = NewDb();
    var user = await NewUser(setup);
    var id = await Insert(setup, user, Passport(), Future(), new Seed(T(8), Options: [T(8), T(9)]));
    var race = new EvidenceAfterDeleteProbe(id);
    await using var deleting = NewDb(race);
    var result = await new UserRepository(deleting, NullLogger<UserRepository>.Instance).Delete(user);
    race.Inserted.Should().BeTrue();
    // the booking check runs after the evidence check and refuses first, so the
    // DELETE never runs; the late evidence survives with its booking
    result.FailureOrDefault().Should().BeOfType<UserHasRecordsException>().Which.UserId.Should().Be(user);
    (await setup.Users.AsNoTracking().AnyAsync(x => x.Id == user)).Should().BeTrue();
    (await setup.Bookings.AsNoTracking().AnyAsync(x => x.Id == id)).Should().BeTrue();
    (await setup.BookingAttemptEvidence.AsNoTracking().CountAsync(x => x.BookingId == id)).Should().Be(1);
  }

  // commits a feature booking and its evidence on a separate connection right
  // before the account's DELETE executes: both checks have already seen
  // nothing, so the answer comes from the database alone
  private sealed class BookingAfterChecksProbe(string user) : DbCommandInterceptor
  {
    public Guid Booking;

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
      CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
      if (this.Booking == default && command.CommandText.Contains("DELETE FROM \"Users\"", StringComparison.Ordinal))
      {
        await using var reporter = NewDb();
        this.Booking = await Insert(reporter, user, Passport(), Future(), new Seed(T(8), Options: [T(8), T(9)]));
        reporter.BookingAttemptEvidence.Add(new BookingAttemptEvidenceData
        {
          Id = Guid.NewGuid(), BookingId = this.Booking, AttemptId = Guid.NewGuid(), Kind = "observed", Train = T(8),
          BookingNumber = "raced", TicketNumber = "raced", CreatedAt = DateTime.UtcNow, Unreconciled = true,
        });
        await reporter.SaveChangesAsync(cancellationToken);
      }
      return result;
    }
  }

  [Fact]
  public async Task ABookingAndItsEvidenceCommittingAfterBothChecksStillRefuseDeletionAndSurvive()
  {
    if (Conn == null) return;
    await using var setup = NewDb();
    var user = await NewUser(setup);
    var race = new BookingAfterChecksProbe(user);
    await using var deleting = NewDb(race);
    var result = await new UserRepository(deleting, NullLogger<UserRepository>.Instance).Delete(user);
    race.Booking.Should().NotBeEmpty();
    // Both checks saw nothing, so only the database stops the DELETE: the
    // booking's own foreign key (FK_Bookings_Users_UserId, RESTRICT) names the
    // booking refusal. The attempt evidence never has to stand in the way: a
    // booking is kept whether or not it carries any.
    result.FailureOrDefault().Should().BeOfType<UserHasRecordsException>().Which.UserId.Should().Be(user);
    (await setup.Users.AsNoTracking().AnyAsync(x => x.Id == user)).Should().BeTrue();
    (await setup.Bookings.AsNoTracking().AnyAsync(x => x.Id == race.Booking)).Should().BeTrue();
    (await setup.BookingAttemptEvidence.AsNoTracking().CountAsync(x => x.BookingId == race.Booking)).Should().Be(1);
  }

  // synthetic test secrets only
  private static readonly PassportKeyer Keyer = new(Options.Create(new BookingOption { PassportKeySecret = new string('s', 40) }));
  private static readonly PassportKeyer OtherKeyer = new(Options.Create(new BookingOption { PassportKeySecret = new string('o', 40) }));

  private sealed class Cdc : IBookingCdcRepository
  {
    public int Count;
    public Task<Result<Unit>> Add(string action)
    {
      Interlocked.Increment(ref this.Count);
      return Task.FromResult(new Unit().ToResult());
    }
  }

  private sealed class AdvancingClock(DateTimeOffset first, DateTimeOffset later, int initialReads = 1) : TimeProvider
  {
    private int reads;
    public override DateTimeOffset GetUtcNow() => Interlocked.Increment(ref this.reads) <= initialReads ? first : later;
  }

  [Fact]
  public async Task ACardAdoptionRechecksTheCutoffAfterItsPassengerAndChargeQueries()
  {
    if (Conn == null) return;
    await using var db = MultiSlotLifecyclePostgresTests.NewDb();
    await MultiSlotLifecyclePostgresTests.GuardOn(db);
    try
    {
    var booking = await MultiSlotLifecyclePostgresTests.Seed(db);
    var card = await db.SavedCards.AsNoTracking().SingleAsync(x => x.UserId == booking.UserId && x.Status == 1);
    var opening = new CardChargeRepository(db, TimeProvider.System, NullLogger<CardChargeRepository>.Instance);
    CardCharge charge;
    await using (var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted))
    {
      charge = (await opening.OpenAuthorizing(booking.Id, card.Id, booking.UserId, 10m)).Get()!;
      await tx.CommitAsync();
    }
    var cutoff = new DateTimeOffset(BookingPurchaseTiming.DepartureUtc(booking.Date, booking.Time)) - BookingSlotRules.ClosingBuffer;
    var clock = new AdvancingClock(cutoff.AddSeconds(-1), cutoff.AddSeconds(1), initialReads: 2);
    var adoption = new CardChargeRepository(db, clock, NullLogger<CardChargeRepository>.Instance);
    Code(await adoption.AuthorizeAndStartBuying(charge.Id, booking.Id, "too-late", booking.Time))
      .Should().Be("slot_not_acceptable");
    (await db.Bookings.AsNoTracking().SingleAsync(x => x.Id == booking.Id)).Status.Should().Be((byte)BookStatus.Pending);
    (await db.CardCharges.AsNoTracking().SingleAsync(x => x.Id == charge.Id)).State.Should().Be((byte)CardChargeState.Authorizing);
    }
    finally { await SetGuard(false); }
  }

  [Fact]
  public async Task ASweepWaitsForAReadinessRepairAndNeverOverwritesItsNewStamp()
  {
    if (Conn == null) return;
    await using var admin = NewDb();
    var user = await NewUser(admin);
    await SetGuard(false);
    (await new MultiSlotSafetyService(admin, Keyer, NullLogger<MultiSlotSafetyService>.Instance)
      .BackfillPassportKeys(Now)).IsSuccess().Should().BeTrue();
    var id = await Insert(admin, user, Passport(), Future(), new Seed(T(8), KeyedBy: OtherKeyer));
    await SetGuard(true);
    await using var tx = await admin.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
    await admin.Database.ExecuteSqlRawAsync("SELECT 1 FROM \"MultiSlotSafety\" WHERE \"Id\" = 1 FOR UPDATE");
    await using var pod = NewDb();
    await pod.Database.OpenConnectionAsync();
    var pid = await pod.Database.SqlQueryRaw<int>("SELECT pg_backend_pid() AS \"Value\"").SingleAsync();
    var sweep = new MultiSlotSafetyService(pod, new FailingStamp(), NullLogger<MultiSlotSafetyService>.Instance).Sweep(Now);
    try
    {
      var deadline = DateTime.UtcNow.AddSeconds(30);
      var waiting = false;
      do
      {
        waiting = await admin.Database.SqlQueryRaw<bool>(
          "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE pid = {0} AND wait_event_type = 'Lock') AS \"Value\"", pid).SingleAsync();
        if (!waiting) await Task.Delay(10);
      } while (!waiting && !sweep.IsCompleted && DateTime.UtcNow < deadline);
      waiting.Should().BeTrue("the sweep must wait for the readiness row before measuring un-keyed rows");
      Keyer.Stamp(await admin.Bookings.SingleAsync(x => x.Id == id));
      await admin.SaveChangesAsync();
      var repairedAt = new DateTime(Now.UtcTicks / 10 * 10, DateTimeKind.Utc).AddMinutes(1);
      await admin.MultiSlotSafety.Where(x => x.Id == 1).ExecuteUpdateAsync(s => s.SetProperty(x => x.PassportBackfillAt, repairedAt));
      await tx.CommitAsync();
      await sweep;
      (await MultiSlotGate.ReadState(admin)).PassportBackfillAt.Should().Be(repairedAt,
        "a clear measured before the repair must never erase the newer backfill stamp");
    }
    finally
    {
      await tx.DisposeAsync();
      try { await sweep; }
      finally { await SetGuard(false); }
    }
  }

  private sealed class FailingStamp : IPassportKeyer
  {
    public bool Configured => Keyer.Configured;
    public byte[]? Identity => Keyer.Identity;
    public byte[]? Key(string? passportNumber) => Keyer.Key(passportNumber);
    public void Stamp(BookingData data) => throw new InvalidOperationException("Injected key-batch failure");
  }

  [Fact]
  public async Task AwaitingPayNowHoldsDuplicateAdmissionButNotAPassportClaimAndItsLedgerCanBeBackfilled()
  {
    if (Conn == null) return;
    await using var db = MultiSlotLifecyclePostgresTests.NewDb();
    await MultiSlotLifecyclePostgresTests.GuardOn(db);
    try
    {
      var unpaid = await MultiSlotLifecyclePostgresTests.Seed(db, feature: false, status: BookStatus.AwaitingPayment);
      unpaid.PaymentMethod = (byte)PaymentMethod.PayNow;
      (await db.Transactions.SingleAsync(x => x.Id == unpaid.TransactionId)).TransactionType = 17;
      await db.SaveChangesAsync();
      var featureLine = unpaid.ToRecord() with { SlotOptions = [unpaid.Time, MultiSlotLifecyclePostgresTests.Late] };
      (await BookingSlots.ActiveBookings(db, unpaid.UserId, unpaid.ToRecord())).Should().Be(1,
        "ordinary PayNow duplicate reservations retain main's existing behavior");
      (await BookingSlots.ActiveBookings(db, unpaid.UserId, featureLine)).Should().Be(1,
        "the unpaid order holds the passenger against an overlapping multi-slot submission");
      await db.Bookings.Where(x => x.Id == unpaid.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, (byte)BookStatus.Cancelled));
      (await BookingSlots.ActiveBookings(db, unpaid.UserId, featureLine)).Should().Be(0,
        "an expired or cancelled unpaid order no longer holds the passenger");
      await db.Bookings.Where(x => x.Id == unpaid.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, (byte)BookStatus.AwaitingPayment));
      var candidate = await MultiSlotLifecyclePostgresTests.Seed(db, unpaid.Passenger.PassportNumber, unpaid.Date);
      var repo = MultiSlotLifecyclePostgresTests.Repo(db);
      await using (var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted))
      {
        await BookingMultiSlotSafety.Lock(db, candidate.Id);
        (await BookingMultiSlotSafety.CheckClaim(db, candidate, candidate.Time, DateTimeOffset.UtcNow)).IsSuccess().Should().BeTrue();
        await tx.CommitAsync();
      }
      var safety = new MultiSlotSafetyService(db, MultiSlotLifecyclePostgresTests.Keyer, NullLogger<MultiSlotSafetyService>.Instance);
      (await safety.Drain(DateTimeOffset.UtcNow, int.MaxValue)).Should().NotContain(x => x.Id == unpaid.Id);
      await db.Bookings.Where(x => x.Id == unpaid.Id).ExecuteUpdateAsync(s => s
        .SetProperty(x => x.Status, (byte)BookStatus.Buying).SetProperty(x => x.LastBuyingAt, DateTime.UtcNow));
      (await BookingSlots.ActiveBookings(db, unpaid.UserId, featureLine)).Should().Be(1);
      await using (var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted))
      {
        await BookingMultiSlotSafety.Lock(db, candidate.Id);
        Code(await BookingMultiSlotSafety.CheckClaim(db, candidate, candidate.Time, DateTimeOffset.UtcNow))
          .Should().Be("passenger_busy");
        await tx.CommitAsync();
      }
      // Even an unexpected identifier-bearing AwaitingPayment row remains
      // covered by the conservative legacy ownership backfill.
      var bookingNo = "paynow-backfill-" + Guid.NewGuid().ToString("N");
      await db.Bookings.Where(x => x.Id == unpaid.Id).ExecuteUpdateAsync(s => s
        .SetProperty(x => x.Status, (byte)BookStatus.AwaitingPayment)
        .SetProperty(x => x.BookingNo, bookingNo).SetProperty(x => x.TicketNo, "ticket"));
      await db.MultiSlotSafety.Where(x => x.Id == 1).ExecuteUpdateAsync(s => s.SetProperty(x => x.PassportGuard, false));
      (await safety.BackfillTickets(DateTimeOffset.UtcNow)).IsSuccess().Should().BeTrue();
      (await db.KtmbTickets.AsNoTracking().AnyAsync(x => x.BookingId == unpaid.Id
        && x.BookingNumber == bookingNo && x.TicketNumber == "ticket")).Should().BeTrue();
    }
    finally { await SetGuard(false); }
  }

  [Fact]
  public async Task AGrantRechecksTheClockAfterThePassengerProtectionQueries()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var date = Future();
    var id = await Insert(db, user, Passport(), date, new Seed(T(8), BookStatus.Buying, Options: [T(8), T(9)]));
    var attempt = Guid.NewGuid();
    await db.Bookings.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.BuyAttemptId, attempt));
    var cutoff = new DateTimeOffset(BookingPurchaseTiming.DepartureUtc(date, T(8))) - BookingSlotRules.ClosingBuffer;
    var clock = new AdvancingClock(cutoff.AddSeconds(-1), cutoff.AddSeconds(1));
    var repo = new BookingRepository(db, NullLogger<BookingRepository>.Instance, new Cdc(), Keyer, clock);
    await SetGuard(true);
    try
    {
      await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
      Code(await repo.WritePayFence(id, attempt, Guid.NewGuid(), cutoff.AddSeconds(-1))).Should().Be("slot_not_acceptable");
      var row = await db.Bookings.AsNoTracking().SingleAsync(x => x.Id == id);
      row.PayToken.Should().BeNull();
      row.PayStartedAt.Should().BeNull();
    }
    finally
    {
      await SetGuard(false);
    }
  }

  [Fact]
  public async Task AFailedKeyBatchStillClearsReadinessWhenProtectedRowsRemainUnkeyed()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var id = await Insert(db, user, Passport(), Future(), new Seed(T(8), KeyedBy: OtherKeyer));
    await SetGuard(true);
    await db.MultiSlotSafety.Where(x => x.Id == 1).ExecuteUpdateAsync(s => s
      .SetProperty(x => x.PassportBackfillAt, DateTime.UtcNow)
      .SetProperty(x => x.TicketBackfillAt, DateTime.UtcNow));
    try
    {
      var service = new MultiSlotSafetyService(db, new FailingStamp(), NullLogger<MultiSlotSafetyService>.Instance);
      await service.Sweep(Now);
      (await service.State()).PassportBackfillAt.Should().BeNull("a failed batch cannot retain an obsolete ready stamp");
      (await db.Bookings.AsNoTracking().SingleAsync(x => x.Id == id)).PassportKeyId.Should().Equal(OtherKeyer.Identity);
    }
    finally
    {
      await SetGuard(false);
    }
  }

  [Fact]
  public async Task CancellingASweepInterruptsItsCurrentBookingLockAndStartsNoLaterPhase()
  {
    if (Conn == null) return;
    await using var setup = NewDb();
    var user = await NewUser(setup);
    var id = await Insert(setup, user, Passport(), Past(), new Seed(T(8), BookStatus.Refunded,
      Options: [T(8), T(9)], PayStarted: true));
    await using var blocker = NewDb();
    await using var held = await blocker.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
    await BookingMultiSlotSafety.Lock(blocker, id);
    await using var sweepDb = NewDb();
    await sweepDb.Database.OpenConnectionAsync();
    var pid = await sweepDb.Database.SqlQueryRaw<int>("SELECT pg_backend_pid() AS \"Value\"").SingleAsync();
    using var cancel = new CancellationTokenSource();
    var service = new MultiSlotSafetyService(sweepDb, Keyer, NullLogger<MultiSlotSafetyService>.Instance);
    var sweep = service.Sweep(Now, cancel.Token);
    try
    {
      var deadline = DateTime.UtcNow.AddSeconds(30);
      bool waiting;
      do
      {
        waiting = await setup.Database.SqlQueryRaw<bool>(
          "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE pid = {0} AND wait_event_type = 'Lock') AS \"Value\"", pid).SingleAsync();
        if (!waiting) await Task.Delay(10);
      } while (!waiting && !sweep.IsCompleted && DateTime.UtcNow < deadline);
      waiting.Should().BeTrue("the sweep is blocked in the current booking's database lock");
      cancel.Cancel();
      var stopped = () => sweep.WaitAsync(TimeSpan.FromSeconds(5));
      await stopped.Should().ThrowAsync<OperationCanceledException>();
      (await setup.Bookings.AsNoTracking().SingleAsync(x => x.Id == id)).FenceResolvedAt.Should().BeNull();
    }
    finally
    {
      cancel.Cancel();
      await held.DisposeAsync();
      try { await sweep; } catch (OperationCanceledException) { }
    }
  }

  private static async Task<string> NewUser(MainDbContext db)
  {
    await PgMigrate.Once(db);
    var id = "mss_" + Guid.NewGuid().ToString("N");
    db.Users.Add(new UserData { Id = id, Username = id });
    db.Wallets.Add(new WalletData { Id = Guid.NewGuid(), UserId = id, Usable = 25 });
    await db.SaveChangesAsync();
    return id;
  }

  private static DateOnly Future() => new DateOnly(2100, 1, 1).AddDays(Random.Shared.Next(0, 1_000_000));
  private static DateOnly Past() => new DateOnly(2001, 1, 1).AddDays(Random.Shared.Next(0, 3000));
  private static string Passport() => "PX" + Random.Shared.Next(10_000_000, 99_999_999);

  private sealed record Seed(
    TimeOnly Time,
    BookStatus Status = BookStatus.Pending,
    TimeOnly[]? Options = null,
    Guid? Party = null,
    string? BookingNo = null,
    string? TicketNo = null,
    bool EverBuying = false,
    bool PayStarted = false,
    bool Keyed = true,
    bool Erased = false,
    PassportKeyer? KeyedBy = null);

  private static async Task<Guid> NewParty(MainDbContext db, string user, TimeOnly? pin = null)
  {
    var id = Guid.NewGuid();
    db.BookingParties.Add(new BookingPartyData { Id = id, UserId = user, PinnedTime = pin, CreatedAt = DateTime.UtcNow });
    await db.SaveChangesAsync();
    return id;
  }

  private static async Task<Guid> Insert(MainDbContext db, string user, string passport, DateOnly date, Seed s)
  {
    var wallet = await db.Wallets.AsNoTracking().SingleAsync(w => w.UserId == user);
    var tx = new TransactionData
    {
      Id = Guid.NewGuid(),
      CreatedAt = DateTime.UtcNow,
      Name = "t",
      Description = "t",
      TransactionType = 16,
      Amount = 10m,
      From = "a",
      To = "b",
      WalletId = wallet.Id,
    };
    db.Transactions.Add(tx);
    var row = new BookingData
    {
      Id = Guid.NewGuid(),
      CreatedAt = DateTime.UtcNow,
      Status = (byte)s.Status,
      PaymentMethod = 1,
      Date = date,
      Time = s.Time,
      Direction = TrainDirection.WToJ.ToData(),
      SlotOptions = s.Options,
      LastSlotTime = s.Options?.Max(),
      PartyId = s.Party,
      BookingNo = s.BookingNo,
      TicketNo = s.TicketNo,
      LastBuyingAt = s.EverBuying ? DateTime.UtcNow : null,
      PayStartedAt = s.PayStarted ? DateTime.UtcNow : null,
      BuyAttemptId = s.PayStarted ? Guid.NewGuid() : null,
      PassportKey = s.Keyed ? (s.KeyedBy ?? Keyer).Key(passport) : null,
      PassportKeyId = s.Keyed ? (s.KeyedBy ?? Keyer).Identity : null,
      Passenger = new BookingPassengerData
      {
        FullName = s.Erased ? "" : "Pax",
        Gender = 0,
        PassportExpiry = new DateOnly(2200, 1, 1),
        PassportNumber = s.Erased ? "" : passport,
      },
      UserId = user,
      TransactionId = tx.Id,
    };
    db.Bookings.Add(row);
    await db.SaveChangesAsync();
    db.ChangeTracker.Clear();
    return row.Id;
  }

  private static async Task SetGuard(bool on)
  {
    await using var db = NewDb();
    await PgMigrate.Once(db);
    await db.Database.ExecuteSqlRawAsync(
      "UPDATE \"MultiSlotSafety\" SET \"PassportGuard\" = {0}, \"PassportKeyId\" = {1} WHERE \"Id\" = 1", on, Keyer.Identity!);
  }

  private static async Task<Result<Unit>> Claim(Guid id, TimeOnly? time, DateTimeOffset? now = null)
  {
    await using var db = NewDb();
    await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
    var row = await BookingMultiSlotSafety.Lock(db, id);
    return await BookingMultiSlotSafety.CheckClaim(db, row!, time, now ?? Now);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task AnUnconfirmedTerminationProtectsAFeatureUntilItsLatestRequestedDeparture(bool feature)
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var alice = await NewUser(db);
    var bob = await NewUser(db);
    var date = Future();
    var passport = Passport();
    var ended = await Insert(db, alice, passport, date,
      new Seed(T(8), BookStatus.Terminated, Options: feature ? [T(8), T(12)] : null, BookingNo: "B"));
    var candidate = await Insert(db, bob, passport, date, new Seed(T(12), Options: [T(8), T(12)]));
    var between = new DateTimeOffset(BookingPurchaseTiming.DepartureUtc(date, T(8)).AddMinutes(1));
    await SetGuard(true);
    try
    {
      var claim = await Claim(candidate, T(12), between);
      if (feature)
        Code(claim).Should().Be("passenger_busy", "the attempted train passed, but the latest requested train has not");
      else
        claim.IsSuccess().Should().BeTrue("the ordinary termination keeps its original attempted-train cutoff");
      db.BookingCancellations.Add(new BookingCancellationData
      { Id = ended, CreatedAt = DateTime.UtcNow, ConfirmedAt = DateTime.UtcNow });
      await db.SaveChangesAsync();
      (await Claim(candidate, T(12), between)).IsSuccess().Should().BeTrue("positive KTMB cancellation releases the passenger");
    }
    finally
    {
      await SetGuard(false);
    }
  }

  private static string? Code<TR>(Result<TR> r) => (r.FailureOrDefault() as BookingSubmitException)?.Code;

  // ---------------------------------------------------------------- lock order and transactions

  [Fact]
  public async Task LockRefusesARepeatableReadTransactionAndOutsideATransaction()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var id = await Insert(db, user, Passport(), Future(), new Seed(T(8)));
    var outside = () => BookingMultiSlotSafety.Lock(db, id);
    await outside.Should().ThrowAsync<InvalidOperationException>();
    await using (var rr = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead))
    {
      var repeatable = () => BookingMultiSlotSafety.Lock(db, id);
      await repeatable.Should().ThrowAsync<InvalidOperationException>();
    }
    await using var rc = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
    (await BookingMultiSlotSafety.Lock(db, id))!.Id.Should().Be(id);
    (await BookingMultiSlotSafety.Lock(db, Guid.NewGuid())).Should().BeNull();
  }

  [Fact]
  public async Task LockReloadsATrackedRowWithItsCommittedState()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var id = await Insert(db, user, Passport(), Future(), new Seed(T(8)));
    var stale = await db.Bookings.SingleAsync(x => x.Id == id);
    await using (var other = NewDb())
      await other.Database.ExecuteSqlRawAsync("UPDATE \"Bookings\" SET \"Status\" = 1 WHERE \"Id\" = {0}", id);
    stale.Status.Should().Be(0);
    await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
    var fresh = await BookingMultiSlotSafety.Lock(db, id);
    fresh.Should().BeSameAs(stale);
    fresh!.Status.Should().Be((byte)BookStatus.Buying);
  }

  // ---------------------------------------------------------------- claim codes

  [Fact]
  public async Task FeatureClaimAnswersTheHandOffCodesAndOrdinaryKeepsTheGenericRefusal()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var date = Future();
    var multi = await Insert(db, user, Passport(), date, new Seed(T(8), Options: [T(8), T(9)]));
    var taken = await Insert(db, user, Passport(), date, new Seed(T(8), BookStatus.Buying, Options: [T(8), T(9)]));
    var ordinary = await Insert(db, user, Passport(), date, new Seed(T(8)));
    var ordinaryTaken = await Insert(db, user, Passport(), date, new Seed(T(8), BookStatus.Buying));
    await SetGuard(true);
    try
    {
      Code(await Claim(multi, null)).Should().Be("slot_required");
      Code(await Claim(multi, T(10))).Should().Be("slot_not_acceptable");
      (await Claim(multi, T(9))).IsSuccess().Should().BeTrue();
      Code(await Claim(taken, T(9))).Should().Be("booking_not_pending");
      (await Claim(ordinary, null)).IsSuccess().Should().BeTrue();
      (await Claim(ordinary, T(8))).IsSuccess().Should().BeTrue();
      (await Claim(ordinary, T(9))).FailureOrDefault().Should().BeOfType<InvalidBookingOperationException>();
      (await Claim(ordinaryTaken, null)).FailureOrDefault().Should().BeOfType<InvalidBookingOperationException>();
    }
    finally
    {
      await SetGuard(false);
    }
  }

  [Fact]
  public async Task AnOptionPastItsCutoffIsNotAcceptable()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    // today in Singapore: 00:01 is always past its cutoff, 23:59 only once the evening comes
    var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(8));
    var id = await Insert(db, user, Passport(), today.AddDays(1), new Seed(T(0, 1), Options: [T(0, 1), T(23, 59)]));
    await SetGuard(true);
    try
    {
      var nowLate = new DateTimeOffset(today.ToDateTime(T(23, 0)), TimeSpan.FromHours(8));
      await using var c = NewDb();
      await using var tx = await c.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
      var row = await BookingMultiSlotSafety.Lock(c, id);
      Code(await BookingMultiSlotSafety.CheckClaim(c, row!, T(0, 1), nowLate)).Should().Be("slot_not_acceptable");
      (await BookingMultiSlotSafety.CheckClaim(c, row!, T(23, 59), nowLate)).IsSuccess().Should().BeTrue();
    }
    finally
    {
      await SetGuard(false);
    }
  }

  [Fact]
  public async Task APinnedPartyRefusesAnotherTimeAndStartBuyingPinsOnce()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var date = Future();
    var party = await NewParty(db, user);
    var a = await Insert(db, user, Passport(), date, new Seed(T(8), Options: [T(8), T(9)], Party: party));
    var b = await Insert(db, user, Passport(), date, new Seed(T(8), Options: [T(8), T(9)], Party: party));
    await SetGuard(true);
    try
    {
      await using (var c = NewDb())
      await using (var tx = await c.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted))
      {
        var row = await BookingMultiSlotSafety.Lock(c, a);
        (await BookingMultiSlotSafety.CheckClaim(c, row!, T(9), Now)).IsSuccess().Should().BeTrue();
        var attempt = Guid.NewGuid();
        (await BookingMultiSlotSafety.StartBuying(c, row!, T(9), attempt)).Should().BeTrue("the first buy pins the party");
        row!.Status = (byte)BookStatus.Buying;
        await c.SaveChangesAsync();
        await tx.CommitAsync();
        row.Time.Should().Be(T(9));
        row.BuyAttemptId.Should().Be(attempt);
      }

      Code(await Claim(b, T(8))).Should().Be("party_pinned");
      (await Claim(b, T(9))).IsSuccess().Should().BeTrue();
      await using var check = NewDb();
      var p = await check.BookingParties.AsNoTracking().SingleAsync(x => x.Id == party);
      p.PinnedTime.Should().Be(T(9));
      p.PinnedByBookingId.Should().Be(a);
      var principal = (await check.Bookings.AsNoTracking().Include(x => x.Party).SingleAsync(x => x.Id == b)).ToPrincipal();
      principal.AcceptedTimes.Should().Equal(T(9));
      principal.PartyPinnedTime.Should().Be(T(9));
    }
    finally
    {
      await SetGuard(false);
    }
  }

  // ---------------------------------------------------------------- the passport guard

  [Fact]
  public async Task AFeatureClaimIsRefusedWhileTheGuardIsOffAndAnOrdinaryOneIsNot()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var date = Future();
    var multi = await Insert(db, user, Passport(), date, new Seed(T(8), Options: [T(8), T(9)]));
    var ordinary = await Insert(db, user, Passport(), date, new Seed(T(8)));
    await SetGuard(false);
    Code(await Claim(multi, T(8))).Should().Be("passenger_busy");
    (await Claim(ordinary, null)).IsSuccess().Should().BeTrue();
  }

  [Fact]
  public async Task CrossAccountPassportGuardRefusesOnlyWhenAFeatureRowIsInvolved()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var alice = await NewUser(db);
    var bob = await NewUser(db);
    var date = Future();
    var pax = Passport();
    // bob holds an in-flight ordinary purchase of the same passenger at 08:00, another account
    await Insert(db, bob, pax.ToLowerInvariant(), date, new Seed(T(8), BookStatus.Buying, EverBuying: true));
    var feature = await Insert(db, alice, pax, date, new Seed(T(8), Options: [T(8), T(9)]));
    var disjoint = await Insert(db, alice, pax, date, new Seed(T(18), Options: [T(18), T(19)]));
    var ordinary = await Insert(db, alice, pax, date, new Seed(T(8)));
    await SetGuard(true);
    try
    {
      Code(await Claim(feature, T(9))).Should().Be("passenger_busy", "the requested sets overlap at 08:00");
      (await Claim(disjoint, T(18))).IsSuccess().Should().BeTrue("non-overlapping trains stay possible");
      (await Claim(ordinary, null)).IsSuccess().Should().BeTrue("ordinary vs ordinary is never refused by the guard");
    }
    finally
    {
      await SetGuard(false);
    }
  }

  [Fact]
  public async Task AnOrdinaryClaimIsRefusedAgainstAFencedFeatureRowAndAPayMaybeInFlightBlocksAFeature()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var alice = await NewUser(db);
    var bob = await NewUser(db);
    var date = Future();
    var pax = Passport();
    // a refunded feature row whose pay started: no booking number, fence unresolved
    await Insert(db, bob, pax, date, new Seed(T(9), BookStatus.Refunded, Options: [T(8), T(9)], PayStarted: true));
    var ordinary = await Insert(db, alice, pax, date, new Seed(T(8)));
    // a reverted ordinary attempt (ever Buying, no booking number, departure ahead) blocks a feature claim
    var pax2 = Passport();
    await Insert(db, bob, pax2, date, new Seed(T(8), BookStatus.Pending, EverBuying: true));
    var feature = await Insert(db, alice, pax2, date, new Seed(T(8), Options: [T(8), T(9)]));
    await SetGuard(true);
    try
    {
      Code(await Claim(ordinary, null)).Should().Be("passenger_busy");
      Code(await Claim(feature, T(9))).Should().Be("passenger_busy");
    }
    finally
    {
      await SetGuard(false);
    }
  }

  [Fact]
  public async Task AnErasedUnkeyableRowBlocksFeatureClaimsOnItsDateAndDirection()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var alice = await NewUser(db);
    var bob = await NewUser(db);
    var date = Future();
    await Insert(db, bob, Passport(), date, new Seed(T(20), Keyed: false, Erased: true));
    var feature = await Insert(db, alice, Passport(), date, new Seed(T(8), Options: [T(8), T(9)]));
    var ordinary = await Insert(db, alice, Passport(), date, new Seed(T(8)));
    var unkeyedFeature = await Insert(db, alice, Passport(), Future(), new Seed(T(8), Options: [T(8), T(9)], Keyed: false));
    await SetGuard(true);
    try
    {
      Code(await Claim(feature, T(8))).Should().Be("passenger_busy");
      (await Claim(ordinary, null)).IsSuccess().Should().BeTrue();
      Code(await Claim(unkeyedFeature, T(8))).Should().Be("passenger_busy", "a feature row that cannot be keyed fails closed");
    }
    finally
    {
      await SetGuard(false);
    }
  }

  [Fact]
  public async Task TwoAccountsClaimingOnePassengerSerializeOnThePassportLock()
  {
    if (Conn == null) return;
    await using var setup = NewDb();
    var alice = await NewUser(setup);
    var bob = await NewUser(setup);
    var date = Future();
    var pax = Passport();
    var a = await Insert(setup, alice, pax, date, new Seed(T(8), Options: [T(8), T(9)]));
    var b = await Insert(setup, bob, pax, date, new Seed(T(9), Options: [T(8), T(9)]));
    await SetGuard(true);
    try
    {
      await using var first = NewDb();
      await using var tx1 = await first.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
      var rowA = await BookingMultiSlotSafety.Lock(first, a);
      (await BookingMultiSlotSafety.CheckClaim(first, rowA!, T(8), Now)).IsSuccess().Should().BeTrue();

      var second = Task.Run(() => Claim(b, T(9)));
      await Task.Delay(500);
      second.IsCompleted.Should().BeFalse("the second claim waits on the passport lock");

      await BookingMultiSlotSafety.StartBuying(first, rowA!, T(8), Guid.NewGuid());
      rowA!.Status = (byte)BookStatus.Buying;
      await first.SaveChangesAsync();
      await tx1.CommitAsync();

      Code(await second).Should().Be("passenger_busy", "it decides on the committed Buying row");
    }
    finally
    {
      await SetGuard(false);
    }
  }

  [Fact]
  public async Task TheGuardToggleWaitsForEverySharedHolder()
  {
    if (Conn == null) return;
    await using var claim = NewDb();
    await PgMigrate.Once(claim);
    await SetGuard(false);
    await using var tx = await claim.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
    (await BookingMultiSlotSafety.LockGuard(claim)).Should().BeFalse();
    await using var late = NewDb();
    await using var rr = await late.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead);
    (await BookingMultiSlotSafety.ReadGuard(late)).Should().BeFalse("establish the OFF snapshot before the toggle");

    var toggle = Task.Run(async () =>
    {
      await using var admin = NewDb();
      await using var t = await admin.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
      await BookingMultiSlotSafety.LockGuardExclusive(admin);
      await admin.Database.ExecuteSqlRawAsync("UPDATE \"MultiSlotSafety\" SET \"PassportGuard\" = true WHERE \"Id\" = 1");
      await t.CommitAsync();
    });
    try
    {
      await Task.Delay(500);
      toggle.IsCompleted.Should().BeFalse("a claim that read the guard off holds the shared lock until it ends");
      (await BookingMultiSlotSafety.ReadGuard(claim)).Should().BeFalse();
      await tx.CommitAsync();
      await toggle;

      // a RepeatableRead transaction whose snapshot predates the toggle still reads the committed guard
      (await BookingMultiSlotSafety.ReadGuard(late)).Should().BeFalse("the repeatable-read snapshot still predates the toggle");
      (await BookingMultiSlotSafety.LockGuard(late)).Should().BeTrue();
    }
    finally
    {
      await tx.DisposeAsync();
      await rr.DisposeAsync();
      try
      {
        await toggle;
      }
      finally
      {
        await SetGuard(false);
      }
    }
  }

  [Fact]
  public async Task GuardOnNeedsTheBackfillsAndGuardOffNeedsAnEmptyDrain()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    await Insert(db, user, Passport(), Future(), new Seed(T(8), Keyed: false));
    var live = await Insert(db, user, Passport(), Future(), new Seed(T(8), Options: [T(8), T(9)]));
    var service = new MultiSlotSafetyService(db, Keyer, NullLogger<MultiSlotSafetyService>.Instance);
    var unconfigured = new MultiSlotSafetyService(db, new PassportKeyer(Options.Create(new BookingOption())), NullLogger<MultiSlotSafetyService>.Instance);
    await SetGuard(false);
    try
    {
      Code((await unconfigured.GuardOn("test", Now))).Should().Be("passport_key_unconfigured");
      Code((await service.GuardOn("test", Now))).Should().Be("backfill_incomplete");
      (await service.State()).PassportGuard.Should().BeFalse();

      await SetGuard(true);
      (await service.Drain(Now, int.MaxValue)).Should().Contain(r => r.Id == live && r.Reason == "open");
      Code((await service.GuardOff("test", Now))).Should().Be("drain_not_empty");
      (await service.State()).PassportGuard.Should().BeTrue();
      Code((await service.BackfillTickets(Now))).Should().Be("guard_on");
    }
    finally
    {
      await SetGuard(false);
    }
  }

  [Fact]
  public async Task ThePassportKeyBackfillKeysProtectedRowsAndCountsErasedBlockers()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var pax = Passport();
    var id = await Insert(db, user, pax, Future(), new Seed(T(8), Keyed: false));
    var erased = await Insert(db, user, pax, Future(), new Seed(T(8), Keyed: false, Erased: true));
    var service = new MultiSlotSafetyService(db, Keyer, NullLogger<MultiSlotSafetyService>.Instance);
    var r = (await service.BackfillPassportKeys(Now)).Get();
    r.ErasedBlockers.Should().BeGreaterThan(0);
    await using var check = NewDb();
    (await check.Bookings.AsNoTracking().SingleAsync(x => x.Id == id)).PassportKey.Should().Equal(Keyer.Key(pax));
    (await check.Bookings.AsNoTracking().SingleAsync(x => x.Id == erased)).PassportKey.Should().BeNull();
  }

  [Fact]
  public async Task OwnUnreconciledProofBlocksTheBookingsOwnClaim()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    // reverted to Pending, but stale proof of an older attempt was stored for it
    var id = await Insert(db, user, Passport(), Future(), new Seed(T(8), Options: [T(8), T(9)], EverBuying: true));
    db.BookingAttemptEvidence.Add(new BookingAttemptEvidenceData
    {
      Id = Guid.NewGuid(), BookingId = id, AttemptId = Guid.NewGuid(), Kind = BookingAttemptEvidenceData.Observed,
      Train = T(8), BookingNumber = "B" + Guid.NewGuid().ToString("N")[..8], TicketNumber = "T1",
      CreatedAt = DateTime.UtcNow, Unreconciled = true,
    });
    await db.SaveChangesAsync();
    await SetGuard(true);
    try
    {
      Code(await Claim(id, T(9))).Should().Be("passenger_busy");
    }
    finally
    {
      await SetGuard(false);
    }
  }

  [Fact]
  public async Task AnUnkeyedOrdinaryClaimComparesThePassportAndSerializesOnTheTrainDay()
  {
    if (Conn == null) return;
    await using var setup = NewDb();
    var alice = await NewUser(setup);
    var bob = await NewUser(setup);
    var date = Future();
    var pax = Passport();
    // a misconfigured / old writer left alice's ordinary row un-keyed; bob's feature row of the same passenger is keyed
    var featurePending = await Insert(setup, bob, pax, date, new Seed(T(9), Options: [T(8), T(9)]));
    var unkeyed = await Insert(setup, alice, " " + pax.ToLowerInvariant(), date, new Seed(T(8), Keyed: false));
    var unkeyedOther = await Insert(setup, alice, Passport(), date, new Seed(T(8), Keyed: false));
    await SetGuard(true);
    try
    {
      // bob's feature claim holds the shared day lock and its passport lock
      await using var first = NewDb();
      await using var tx1 = await first.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
      var row = await BookingMultiSlotSafety.Lock(first, featurePending);
      (await BookingMultiSlotSafety.CheckClaim(first, row!, T(8), Now)).IsSuccess().Should().BeTrue();

      var second = Task.Run(() => Claim(unkeyed, null));
      await Task.Delay(500);
      second.IsCompleted.Should().BeFalse("an un-keyed claim takes the train day exclusively");

      await BookingMultiSlotSafety.StartBuying(first, row!, T(8), Guid.NewGuid());
      row!.Status = (byte)BookStatus.Buying;
      await first.SaveChangesAsync();
      await tx1.CommitAsync();

      Code(await second).Should().Be("passenger_busy", "the normalized passport matches the keyed feature row");
      (await Claim(unkeyedOther, null)).IsSuccess().Should().BeTrue("another passenger is unaffected");
    }
    finally
    {
      await SetGuard(false);
    }
  }

  [Fact]
  public async Task TheDrainListsOpenAndUnconfirmedFeatureRowsWhateverTheirDate()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var oldOpen = await Insert(db, user, Passport(), Past(), new Seed(T(8), BookStatus.RequireManualIntervention, Options: [T(8), T(9)]));
    var oldTerminated = await Insert(db, user, Passport(), Past(), new Seed(T(8), BookStatus.Terminated, Options: [T(8), T(9)], BookingNo: "B", TicketNo: "T"));
    var oldCompleted = await Insert(db, user, Passport(), Past(), new Seed(T(8), BookStatus.Completed, Options: [T(8), T(9)], BookingNo: "B", TicketNo: "T"));
    var ordinary = await Insert(db, user, Passport(), Future(), new Seed(T(8)));
    var service = new MultiSlotSafetyService(db, Keyer, NullLogger<MultiSlotSafetyService>.Instance);
    var drain = await service.Drain(Now, 100_000);
    drain.Should().Contain(r => r.Id == oldOpen && r.Reason == "open");
    drain.Should().Contain(r => r.Id == oldTerminated && r.Reason == "termination_unconfirmed");
    drain.Should().NotContain(r => r.Id == oldCompleted, "a travelled ticket is accounted for");
    drain.Should().NotContain(r => r.Id == ordinary);
  }

  [Fact]
  public async Task AKeyFromAnotherSecretNeverCountsSoTwoSecretsCannotBothBuy()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var alice = await NewUser(db);
    var bob = await NewUser(db);
    var date = Future();
    var pax = Passport();
    // bob's booking was keyed by a pod with ANOTHER secret, and is buying
    await Insert(db, bob, pax, date, new Seed(T(8), BookStatus.Buying, Options: [T(8), T(9)], KeyedBy: OtherKeyer));
    var feature = await Insert(db, alice, pax, date, new Seed(T(9), Options: [T(8), T(9)]));
    var foreign = await Insert(db, alice, Passport(), Future(), new Seed(T(8), Options: [T(8), T(9)], KeyedBy: OtherKeyer));
    await SetGuard(true);
    try
    {
      Code(await Claim(feature, T(9))).Should().Be("passenger_busy", "the foreign key does not count: compared by passport");
      Code(await Claim(foreign, T(8))).Should().Be("passenger_busy", "a feature row whose key does not count fails closed");
    }
    finally
    {
      await SetGuard(false);
    }
  }

  [Fact]
  public async Task AStaleProofCommittedBetweenClaimAndGrantIsCaughtByTheProtectionRecheck()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var alice = await NewUser(db);
    var bob = await NewUser(db);
    var date = Future();
    var pax = Passport();
    // alice's attempt was reverted (Pending again, no fence); bob claims and is now Buying
    var a = await Insert(db, alice, pax, date, new Seed(T(8), Options: [T(8), T(9)], EverBuying: true));
    var b = await Insert(db, bob, pax, date, new Seed(T(9), BookStatus.Buying, Options: [T(8), T(9)]));
    await SetGuard(true);
    try
    {
      async Task<Result<Unit>> Protection()
      {
        await using var c = NewDb();
        await using var tx = await c.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        var row = await BookingMultiSlotSafety.Lock(c, b);
        return await BookingMultiSlotSafety.CheckPassengerProtection(c, row!, Now);
      }

      (await Protection()).IsSuccess().Should().BeTrue("nothing else holds the passenger yet");
      // a late ticket of alice's old attempt is recorded as stale proof
      db.BookingAttemptEvidence.Add(new BookingAttemptEvidenceData
      {
        Id = Guid.NewGuid(), BookingId = a, AttemptId = Guid.NewGuid(), Kind = BookingAttemptEvidenceData.Observed,
        Train = T(8), BookingNumber = "B" + Guid.NewGuid().ToString("N")[..8], TicketNumber = "T1",
        CreatedAt = DateTime.UtcNow, Unreconciled = true,
      });
      await db.SaveChangesAsync();
      Code(await Protection()).Should().Be("passenger_busy", "the pay grant must not be issued");
    }
    finally
    {
      await SetGuard(false);
    }
  }

  [Fact]
  public async Task AProofOnlyPinUsesTheProofsTrainAndDisagreeingProofsFailClosed()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var date = Future();
    var party = await NewParty(db, user);
    // member a tried 08:00 (proof arrives late), then 09:00, then was reverted: its Time is 09:00
    var a = await Insert(db, user, Passport(), date, new Seed(T(9), Options: [T(8), T(9)], Party: party, EverBuying: true));
    var b = await Insert(db, user, Passport(), date, new Seed(T(8), Options: [T(8), T(9)], Party: party));
    db.BookingAttemptEvidence.Add(new BookingAttemptEvidenceData
    {
      Id = Guid.NewGuid(), BookingId = a, AttemptId = Guid.NewGuid(), Kind = BookingAttemptEvidenceData.Observed,
      Train = T(8), BookingNumber = "B" + Guid.NewGuid().ToString("N")[..8], TicketNumber = "T1",
      CreatedAt = DateTime.UtcNow, Unreconciled = true,
    });
    await db.SaveChangesAsync();
    await SetGuard(true);
    try
    {
      await using (var c = NewDb())
      await using (var tx = await c.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted))
      {
        var row = await BookingMultiSlotSafety.Lock(c, a);
        (await BookingMultiSlotSafety.RecomputePin(c, row!)).Should().BeTrue();
        await c.SaveChangesAsync();
        await tx.CommitAsync();
      }
      await using (var check = NewDb())
        (await check.BookingParties.AsNoTracking().SingleAsync(x => x.Id == party)).PinnedTime.Should().Be(T(8), "the proof's train, not a's later attempt time");

      Code(await Claim(b, T(9))).Should().Be("party_pinned");
      (await Claim(b, T(8))).IsSuccess().Should().BeTrue("the proof agrees with the pin");

      // a second stale proof on another train: party claims fail closed
      db.BookingAttemptEvidence.Add(new BookingAttemptEvidenceData
      {
        Id = Guid.NewGuid(), BookingId = a, AttemptId = Guid.NewGuid(), Kind = BookingAttemptEvidenceData.Observed,
        Train = T(9), BookingNumber = "B" + Guid.NewGuid().ToString("N")[..8], TicketNumber = "T2",
        CreatedAt = DateTime.UtcNow, Unreconciled = true,
      });
      await db.SaveChangesAsync();
      Code(await Claim(b, T(8))).Should().Be("passenger_busy");
    }
    finally
    {
      await SetGuard(false);
    }
  }

  [Fact]
  public async Task AKeyBatchNeverRewritesKeysAcrossAGuardOnWithAnotherSecret()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var pax = Passport();
    var id = await Insert(db, user, pax, Future(), new Seed(T(8), Keyed: false));
    await SetGuard(false);
    // guard/on with Keyer's identity is in progress (EXCLUSIVE lock held)
    await using var admin = NewDb();
    var tx = await admin.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
    await BookingMultiSlotSafety.LockGuardExclusive(admin);
    await admin.Database.ExecuteSqlRawAsync(
      "UPDATE \"MultiSlotSafety\" SET \"PassportGuard\" = true, \"PassportKeyId\" = {0} WHERE \"Id\" = 1", Keyer.Identity!);
    try
    {
      // a pod with ANOTHER secret starts its backfill while the guard was still off
      await using var podDb = NewDb();
      var pod = new MultiSlotSafetyService(podDb, OtherKeyer, NullLogger<MultiSlotSafetyService>.Instance);
      var backfill = Task.Run(() => pod.BackfillPassportKeys(Now));
      await Task.Delay(500);
      backfill.IsCompleted.Should().BeFalse("each key batch waits for the shared guard lock");
      await tx.CommitAsync();
      Code(await backfill).Should().Be("passport_key_mismatch");
      await using var check = NewDb();
      var row = await check.Bookings.AsNoTracking().SingleAsync(x => x.Id == id);
      (row.PassportKeyId == null || !row.PassportKeyId.SequenceEqual(OtherKeyer.Identity!)).Should()
        .BeTrue("the other secret never rewrote a key after the guard went on");
    }
    finally
    {
      await tx.DisposeAsync();
      await SetGuard(false);
    }
  }

  [Fact]
  public async Task ASweepOnAPodWithAnotherSecretNeverClearsTheGuardsReadiness()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var passport = Passport();
    var id = await Insert(db, user, passport, Future(), new Seed(T(8), KeyedBy: OtherKeyer));
    await db.Database.ExecuteSqlRawAsync(
      "UPDATE \"MultiSlotSafety\" SET \"PassportGuard\" = true, \"PassportKeyId\" = {0}, \"PassportBackfillAt\" = now() WHERE \"Id\" = 1",
      Keyer.Identity!);
    try
    {
      await using var podDb = NewDb();
      var pod = new MultiSlotSafetyService(podDb, OtherKeyer, NullLogger<MultiSlotSafetyService>.Instance);
      await pod.Sweep(Now);
      await using var check = NewDb();
      (await check.MultiSlotSafety.AsNoTracking().SingleAsync()).PassportBackfillAt.Should().NotBeNull(
        "a pod whose secret is not the guard's leaves readiness alone");

      // the guard's own pod sees the row keyed by another secret and fails closed
      var own = new MultiSlotSafetyService(podDb, Keyer, NullLogger<MultiSlotSafetyService>.Instance);
      await own.Sweep(Now);
      // it re-keys what it can in the same sweep; readiness is cleared only if something is still un-keyed
      var row = await check.MultiSlotSafety.AsNoTracking().SingleAsync();
      row.PassportKeyId.Should().Equal(Keyer.Identity);
      row.PassportBackfillAt.Should().NotBeNull("the matching sweep repaired the last un-keyed row");
      var repaired = await check.Bookings.AsNoTracking().SingleAsync(x => x.Id == id);
      repaired.PassportKey.Should().Equal(Keyer.Key(passport));
      repaired.PassportKeyId.Should().Equal(Keyer.Identity);
    }
    finally
    {
      await db.Database.ExecuteSqlRawAsync("UPDATE \"MultiSlotSafety\" SET \"PassportBackfillAt\" = NULL WHERE \"Id\" = 1");
      await SetGuard(false);
    }
  }

  // ---------------------------------------------------------------- the party pin

  [Fact]
  public async Task ThePinHoldsWhileAnyMemberMayHoldASeatAndLiftsOtherwise()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var date = Future();
    var party = await NewParty(db, user, T(9));
    var a = await Insert(db, user, Passport(), date, new Seed(T(9), BookStatus.RequireManualIntervention, Options: [T(8), T(9)], Party: party));
    var b = await Insert(db, user, Passport(), date, new Seed(T(8), Options: [T(8), T(9)], Party: party));

    async Task<bool> Recompute(Guid id, Action<BookingData>? change = null)
    {
      await using var c = NewDb();
      await using var tx = await c.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
      var row = await BookingMultiSlotSafety.Lock(c, id);
      change?.Invoke(row!);
      var changed = await BookingMultiSlotSafety.RecomputePin(c, row!);
      await c.SaveChangesAsync();
      await tx.CommitAsync();
      return changed;
    }

    async Task<TimeOnly?> Pin()
    {
      await using var c = NewDb();
      return (await c.BookingParties.AsNoTracking().SingleAsync(x => x.Id == party)).PinnedTime;
    }

    (await Recompute(b)).Should().BeFalse("a non-pinner's recompute keeps the pin while a member is in RMI");
    (await Pin()).Should().Be(T(9));

    // staff refund of a fenced member: ending is not releasing
    (await Recompute(a, r => { r.Status = (byte)BookStatus.Refunded; r.PayStartedAt = DateTime.UtcNow; })).Should().BeFalse();
    (await Pin()).Should().Be(T(9));

    // the fence resolved (sweep) and nothing else holds: lifted
    (await Recompute(a, r => r.FenceResolvedAt = DateTime.UtcNow)).Should().BeTrue();
    (await Pin()).Should().BeNull();

    // unreconciled stale proof holds a pin again
    (await Recompute(b, r => r.Status = (byte)BookStatus.Buying)).Should().BeTrue();
    (await Pin()).Should().Be(T(8));
    await using (var c = NewDb())
    {
      c.BookingAttemptEvidence.Add(new BookingAttemptEvidenceData
      {
        Id = Guid.NewGuid(), BookingId = a, AttemptId = Guid.NewGuid(), Kind = BookingAttemptEvidenceData.Observed,
        Train = T(9), BookingNumber = "B" + Guid.NewGuid().ToString("N")[..8], TicketNumber = "T1",
        CreatedAt = DateTime.UtcNow, Unreconciled = true,
      });
      await c.SaveChangesAsync();
    }
    (await Recompute(b, r => r.Status = (byte)BookStatus.Pending)).Should().BeFalse("member a's stale proof keeps it");
    (await Pin()).Should().Be(T(8));
  }

  [Fact]
  public async Task AStaleTrackedSiblingNeverLiftsALivePin()
  {
    if (Conn == null) return;
    await using var setup = NewDb();
    var user = await NewUser(setup);
    var date = Future();
    var party = await NewParty(setup, user, T(9));
    var a = await Insert(setup, user, Passport(), date, new Seed(T(9), BookStatus.Buying, Options: [T(8), T(9)], Party: party));
    var b = await Insert(setup, user, Passport(), date, new Seed(T(8), Options: [T(8), T(9)], Party: party));

    await using var x = NewDb();
    // x read sibling b while it was still Pending (tracked, now stale)
    (await x.Bookings.SingleAsync(r => r.Id == b)).Status.Should().Be((byte)BookStatus.Pending);
    // another transaction moves b to Buying on the pinned time
    await using (var other = NewDb())
      await other.Database.ExecuteSqlRawAsync("UPDATE \"Bookings\" SET \"Status\" = 1, \"Time\" = {0} WHERE \"Id\" = {1}", T(9), b);

    // x now ends a (no fence): the pin must stay, b is Buying
    await using (var tx = await x.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted))
    {
      var row = await BookingMultiSlotSafety.Lock(x, a);
      row!.Status = (byte)BookStatus.Cancelled;
      (await BookingMultiSlotSafety.RecomputePin(x, row)).Should().BeFalse();
      await x.SaveChangesAsync();
      await tx.CommitAsync();
    }
    await using var check = NewDb();
    var p = await check.BookingParties.AsNoTracking().SingleAsync(r => r.Id == party);
    p.PinnedTime.Should().Be(T(9));
    p.PinnedByBookingId.Should().Be(b, "the pin passes to the member that still holds it");
  }

  // ---------------------------------------------------------------- ticket ownership

  [Fact]
  public async Task SqlAndRuntimeTrimExactlyTheSameUnicodeTicketWhitespace()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    await PgMigrate.Once(db);
    foreach (var whitespace in KtmbTicketIdentifier.Whitespace)
    {
      var input = whitespace + "Book-Ticket" + whitespace;
      var sql = await db.Database.SqlQueryRaw<string>(
        "SELECT booking_ticket_identifier({0}) AS \"Value\"", input).SingleAsync();
      sql.Should().Be(KtmbTicketIdentifier.Normalize(input)).And.Be("Book-Ticket");
    }
  }

  [Theory]
  [InlineData("\t")]
  [InlineData("\u00a0")]
  public async Task TicketBackfillReconcilesOldWhitespaceOwnersBeforeActivation(string whitespace)
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var bn = "BN" + Guid.NewGuid().ToString("N");
    var tn = "TN" + Guid.NewGuid().ToString("N");
    var o1 = await Insert(db, user, Passport(), Future(), new Seed(T(8), BookStatus.Completed,
      BookingNo: bn + whitespace, TicketNo: whitespace + tn));
    var o2 = await Insert(db, user, Passport(), Future(), new Seed(T(8), BookStatus.Completed,
      BookingNo: bn, TicketNo: tn));
    var feature = await Insert(db, user, Passport(), Future(), new Seed(T(8), Options: [T(8), T(9)]));
    var attempt = Guid.NewGuid();
    // Simulate old btrim(space) ownership plus a later canonical write for the
    // same owner. The repair must merge the aliases without losing any owner.
    db.KtmbTickets.AddRange(
      new KtmbTicketData { Id = Guid.NewGuid(), BookingId = o1, BookingNumber = bn + whitespace,
        TicketNumber = whitespace + tn, Ambiguous = true, CreatedAt = DateTime.UtcNow },
      new KtmbTicketData { Id = Guid.NewGuid(), BookingId = o1, BookingNumber = bn,
        TicketNumber = tn, AttemptId = attempt, CreatedAt = DateTime.UtcNow },
      new KtmbTicketData { Id = Guid.NewGuid(), BookingId = o2, BookingNumber = bn,
        TicketNumber = tn, CreatedAt = DateTime.UtcNow });
    await db.SaveChangesAsync();
    db.ChangeTracker.Clear();
    await SetGuard(false);
    var service = new MultiSlotSafetyService(db, Keyer, NullLogger<MultiSlotSafetyService>.Instance);
    try
    {
      Code(await service.GuardOn("test", Now)).Should().Be("backfill_incomplete");
      (await service.BackfillPassportKeys(Now)).IsSuccess().Should().BeTrue();
      (await service.BackfillTickets(Now)).Get().Complete.Should().BeTrue();
      (await service.BackfillTickets(Now)).Get().Inserted.Should().Be(0, "the repair is rerunnable");
      var owners = await db.KtmbTickets.AsNoTracking().Where(x => x.BookingNumber == bn && x.TicketNumber == tn).ToListAsync();
      owners.Select(x => x.BookingId).Should().BeEquivalentTo(new[] { o1, o2 });
      owners.Should().OnlyContain(x => x.Ambiguous);
      owners.Single(x => x.BookingId == o1).AttemptId.Should().Be(attempt);
      (await service.GuardOn("test", Now)).IsSuccess().Should().BeTrue();
      Code(await Own(feature, whitespace + bn, tn + whitespace)).Should().Be("ticket_owned");
    }
    finally
    {
      await SetGuard(false);
    }
  }

  [Fact]
  public async Task TicketBackfillRunsAsARuntimeRoleThatCannotReplaceTheMigrationOwnedFunction()
  {
    if (Conn == null) return;
    await using var setup = NewDb();
    var user = await NewUser(setup);
    var bn = "BN" + Guid.NewGuid().ToString("N");
    var id = await Insert(setup, user, Passport(), Future(), new Seed(T(8), BookStatus.Completed,
      BookingNo: "\t" + bn, TicketNo: "T1\u00a0"));
    await SetGuard(false);
    var role = "ms_runtime_" + Guid.NewGuid().ToString("N");
    var quoted = new NpgsqlCommandBuilder().QuoteIdentifier(role);
    await setup.Database.OpenConnectionAsync();
    var migrationRole = await setup.Database.SqlQueryRaw<string>("SELECT current_user::text AS \"Value\"").SingleAsync();
    var functionOwner = await setup.Database.SqlQueryRaw<string>(
      "SELECT pg_get_userbyid(proowner)::text AS \"Value\" FROM pg_proc WHERE oid = 'booking_ticket_identifier(text)'::regprocedure").SingleAsync();
    functionOwner.Should().Be(migrationRole, "the forward migration owns the function, independently of the API role");
    async Task Admin(string sql)
    {
      await using var command = new NpgsqlCommand(sql, (NpgsqlConnection)setup.Database.GetDbConnection());
      await command.ExecuteNonQueryAsync();
    }
    await Admin("CREATE ROLE " + quoted + " NOLOGIN");
    await using var runtime = NewDb();
    try
    {
      await Admin("GRANT USAGE ON SCHEMA public TO " + quoted);
      await Admin("GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO " + quoted);
      await Admin("GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA public TO " + quoted);
      await runtime.Database.OpenConnectionAsync();
      await using (var set = new NpgsqlCommand("SET ROLE " + quoted, (NpgsqlConnection)runtime.Database.GetDbConnection()))
        await set.ExecuteNonQueryAsync();
      (await runtime.Database.SqlQueryRaw<string>("SELECT current_user::text AS \"Value\"").SingleAsync()).Should().Be(role);
      var replace = () => runtime.Database.ExecuteSqlRawAsync(
        "CREATE OR REPLACE FUNCTION booking_ticket_identifier(text) RETURNS text LANGUAGE sql IMMUTABLE AS 'SELECT $1'");
      (await replace.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("42501");
      var service = new MultiSlotSafetyService(runtime, Keyer, NullLogger<MultiSlotSafetyService>.Instance);
      (await service.BackfillTickets(Now)).Get().Complete.Should().BeTrue("the runtime backfill repairs data without owning any schema object");
      var owner = await runtime.KtmbTickets.AsNoTracking().SingleAsync(x => x.BookingId == id);
      owner.BookingNumber.Should().Be(bn);
      owner.TicketNumber.Should().Be("T1");
    }
    finally
    {
      if (runtime.Database.GetDbConnection().State == ConnectionState.Open)
        await runtime.Database.ExecuteSqlRawAsync("RESET ROLE");
      await Admin("DROP OWNED BY " + quoted);
      await Admin("DROP ROLE " + quoted);
    }
  }

  private static async Task<Result<Unit>> Own(Guid id, string bn, string tn, Guid? attempt = null)
  {
    await using var c = NewDb();
    await using var tx = await c.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
    var row = await c.Bookings.SingleAsync(x => x.Id == id);
    var r = await BookingMultiSlotSafety.OwnTicket(c, row, bn, tn, attempt);
    if (r.IsSuccess())
      await tx.CommitAsync();
    return r;
  }

  [Fact]
  public async Task OrdinaryDuplicatesAreAmbiguousAndAFeatureClashIsRefusedInEitherOrder()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var date = Future();
    var o1 = await Insert(db, user, Passport(), date, new Seed(T(8), BookStatus.Completed));
    var o2 = await Insert(db, user, Passport(), date, new Seed(T(8), BookStatus.Completed));
    var f1 = await Insert(db, user, Passport(), date, new Seed(T(8), BookStatus.Buying, Options: [T(8), T(9)]));
    var f2 = await Insert(db, user, Passport(), date, new Seed(T(8), BookStatus.Buying, Options: [T(8), T(9)]));
    var bn = "BN" + Guid.NewGuid().ToString("N")[..10];

    (await Own(o1, bn, "T1")).IsSuccess().Should().BeTrue();
    (await Own(o1, bn, "T1")).IsSuccess().Should().BeTrue("the same owner coexists (evidence + completion)");
    (await Own(o2, bn, "T1")).IsSuccess().Should().BeTrue("a second ordinary owner is never refused");
    await using (var check = NewDb())
      (await check.KtmbTickets.AsNoTracking().Where(t => t.BookingNumber == bn).Select(t => t.Ambiguous).ToListAsync())
        .Should().Equal(true, true);
    Code(await Own(f1, bn, "T1")).Should().Be("ticket_owned", "a feature claim fails with any other owner, ambiguous too");

    var bn2 = "BN" + Guid.NewGuid().ToString("N")[..10];
    var attempt = Guid.NewGuid();
    (await Own(f1, bn2, "T9", attempt)).IsSuccess().Should().BeTrue();
    (await Own(f1, $" {bn2} ", "T9", attempt)).IsSuccess().Should().BeTrue("the same feature owner coexists");
    Code(await Own(o1, bn2, "T9")).Should().Be("ticket_owned", "an ordinary claim on a feature-owned ticket is refused");
    Code(await Own(f2, bn2, "T9")).Should().Be("ticket_owned");
    await using (var check = NewDb())
    {
      var owners = await check.KtmbTickets.AsNoTracking().Where(t => t.BookingNumber == bn2).ToListAsync();
      owners.Should().ContainSingle().Which.AttemptId.Should().Be(attempt);
    }
  }

  [Fact]
  public async Task TwoConcurrentFeatureOwnersNeverBothCommit()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var date = Future();
    for (var i = 0; i < 20; i++)
    {
      var f1 = await Insert(db, user, Passport(), date, new Seed(T(8), BookStatus.Buying, Options: [T(8), T(9)]));
      var f2 = await Insert(db, user, Passport(), date, new Seed(T(8), BookStatus.Buying, Options: [T(8), T(9)]));
      var bn = "BC" + Guid.NewGuid().ToString("N")[..10];
      var results = await Task.WhenAll(Task.Run(() => Own(f1, bn, "T1")), Task.Run(() => Own(f2, bn, "T1")));
      results.Count(r => r.IsSuccess()).Should().Be(1);
      await using var check = NewDb();
      (await check.KtmbTickets.AsNoTracking().CountAsync(t => t.BookingNumber == bn)).Should().Be(1);
    }
  }

  // ---------------------------------------------------------------- evidence and the sweep

  [Fact]
  public async Task EvidenceIsAppendOnlyExceptTheUnreconciledFlip()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var id = await Insert(db, user, Passport(), Future(), new Seed(T(8), BookStatus.Refunded, Options: [T(8), T(9)]));
    var e = new BookingAttemptEvidenceData
    {
      Id = Guid.NewGuid(), BookingId = id, AttemptId = Guid.NewGuid(), Kind = BookingAttemptEvidenceData.Observed,
      Train = T(8), BookingNumber = "B1", TicketNumber = "T1", CreatedAt = DateTime.UtcNow, Unreconciled = true,
    };
    db.BookingAttemptEvidence.Add(e);
    await db.SaveChangesAsync();
    var change = () => db.Database.ExecuteSqlRawAsync("UPDATE \"BookingAttemptEvidence\" SET \"TicketNumber\" = 'X' WHERE \"Id\" = {0}", e.Id);
    await change.Should().ThrowAsync<PostgresException>();
    var delete = () => db.Database.ExecuteSqlRawAsync("DELETE FROM \"BookingAttemptEvidence\" WHERE \"Id\" = {0}", e.Id);
    await delete.Should().ThrowAsync<PostgresException>();
    (await db.Database.ExecuteSqlRawAsync("UPDATE \"BookingAttemptEvidence\" SET \"Unreconciled\" = false WHERE \"Id\" = {0}", e.Id))
      .Should().Be(1);
    var reopen = () => db.Database.ExecuteSqlRawAsync("UPDATE \"BookingAttemptEvidence\" SET \"Unreconciled\" = true WHERE \"Id\" = {0}", e.Id);
    await reopen.Should().ThrowAsync<PostgresException>();
  }

  [Fact]
  public async Task TheSweepResolvesFencesAfterTheLatestRequestedDepartureOnly()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var past = Past();
    var future = Future();
    var party = await NewParty(db, user, T(8));
    // refunded fenced member: pin and guard hold until the sweep stamps (independent of the refund job)
    var ended = await Insert(db, user, Passport(), past, new Seed(T(8), BookStatus.Refunded, Options: [T(8), T(9)], Party: party, PayStarted: true));
    var pending = await Insert(db, user, Passport(), past, new Seed(T(8), BookStatus.Refunded, Options: [T(8), T(9)], Party: party));
    var ahead = await Insert(db, user, Passport(), future, new Seed(T(8), BookStatus.RequireManualIntervention, Options: [T(8), T(9)], PayStarted: true));
    db.BookingAttemptEvidence.Add(new BookingAttemptEvidenceData
    {
      Id = Guid.NewGuid(), BookingId = pending, AttemptId = Guid.NewGuid(), Kind = BookingAttemptEvidenceData.Observed,
      Train = T(8), BookingNumber = "B2", TicketNumber = "T2", CreatedAt = DateTime.UtcNow, Unreconciled = true,
    });
    await db.SaveChangesAsync();

    var cdc = new Cdc();
    var service = new MultiSlotSafetyService(db, Keyer, NullLogger<MultiSlotSafetyService>.Instance);
    var r = await service.Sweep(Now);
    r.FencesResolved.Should().BeGreaterThan(0);

    await using var check = NewDb();
    (await check.Bookings.AsNoTracking().SingleAsync(x => x.Id == ended)).FenceResolvedAt.Should().NotBeNull();
    (await check.Bookings.AsNoTracking().SingleAsync(x => x.Id == ahead)).FenceResolvedAt.Should().BeNull("its departure is ahead");
    (await check.BookingAttemptEvidence.AsNoTracking().AnyAsync(e => e.BookingId == pending && e.Unreconciled)).Should().BeFalse();
    (await check.BookingParties.AsNoTracking().SingleAsync(x => x.Id == party)).PinnedTime.Should().BeNull();
    cdc.Count.Should().Be(0, "the sweep commits the pin event for background publication");
    var pinEvent = await check.BookingCdcOutbox.AsNoTracking().FirstAsync(x =>
      (x.BookingId == ended || x.BookingId == pending) && x.Action == "pin");
    var publisher = new BookingCdcOutboxPublisher(check, cdc, TimeProvider.System, NullLogger<BookingCdcOutboxPublisher>.Instance);
    (await publisher.PublishOne(eventId: pinEvent.Id)).Should().BeTrue();
    cdc.Count.Should().BeGreaterThan(0, "the worker emits the committed pin event");

    // a second sweep changes nothing for these rows
    var again = await service.Sweep(Now);
    (await check.Bookings.AsNoTracking().SingleAsync(x => x.Id == ahead)).FenceResolvedAt.Should().BeNull();
    again.Should().NotBeNull();
  }

  [Fact]
  public async Task TheSweepClearsAnErasedRowsKeyOnlyOnceProtectionEnded()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var gone = await Insert(db, user, Passport(), Past(), new Seed(T(8), BookStatus.Completed, Erased: true));
    var fenced = await Insert(db, user, Passport(), Past(), new Seed(T(8), BookStatus.Refunded, Options: [T(8)], PayStarted: true, Erased: true));
    var protectedRow = await Insert(db, user, Passport(), Future(), new Seed(T(8), BookStatus.Completed, Erased: true));
    // erasure happened after keying: give the erased rows a key (Insert keys only a present passport)
    await db.Database.ExecuteSqlRawAsync(
      "UPDATE \"Bookings\" SET \"PassportKey\" = '\\x01'::bytea WHERE \"Id\" = ANY({0})", new[] { gone, fenced, protectedRow });
    var service = new MultiSlotSafetyService(db, Keyer, NullLogger<MultiSlotSafetyService>.Instance);
    await service.Sweep(Now);
    await using var check = NewDb();
    (await check.Bookings.AsNoTracking().SingleAsync(x => x.Id == gone)).PassportKey.Should().BeNull();
    (await check.Bookings.AsNoTracking().SingleAsync(x => x.Id == protectedRow)).PassportKey.Should().NotBeNull();
    // the fenced row: its fence resolves in this sweep, then the next sweep may clear its key
    await service.Sweep(Now);
    (await check.Bookings.AsNoTracking().SingleAsync(x => x.Id == fenced)).PassportKey.Should().BeNull();
  }
}
