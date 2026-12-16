using System.Security.Cryptography;
using System.Text.Json;
using System.Transactions;
using App.Modules.Bookings.Data;
using App.Modules.Cards.Data;
using App.Modules.Transactions.Data;
using App.Modules.Users.Data;
using App.Modules.Wallets.Data;
using App.StartUp.Database;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Booking;
using Domain.Card;
using Domain.Transaction;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using UnitTest.Cards;
using Transaction = System.Transactions.Transaction;
using TransactionManager = App.Modules.System.TransactionManager;

namespace UnitTest.Bookings;

// Opt in with ZINC_TEST_PG. Independent users/slots; migration gate is shared with card tests.
public class BookingSubmitPostgresTests
{
  private static readonly string? Conn = Environment.GetEnvironmentVariable("ZINC_TEST_PG");
  private sealed class Monitor(Dictionary<string, DatabaseOption> value) : IOptionsMonitor<Dictionary<string, DatabaseOption>>
  {
    public Dictionary<string, DatabaseOption> CurrentValue => value;
    public Dictionary<string, DatabaseOption> Get(string? name) => value;
    public IDisposable? OnChange(Action<Dictionary<string, DatabaseOption>, string?> listener) => null;
  }

  private static MainDbContext NewDb()
  {
    var conn = new NpgsqlConnectionStringBuilder(Conn!);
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

  private sealed class Events : IBookingCdcRepository
  {
    public int Count;
    public Task<Result<Unit>> Add(string action)
    {
      Transaction.Current.Should().BeNull("CDC fires once after the outer commit");
      Interlocked.Increment(ref this.Count);
      return Task.FromResult(new Unit().ToResult());
    }
  }

  private static async Task<string> NewUser(MainDbContext db)
  {
    await PgMigrate.Once(db);
    var id = "wp12_" + Guid.NewGuid().ToString("N");
    db.Users.Add(new UserData { Id = id, Username = id });
    db.Wallets.Add(new WalletData { Id = Guid.NewGuid(), UserId = id, Usable = 25 });
    await db.SaveChangesAsync();
    var cards = new CardRepository(db, TimeProvider.System, NullLogger<CardRepository>.Instance);
    var pending = (await cards.CreatePending(id)).Get();
    (await cards.Activate(pending.Id, new VerifiedCard
    {
      ConsentId = "test_" + Guid.NewGuid().ToString("N"),
      ExpYear = 9999,
      ExpMonth = 12
    })).IsSuccess().Should().BeTrue();
    return id;
  }

  private static BookingSubmitLine Line(DateOnly date, string passport = "TEST123", bool priority = false) =>
    BookingSubmitTests.Line(passport, priority, priority ? "12" : "10") with
    { Booking = BookingSubmitTests.Line(passport).Booking with { Date = date } };

  private static DateOnly Slot() => new DateOnly(2100, 1, 1).AddDays(Random.Shared.Next(0, 1_000_000));
  private static string Hash(BookingSubmitRequest request) =>
    Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request)));

  private sealed class FailSecond(IBookingCreateCore inner) : IBookingCreateCore
  {
    private int calls;
    public Task<Result<BookingPrincipal>> CreateCore(string userId, decimal cost, BookingRecord record,
      BookingPriceBreakdown? breakdown, PaymentMethod method) => ++this.calls == 2
      ? Task.FromResult((Result<BookingPrincipal>)new BookingSubmitException(422, "test_failure", "Test second line failed"))
      : inner.CreateCore(userId, cost, record, breakdown, method);
  }

  private static SubmitService Service(MainDbContext db, Events events, bool failSecond = false, int cap = 3)
  {
    var rig = new BookingSubmitTests.Rig
    {
      Policies = new PrioritySettingsRecord
      {
        Policies = [new PriorityPolicyRecord
      { Name = "test priority", Allow = true, FeeValue = 2, SlotCap = cap }]
      }
    };
    var repository = new BookingRepository(db, NullLogger<BookingRepository>.Instance, events);
    var users = new UserRepository(db, NullLogger<UserRepository>.Instance);
    var transaction = new TransactionManager(NullLogger<TransactionManager>.Instance);
    IBookingCreateCore core = new BookingService(repository, null!,
      new WalletRepository(db, NullLogger<WalletRepository>.Instance),
      new TransactionRepository(db, NullLogger<TransactionRepository>.Instance), transaction,
      new TransactionGenerator(), null!, null!, events, null!, rig.Settings, null!, users,
      NullLogger<BookingService>.Instance, rig.Time);
    if (failSecond) core = new FailSecond(core);
    return new SubmitService(new BookingSubmissionRepository(db), core, repository,
      new CardRepository(db, TimeProvider.System, NullLogger<CardRepository>.Instance), users,
      rig.Costs, rig.Timings, rig.Schedules, rig.Settings, transaction, events, rig.Time);
  }

  private static Task<Result<BookingSubmitResponse>> Submit(SubmitService service, string user,
    BookingSubmitRequest request, string key = "test") => service.Submit(user, key, Hash(request), request, null, 10);

  [Fact]
  public async Task PersistsIndependentBookingsOneAuditResponseAndNoWalletDebit()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var events = new Events();
    var date = Slot();
    var request = new BookingSubmitRequest([Line(date), Line(date, "OTHER123", true)], "22");
    var response = (await Submit(Service(db, events), user, request)).Get();
    await using var check = NewDb();
    var rows = await check.Bookings.Where(b => b.UserId == user).Include(b => b.Transaction).ToListAsync();
    rows.Should().HaveCount(2);
    rows.Should().OnlyContain(b => b.SubmissionId == response.SubmissionId && b.PaymentMethod == 1);
    rows.Select(b => b.Transaction.TransactionType).Should().OnlyContain(t => t == 16);
    rows.Select(b => b.Transaction.Amount).Should().OnlyContain(a => a == 10);
    rows.Single(b => b.Priority).PriorityFee.Should().Be(2);
    (await check.Wallets.SingleAsync(w => w.UserId == user)).Usable.Should().Be(25);
    (await check.Wallets.SingleAsync(w => w.UserId == user)).BookingReserve.Should().Be(0);
    var audit = await check.BookingSubmissions.SingleAsync(s => s.UserId == user);
    audit.QuotedTotal.Should().Be(22);
    audit.LineCount.Should().Be(2);
    JsonSerializer.Deserialize<StoredBookingSubmission>(audit.Response)!.Result.Should().BeEquivalentTo(response);
    audit.Response.Should().NotContain("TEST123").And.NotContain("Passenger");
    events.Count.Should().Be(1);
  }

  [Fact]
  public async Task LaterCreateFailureRollsBackFirstBookingLedgerAndSubmission()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var date = Slot();
    var events = new Events();
    var request = new BookingSubmitRequest([Line(date), Line(date, "OTHER123")], "20");
    (await Submit(Service(db, events, failSecond: true), user, request)).IsFailure().Should().BeTrue();
    await using var check = NewDb();
    (await check.Bookings.CountAsync(b => b.UserId == user)).Should().Be(0);
    (await check.BookingSubmissions.CountAsync(s => s.UserId == user)).Should().Be(0);
    (await check.Transactions.CountAsync(t => t.Wallet.UserId == user)).Should().Be(0);
    events.Count.Should().Be(0);
  }

  [Fact]
  public async Task InvalidSecondLineCreatesNothing()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var date = Slot();
    var request = new BookingSubmitRequest([Line(date), Line(date, "OTHER123") with { ExpectedCost = "9" }], "19");
    var error = (BookingSubmitException)(await Submit(Service(db, new Events()), user, request)).FailureOrDefault()!;
    error.Lines.Single(l => l.Index == 1).Problems.Should().Contain("price_changed");
    await using var check = NewDb();
    (await check.Bookings.CountAsync(b => b.UserId == user)).Should().Be(0);
    (await check.BookingSubmissions.CountAsync(s => s.UserId == user)).Should().Be(0);
  }

  private static Task<Result<BookingSubmitResponse>> Concurrent(string user, BookingSubmitRequest request,
    Events events, int cap = 3) => Task.Run(async () =>
    {
      using var own = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
      await using var db = NewDb();
      return await Submit(Service(db, events, cap: cap), user, request);
    });

  [Fact]
  public async Task ConcurrentIdenticalKeysAcrossTwoConnectionsReturnOneSetOfBookings()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var date = Slot();
    var request = new BookingSubmitRequest([Line(date), Line(date, "OTHER123")], "20");
    var events = new Events();
    await using var connection = new NpgsqlConnection(Conn);
    await connection.OpenAsync();
    await using var tx = await connection.BeginTransactionAsync();
    await using var cmd = new NpgsqlCommand("UPDATE \"Users\" SET \"Id\" = \"Id\" WHERE \"Id\" = @u", connection, tx);
    cmd.Parameters.AddWithValue("u", user);
    await cmd.ExecuteNonQueryAsync();
    var a = Concurrent(user, request, events);
    var b = Concurrent(user, request, events);
    await Task.Delay(250);
    a.IsCompleted.Should().BeFalse();
    b.IsCompleted.Should().BeFalse();
    await tx.CommitAsync();
    var results = await Task.WhenAll(a, b).WaitAsync(TimeSpan.FromSeconds(20));
    results.Should().OnlyContain(r => r.IsSuccess());
    results[0].Get().Should().BeEquivalentTo(results[1].Get());
    await using var check = NewDb();
    (await check.Bookings.CountAsync(x => x.UserId == user)).Should().Be(2);
    (await check.BookingSubmissions.CountAsync(x => x.UserId == user)).Should().Be(1);
    events.Count.Should().Be(1);
  }

  [Fact]
  public async Task ConcurrentDifferentBodiesWithSameKeyConflict()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var date = Slot();
    var a = new BookingSubmitRequest([Line(date)], "10");
    var b = new BookingSubmitRequest([Line(date, "OTHER123")], "10");
    var events = new Events();
    var results = await Task.WhenAll(Concurrent(user, a, events), Concurrent(user, b, events));
    results.Count(r => r.IsSuccess()).Should().Be(1);
    ((BookingSubmitException)results.Single(r => r.IsFailure()).FailureOrDefault()!).Status.Should().Be(409);
    (await db.Bookings.CountAsync(x => x.UserId == user)).Should().Be(1);
    events.Count.Should().Be(1);
  }

  [Fact]
  public async Task RefusesErasedAccountsBeforeWritingAnything()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    await db.Database.ExecuteSqlRawAsync("UPDATE \"Users\" SET \"WipedAt\" = NOW() WHERE \"Id\" = {0}", user);
    var request = new BookingSubmitRequest([Line(Slot())], "10");
    ((BookingSubmitException)(await Submit(Service(db, new Events()), user, request)).FailureOrDefault()!)
      .Code.Should().Be("user_unavailable");
    (await db.Bookings.CountAsync(x => x.UserId == user)).Should().Be(0);
    (await db.BookingSubmissions.CountAsync(x => x.UserId == user)).Should().Be(0);
  }

  [Fact]
  public async Task SubmitWaitsForAnErasureAndRefusesTheWholeRequestAfterItCommits()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var events = new Events();
    Task<Result<BookingSubmitResponse>> submit;
    using (var wipe = new TransactionScope(TransactionScopeOption.Required, TransactionScopeAsyncFlowOption.Enabled))
    {
      await using var wdb = NewDb();
      await wdb.Database.ExecuteSqlRawAsync("UPDATE \"Users\" SET \"WipedAt\" = NOW() WHERE \"Id\" = {0}", user);
      submit = Concurrent(user, new BookingSubmitRequest([Line(Slot()), Line(Slot(), "OTHER123")], "20"), events);
      await Task.Delay(250);
      submit.IsCompleted.Should().BeFalse();
      wipe.Complete();
    }
    ((BookingSubmitException)(await submit).FailureOrDefault()!).Code.Should().Be("user_unavailable");
    await using var check = NewDb();
    (await check.Bookings.CountAsync(x => x.UserId == user)).Should().Be(0);
    events.Count.Should().Be(0);
  }

  [Fact]
  public async Task ConcurrentPrioritySubmitsForDifferentUsersCannotExceedTheSlotCap()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var first = await NewUser(db);
    var second = await NewUser(db);
    var date = Slot();
    var events = new Events();
    var a = new BookingSubmitRequest([Line(date, "FIRST123", true)], "12");
    var b = new BookingSubmitRequest([Line(date, "OTHER123", true)], "12");
    var results = await Task.WhenAll(Concurrent(first, a, events, 1), Concurrent(second, b, events, 1));
    results.Count(r => r.IsSuccess()).Should().Be(1);
    ((BookingSubmitException)results.Single(r => r.IsFailure()).FailureOrDefault()!).Lines[0]
      .Problems.Should().Contain("priority_full");
    (await db.Bookings.CountAsync(x => x.Date == date && x.Priority)).Should().Be(1);
  }

  public static TheoryData<BookStatus, bool> Statuses => new()
  {
    { BookStatus.Pending, true }, { BookStatus.Buying, true }, { BookStatus.Completed, true },
    { BookStatus.Recovering, true }, { BookStatus.RequireManualIntervention, true },
    { BookStatus.Cancelled, false }, { BookStatus.Refunded, false }, { BookStatus.Terminated, false },
    { BookStatus.Duplicate, false },
  };

  [Fact]
  public async Task ConcurrentSubmitsCannotCreateTheSamePassportOnTheSameTrainForDifferentUsers()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var first = await NewUser(db);
    var second = await NewUser(db);
    var request = new BookingSubmitRequest([Line(Slot())], "10");
    var events = new Events();
    var results = await Task.WhenAll(Concurrent(first, request, events), Concurrent(second, request, events));
    results.Count(r => r.IsSuccess()).Should().Be(1);
    ((BookingSubmitException)results.Single(r => r.IsFailure()).FailureOrDefault()!).Lines[0]
      .Problems.Should().Contain("already_booked");
    events.Count.Should().Be(1);
  }

  [Fact]
  public async Task TheSameIdempotencyKeyIsIndependentForDifferentUsers()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var first = await NewUser(db);
    var second = await NewUser(db);
    var date = Slot();
    var events = new Events();
    var results = await Task.WhenAll(
      Concurrent(first, new BookingSubmitRequest([Line(date, "FIRST123")], "10"), events),
      Concurrent(second, new BookingSubmitRequest([Line(date, "OTHER123")], "10"), events));
    results.Should().OnlyContain(r => r.IsSuccess());
    results[0].Get().SubmissionId.Should().NotBe(results[1].Get().SubmissionId);
    events.Count.Should().Be(2);
  }

  [Fact]
  public async Task CardIsRereadAfterWaitingForTheUserLock()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var events = new Events();
    Task<Result<BookingSubmitResponse>> submit;
    using (var change = new TransactionScope(TransactionScopeOption.Required, TransactionScopeAsyncFlowOption.Enabled))
    {
      await using var cdb = NewDb();
      await cdb.Database.ExecuteSqlRawAsync("UPDATE \"Users\" SET \"Id\" = \"Id\" WHERE \"Id\" = {0}", user);
      await cdb.SavedCards.Where(c => c.UserId == user).ExecuteUpdateAsync(u => u.SetProperty(c => c.Status, (byte)SavedCardStatus.Invalid));
      submit = Concurrent(user, new BookingSubmitRequest([Line(Slot())], "10"), events);
      await Task.Delay(250);
      submit.IsCompleted.Should().BeFalse();
      change.Complete();
    }
    ((BookingSubmitException)(await submit).FailureOrDefault()!).Code.Should().Be("card_required");
    (await db.Bookings.CountAsync(b => b.UserId == user)).Should().Be(0);
    events.Count.Should().Be(0);
  }

  [Theory, MemberData(nameof(Statuses))]
  public async Task ActivePassportDuplicatesAreRejectedButEndedBookingsAllowAnotherRequest(BookStatus status, bool blocks)
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var date = Slot();
    var events = new Events();
    var request = new BookingSubmitRequest([Line(date)], "10");
    var first = (await Submit(Service(db, events), user, request)).Get();
    await db.Bookings.Where(b => b.Id == first.BookingIds[0]).ExecuteUpdateAsync(u => u.SetProperty(b => b.Status, (byte)status));
    await using var other = NewDb();
    var result = await Submit(Service(other, events), user, request, "second");
    result.IsFailure().Should().Be(blocks);
    if (blocks)
      ((BookingSubmitException)result.FailureOrDefault()!).Lines[0].Problems.Should().Contain("already_booked");
  }
}
