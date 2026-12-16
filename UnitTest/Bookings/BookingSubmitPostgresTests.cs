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

  private sealed class TicketStorage : IBookingStorage
  {
    public Task<Result<string>> Save(Stream stream) => Task.FromResult("ticket-key".ToResult());
    public Task<Result<string>> Get(string key) => throw new NotSupportedException();
    public Task<Result<bool>> Exists(string key) => throw new NotSupportedException();
    public Task<Result<Unit>> Remove(string key) => Task.FromResult(new Unit().ToResult());
  }

  private sealed class Notifier : IBookingNotificationService
  {
    private static Task<Result<Unit>> Ok() => Task.FromResult(new Unit().ToResult());
    public Task<Result<Unit>> NotifyBookingCompleted(Booking booking) => Ok();
    public Task<Result<Unit>> NotifyBookingCancelled(Booking booking) => Ok();
    public Task<Result<Unit>> NotifyBookingTerminated(Booking booking) => Ok();
    public Task<Result<Unit>> NotifyBookingRefunded(Booking booking) => Ok();
    public Task<Result<Unit>> NotifyBookingDuplicate(Booking booking) => Ok();
    public Task<Result<Unit>> NotifyBookingManualIntervention(Booking booking) => Ok();
  }

  // the legacy purchase / prioritize writer, wired to the same real repositories as the batch submit
  private static (BookingService Service, BookingSubmitTests.Rig Rig, BookingRepository Repository, UserRepository Users, TransactionManager Transaction)
    Legacy(MainDbContext db, Events events, int cap = 3, decimal fee = 2)
  {
    var rig = new BookingSubmitTests.Rig
    {
      Policies = new PrioritySettingsRecord
      {
        Policies = [new PriorityPolicyRecord
      { Name = "test priority", Allow = true, FeeValue = fee, SlotCap = cap }]
      }
    };
    var repository = new BookingRepository(db, NullLogger<BookingRepository>.Instance, events);
    var users = new UserRepository(db, NullLogger<UserRepository>.Instance);
    var transaction = new TransactionManager(NullLogger<TransactionManager>.Instance);
    var service = new BookingService(repository, new TicketStorage(),
      new WalletRepository(db, NullLogger<WalletRepository>.Instance),
      new TransactionRepository(db, NullLogger<TransactionRepository>.Instance), transaction,
      new TransactionGenerator(), null!, null!, events, new Notifier(), rig.Settings, null!, users,
      NullLogger<BookingService>.Instance, rig.Time);
    return (service, rig, repository, users, transaction);
  }

  private static SubmitService Service(MainDbContext db, Events events, bool failSecond = false, int cap = 3, decimal fee = 2)
  {
    var (legacy, rig, repository, users, transaction) = Legacy(db, events, cap, fee);
    IBookingCreateCore core = legacy;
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
  public async Task TwoAccountsMayBookTheSamePassengerAndNeitherLearnsOfTheOther()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var first = await NewUser(db);
    var second = await NewUser(db);
    var request = new BookingSubmitRequest([Line(Slot())], "10");
    var events = new Events();
    var results = await Task.WhenAll(Concurrent(first, request, events), Concurrent(second, request, events));
    results.Should().OnlyContain(r => r.IsSuccess(), "KTMB rejects a duplicate passport at buy time; a customer is never told");
    events.Count.Should().Be(2);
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

  // holds the slot's advisory lock on its own connection, like a writer that is half way through its transaction
  private sealed class SlotHolder : IAsyncDisposable
  {
    private readonly NpgsqlConnection connection = new(Conn);
    private NpgsqlTransaction? tx;

    public static async Task<SlotHolder> TakeUser(string userId)
    {
      var h = new SlotHolder();
      await h.connection.OpenAsync();
      h.tx = await h.connection.BeginTransactionAsync();
      await h.Run("UPDATE \"Users\" SET \"Id\" = \"Id\" WHERE \"Id\" = @u", ("u", userId));
      return h;
    }

    public static async Task<SlotHolder> Take(BookingRecord slot)
    {
      var h = new SlotHolder();
      await h.connection.OpenAsync();
      h.tx = await h.connection.BeginTransactionAsync();
      await using var cmd = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@k, 0))", h.connection, h.tx);
      cmd.Parameters.AddWithValue("k", BookingSlots.Key(slot));
      await cmd.ExecuteNonQueryAsync();
      return h;
    }

    public async Task Run(string sql, params (string, object)[] args)
    {
      await using var cmd = new NpgsqlCommand(sql, this.connection, this.tx);
      foreach (var (n, v) in args)
        cmd.Parameters.AddWithValue(n, v);
      await cmd.ExecuteNonQueryAsync();
    }

    public Task Commit() => this.tx!.CommitAsync();

    public async ValueTask DisposeAsync() => await this.connection.DisposeAsync();
  }

  [Fact]
  public async Task AQuoteNeverLooksAtAnotherAccountsBookings()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var owner = await NewUser(db);
    var stranger = await NewUser(db);
    var date = Slot();
    var events = new Events();
    (await Submit(Service(db, events), owner, new BookingSubmitRequest([Line(date, "OWNED123")], "10"))).IsSuccess().Should().BeTrue();

    await using var other = NewDb();
    var rig = Service(other, events);
    var quote = await rig.Quote(stranger, [Line(date, "OWNED123")], null, 10);

    quote.Get().Lines.Single().Problems.Should().BeEmpty("another account's booking is invisible to a quote");
    JsonSerializer.Serialize(quote.Get()).Should().NotContain("OWNED123").And.NotContain("already_booked").And.NotContain("unavailable");
    // the account's OWN booking is still reported (it is their own data)
    var own = await rig.Quote(owner, [Line(date, "OWNED123")], null, 10);
    own.Get().Lines.Single().Problems.Should().Equal("already_booked");
  }

  [Fact]
  public async Task ALegacyPurchaseCannotQueueAPassengerARacingSubmitJustAccepted()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var first = await NewUser(db);
    var date = Slot();
    var events = new Events();
    var accepted = (await Submit(Service(db, events), first, new BookingSubmitRequest([Line(date, "AAA123")], "10"))).Get();
    var slot = Line(date, "BBB123").Booking;
    await using var holder = await SlotHolder.Take(slot);

    var purchase = Task.Run(async () =>
    {
      using var own = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
      await using var d = NewDb();
      return await Legacy(d, events).Service.Create(first, 10m, slot, null, PaymentMethod.Card);
    });
    await Task.Delay(300);
    purchase.IsCompleted.Should().BeFalse("the purchase waits for the slot lock like the submit does");
    // the writer that held the slot commits the same passenger on the same train for the same account
    await holder.Run("UPDATE \"Bookings\" SET \"Passenger_PassportNumber\" = 'BBB123' WHERE \"Id\" = @id", ("id", accepted.BookingIds[0]));
    await holder.Commit();

    var result = await purchase.WaitAsync(TimeSpan.FromSeconds(20));

    var refusal = result.FailureOrDefault().Should().BeOfType<BookingSubmitException>().Subject;
    refusal.Status.Should().Be(409);
    refusal.Code.Should().Be("already_booked");
    await using var check = NewDb();
    (await check.Bookings.CountAsync(b => b.UserId == first && b.Date == slot.Date)).Should().Be(1, "only the accepted booking");
  }

  [Fact]
  public async Task ALegacyPurchaseAndASubmitOfTheSameAccountNeverDeadlockOnASharedSlot()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var date = Slot();
    var events = new Events();
    var slot = Line(date, "LEGACY1").Booking;
    // another writer of this account holds the user row: both of ours queue behind it, then race for the same slot
    await using var holder = await SlotHolder.TakeUser(user);

    var batch = Concurrent(user, new BookingSubmitRequest([Line(date, "BATCH01")], "10"), events);
    var purchase = Task.Run(async () =>
    {
      using var own = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
      await using var d = NewDb();
      return await Legacy(d, events).Service.Create(user, 10m, slot, null, PaymentMethod.Card);
    });
    await Task.Delay(400);
    batch.IsCompleted.Should().BeFalse();
    purchase.IsCompleted.Should().BeFalse();
    await holder.Commit();

    var results = await Task.WhenAll(batch.ContinueWith(t => t.Result.IsSuccess() ? "" : t.Result.FailureOrDefault()!.ToString()),
      purchase.ContinueWith(t => t.Result.IsSuccess() ? "" : t.Result.FailureOrDefault()!.ToString())).WaitAsync(TimeSpan.FromSeconds(30));

    results.Should().OnlyContain(r => r == "", "one lock order (user row, then slot): nobody waits on the other for ever");
    await using var check = NewDb();
    (await check.Bookings.CountAsync(b => b.UserId == user && b.Date == date)).Should().Be(2);
  }

  [Fact]
  public async Task AWalletPurchaseAndTheCompletionOfAnotherWalletBookingOfTheSameAccountNeverDeadlock()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var events = new Events();
    var existing = (await Legacy(db, events).Service.Create(user, 10m, Line(Slot(), "WALLET1").Booking, null, PaymentMethod.Wallet)).Get();
    var slot = Line(Slot(), "WALLET2").Booking;
    // another writer of this account holds the user row: a completion and a purchase queue behind it for the wallet
    await using var holder = await SlotHolder.TakeUser(user);

    var completion = Task.Run(async () =>
    {
      using var own = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
      await using var d = NewDb();
      return (await Legacy(d, events).Service.Complete(existing.Id, "BN123", "TN123", new MemoryStream([1]))).IsSuccess() ? "" : "complete failed";
    });
    var purchase = Task.Run(async () =>
    {
      using var own = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
      await using var d = NewDb();
      var r = await Legacy(d, events).Service.Create(user, 10m, slot, null, PaymentMethod.Wallet);
      return r.IsSuccess() ? "" : r.FailureOrDefault()!.ToString();
    });
    await Task.Delay(400);
    completion.IsCompleted.Should().BeFalse();
    purchase.IsCompleted.Should().BeFalse();
    await holder.Commit();

    var results = await Task.WhenAll(completion, purchase).WaitAsync(TimeSpan.FromSeconds(30));

    results.Should().OnlyContain(r => r == "", "user row before wallet row for the completion too: no 40P01");
    await using var check = NewDb();
    (await check.Bookings.SingleAsync(b => b.Id == existing.Id)).Status.Should().Be((byte)BookStatus.Completed);
    (await check.Bookings.CountAsync(b => b.UserId == user)).Should().Be(2);
  }

  [Fact]
  public async Task ALegacyPurchaseOfAFreePassengerStillWorksUnderTheSlotLock()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var slot = Line(Slot(), "FREE123").Booking;

    var result = await Legacy(db, new Events()).Service.Create(user, 10m, slot, null, PaymentMethod.Card);

    result.IsSuccess().Should().BeTrue(result.FailureOrDefault()?.ToString());
  }

  [Fact]
  public async Task APrioritizeCountsThePriorityPlacesAnotherWriterCommittedWhileItWaited()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var first = await NewUser(db);
    var second = await NewUser(db);
    var date = Slot();
    var events = new Events();
    var mine = (await Submit(Service(db, events, cap: 1), first, new BookingSubmitRequest([Line(date, "AAA123")], "10"))).Get();
    var theirs = (await Submit(Service(db, events, cap: 1), second, new BookingSubmitRequest([Line(date, "BBB123")], "10"))).Get();
    await using var holder = await SlotHolder.Take(Line(date).Booking);

    var prioritize = Task.Run(async () =>
    {
      using var own = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
      await using var d = NewDb();
      return await Legacy(d, events, cap: 1).Service.Prioritize(first, mine.BookingIds[0], expectedPriorityFee: "2");
    });
    await Task.Delay(300);
    prioritize.IsCompleted.Should().BeFalse("the prioritize waits for the slot lock like the submit does");
    // the writer that held the slot took the last priority place and committed
    await holder.Run("UPDATE \"Bookings\" SET \"Priority\" = true, \"PriorityFee\" = 2 WHERE \"Id\" = @id", ("id", theirs.BookingIds[0]));
    await holder.Commit();

    var result = await prioritize.WaitAsync(TimeSpan.FromSeconds(20));

    result.FailureOrDefault().Should().BeOfType<Domain.Exceptions.InvalidBookingOperationException>("the cap is counted from what was committed");
    await using var check = NewDb();
    (await check.Bookings.CountAsync(b => b.Date == date && b.Priority)).Should().Be(1);
  }

  [Fact]
  public async Task APrioritizeTakesThePlaceWhenTheSlotIsFree()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var date = Slot();
    var events = new Events();
    var booking = (await Submit(Service(db, events, cap: 1), user, new BookingSubmitRequest([Line(date, "AAA123")], "10"))).Get();

    var result = await Legacy(db, events, cap: 1).Service.Prioritize(user, booking.BookingIds[0], expectedPriorityFee: "2");

    result.IsSuccess().Should().BeTrue(result.FailureOrDefault()?.ToString());
  }

  [Fact]
  public async Task AFlatPriorityFeeWithMoreThanEightDecimalsIsStoredAndChargedAsQuoted()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var date = Slot();
    var events = new Events();
    var service = Service(db, events, fee: 0.123456785m);
    var quote = (await service.Quote(user, [Line(date, "FEE123", true)], null, 10)).Get();
    quote.Lines[0].PriorityFee.Should().Be(0.12345679m, "rounded away from zero to the stored precision, like PostgreSQL");

    var request = new BookingSubmitRequest([Line(date, "FEE123", true) with { ExpectedCost = quote.Lines[0].Cost }], quote.Total);
    var submitted = await Submit(service, user, request);

    submitted.IsSuccess().Should().BeTrue(submitted.FailureOrDefault()?.ToString());
    await using var check = NewDb();
    (await check.Bookings.SingleAsync(b => b.UserId == user)).PriorityFee.Should().Be(quote.Lines[0].PriorityFee);
  }

  // ---- POST purchase with an Idempotency-Key: same lock, same table, same rules ----

  private static string PurchaseHash(string body) => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("purchase:" + body)));

  private static Task<Result<BookingPrincipal>> Purchase(SubmitService service, string user, DateOnly date,
    string key = "pk", string body = "a", PaymentMethod method = PaymentMethod.Card, string passport = "TEST123") =>
    service.Purchase(user, key, PurchaseHash(body), 10m, Line(date, passport).Booking, null, method);

  [Fact]
  public async Task PurchaseReplaysTheSameBookingAndConflictsOnADifferentBody()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var events = new Events();
    var date = Slot();
    var first = (await Purchase(Service(db, events), user, date)).Get();
    await using var other = NewDb();
    var again = (await Purchase(Service(other, events), user, date)).Get();
    again.Id.Should().Be(first.Id);
    var conflict = (BookingSubmitException)(await Purchase(Service(other, events), user, date, body: "b")).FailureOrDefault()!;
    conflict.Status.Should().Be(409);
    await using var check = NewDb();
    (await check.Bookings.CountAsync(b => b.UserId == user)).Should().Be(1);
    var audit = await check.BookingSubmissions.SingleAsync(s => s.UserId == user);
    audit.IdempotencyKey.Should().Be("pk");
    audit.Response.Should().Contain(first.Id.ToString()).And.NotContain("TEST123").And.NotContain("Passenger");
    audit.SavedCardId.Should().NotBeNull();
    (await check.Bookings.SingleAsync(b => b.UserId == user)).SubmissionId.Should().BeNull();
    events.Count.Should().Be(1);
  }

  [Fact]
  public async Task PurchaseKeysAreScopedPerUserAndSharedWithSubmitLines()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var a = await NewUser(db);
    var b = await NewUser(db);
    var events = new Events();
    var date = Slot();
    var one = (await Purchase(Service(db, events), a, date)).Get();
    var two = (await Purchase(Service(db, events), b, date, passport: "OTHER999")).Get();
    one.Id.Should().NotBe(two.Id);
    var submitUser = await NewUser(db);
    (await Submit(Service(db, events), submitUser, new BookingSubmitRequest([Line(Slot())], "10"), "same")).IsSuccess().Should().BeTrue();
    ((BookingSubmitException)(await Purchase(Service(db, events), submitUser, Slot(), "same")).FailureOrDefault()!)
      .Code.Should().Be("idempotency_conflict");
    (await db.Bookings.CountAsync(x => x.UserId == submitUser)).Should().Be(1);
  }

  [Fact]
  public async Task ConcurrentIdenticalPurchasesAcrossTwoConnectionsCreateOneBooking()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var date = Slot();
    var events = new Events();
    await using var connection = new NpgsqlConnection(Conn);
    await connection.OpenAsync();
    await using var tx = await connection.BeginTransactionAsync();
    await using var cmd = new NpgsqlCommand("UPDATE \"Users\" SET \"Id\" = \"Id\" WHERE \"Id\" = @u", connection, tx);
    cmd.Parameters.AddWithValue("u", user);
    await cmd.ExecuteNonQueryAsync();
    Task<Result<BookingPrincipal>> Run() => Task.Run(async () =>
    {
      using var own = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
      await using var d = NewDb();
      return await Purchase(Service(d, events), user, date);
    });
    var a = Run();
    var b = Run();
    await Task.Delay(250);
    a.IsCompleted.Should().BeFalse();
    b.IsCompleted.Should().BeFalse();
    await tx.CommitAsync();
    var results = await Task.WhenAll(a, b).WaitAsync(TimeSpan.FromSeconds(20));
    results.Should().OnlyContain(r => r.IsSuccess());
    results[0].Get().Id.Should().Be(results[1].Get().Id);
    await using var check = NewDb();
    (await check.Bookings.CountAsync(x => x.UserId == user)).Should().Be(1);
    (await check.BookingSubmissions.CountAsync(x => x.UserId == user)).Should().Be(1);
    events.Count.Should().Be(1);
  }

  [Fact]
  public async Task AWalletPurchaseWithAKeyDebitsTheWalletOnceAndAFailureRollsEverythingBack()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var date = Slot();
    var events = new Events();
    (await Purchase(Service(db, events), user, date, method: PaymentMethod.Wallet)).IsSuccess().Should().BeTrue();
    (await Purchase(Service(db, events), user, date, method: PaymentMethod.Wallet)).IsSuccess().Should().BeTrue();
    await using var check = NewDb();
    var wallet = await check.Wallets.SingleAsync(w => w.UserId == user);
    wallet.Usable.Should().Be(15);
    wallet.BookingReserve.Should().Be(10);
    // 25 is the whole balance: a second distinct booking costing 20 must fail and leave no audit row behind
    var failed = await Service(db, events).Purchase(user, "poor", PurchaseHash("x"), 20m, Line(Slot()).Booking, null, PaymentMethod.Wallet);
    failed.IsFailure().Should().BeTrue();
    await using var after = NewDb();
    (await after.BookingSubmissions.CountAsync(s => s.UserId == user && s.IdempotencyKey == "poor")).Should().Be(0);
    (await after.Wallets.SingleAsync(w => w.UserId == user)).Usable.Should().Be(15);
    events.Count.Should().Be(1);
  }

  [Fact]
  public async Task AnErasedAccountCannotPurchaseOrReplay()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var date = Slot();
    (await Purchase(Service(db, new Events()), user, date)).IsSuccess().Should().BeTrue();
    await db.Database.ExecuteSqlRawAsync("UPDATE \"Users\" SET \"WipedAt\" = NOW() WHERE \"Id\" = {0}", user);
    ((BookingSubmitException)(await Purchase(Service(db, new Events()), user, date)).FailureOrDefault()!)
      .Code.Should().Be("user_unavailable");
  }

  // ---- the customer-facing card payment summary on a real database ----

  private static async Task<Guid> AddBooking(MainDbContext db, string user)
  {
    var events = new Events();
    return (await Purchase(Service(db, events), user, Slot(), key: Guid.NewGuid().ToString("N"))).Get().Id;
  }

  private static CardChargeData Charge(Guid booking, string user, Guid card, CardChargeState state,
    decimal amount = 10, decimal captured = 0, int minutes = 0) => new()
  {
    Id = Guid.NewGuid(),
    BookingId = booking,
    SavedCardId = card,
    UserId = user,
    Amount = amount,
    IntentId = "int_" + Guid.NewGuid().ToString("N"),
    State = (byte)state,
    CapturedAmount = captured,
    CreatedAt = DateTime.UtcNow.AddMinutes(minutes),
    UpdatedAt = DateTime.UtcNow.AddMinutes(minutes),
  };

  [Fact]
  public async Task PaymentReaderShowsTheCardThatWasChargedNotTheUsersCurrentCardAndNeverAnotherUsersCard()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var stranger = await NewUser(db);
    var booking = await AddBooking(db, user);
    var withoutCharge = await AddBooking(db, user);
    var chargedCard = await db.SavedCards.SingleAsync(c => c.UserId == user);
    chargedCard.Brand = "visa";
    chargedCard.Last4 = "4242";
    // the customer later replaces the card
    chargedCard.Status = (byte)SavedCardStatus.Removed;
    var current = new SavedCardData
    {
      Id = Guid.NewGuid(), UserId = user, Status = (byte)SavedCardStatus.Active, Brand = "mastercard", Last4 = "9999",
      ConsentId = "c_" + Guid.NewGuid().ToString("N"), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
    };
    var strangerCard = await db.SavedCards.SingleAsync(c => c.UserId == stranger);
    strangerCard.Brand = "amex";
    strangerCard.Last4 = "0005";
    db.SavedCards.Add(current);
    db.CardCharges.Add(Charge(booking, user, chargedCard.Id, CardChargeState.Captured, 10, 10));
    await db.SaveChangesAsync();

    var reader = new BookingPaymentReader(db, NullLogger<BookingPaymentReader>.Instance);
    var map = (await reader.Summaries([(booking, user), (withoutCharge, user)])).Get();
    var s = map[booking];
    s.PaymentState.Should().Be(BookingPaymentState.Captured);
    s.PaymentAmount.Should().Be(10);
    s.CardBrand.Should().Be("visa");
    s.CardLast4.Should().Be("4242");
    map.Should().NotContainKey(withoutCharge);

    // asking as someone who is not the booking's owner yields nothing
    (await reader.Summaries([(booking, stranger)])).Get().Should().BeEmpty();

    // a charge pointing at another user's card shows the amount but never that card
    var leaky = await AddBooking(db, user);
    db.CardCharges.Add(Charge(leaky, user, strangerCard.Id, CardChargeState.Authorized, 7));
    await db.SaveChangesAsync();
    var leak = (await reader.Summaries([(leaky, user)])).Get()[leaky];
    leak.PaymentState.Should().Be(BookingPaymentState.Authorized);
    leak.CardBrand.Should().BeNull();
    leak.CardLast4.Should().BeNull();
  }

  [Fact]
  public async Task PaymentReaderPicksTheMostRelevantChargeOfSeveralAttempts()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var booking = await AddBooking(db, user);
    var card = await db.SavedCards.SingleAsync(c => c.UserId == user);
    card.Brand = "visa";
    card.Last4 = "4242";
    db.CardCharges.Add(Charge(booking, user, card.Id, CardChargeState.Declined, minutes: -3));
    db.CardCharges.Add(Charge(booking, user, card.Id, CardChargeState.Voided, minutes: -2));
    db.CardCharges.Add(Charge(booking, user, card.Id, CardChargeState.Authorized, amount: 12, minutes: -1));
    await db.SaveChangesAsync();
    var reader = new BookingPaymentReader(db, NullLogger<BookingPaymentReader>.Instance);
    var s = (await reader.Summaries([(booking, user)])).Get()[booking];
    s.PaymentState.Should().Be(BookingPaymentState.Authorized);
    s.PaymentAmount.Should().Be(12);
  }
}
