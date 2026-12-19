using System.Collections.Concurrent;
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
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using UnitTest.Cards;
using TxManager = App.Modules.System.TransactionManager;

namespace UnitTest.Bookings;

[CollectionDefinition("MultiSlotSafety", DisableParallelization = true)]
public class MultiSlotSafetyCollection;

// Real row/advisory locks and separate connections. No database is touched unless
// the caller explicitly opts in with ZINC_TEST_PG.
[Collection("MultiSlotSafety")]
public class MultiSlotLifecyclePostgresTests
{
  private static readonly string? Conn = Environment.GetEnvironmentVariable("ZINC_TEST_PG");
  internal static readonly TimeOnly Early = new(8, 30);
  internal static readonly TimeOnly Late = new(9, 0);
  internal static readonly IPassportKeyer Keyer = new PassportKeyer(Options.Create(new BookingOption
  { PassportKeySecret = new string('G', 32) }));

  private sealed class Monitor(Dictionary<string, DatabaseOption> value)
    : IOptionsMonitor<Dictionary<string, DatabaseOption>>
  {
    public Dictionary<string, DatabaseOption> CurrentValue => value;
    public Dictionary<string, DatabaseOption> Get(string? name) => value;
    public IDisposable? OnChange(Action<Dictionary<string, DatabaseOption>, string?> listener) => null;
  }

  internal static MainDbContext NewDb()
  {
    var c = new NpgsqlConnectionStringBuilder(Conn!);
    return new MainDbContext(new Monitor(new()
    {
      [MainDbContext.Key] = new DatabaseOption
      { Host = c.Host!, Port = c.Port, Database = c.Database!, User = c.Username!, Password = c.Password! },
    }), NullLoggerFactory.Instance);
  }

  internal sealed class Events : IBookingCdcRepository
  {
    public readonly ConcurrentQueue<string> Actions = new();
    public Task<Result<Unit>> Add(string action)
    {
      System.Transactions.Transaction.Current.Should().BeNull("events are emitted after commit");
      this.Actions.Enqueue(action);
      return Task.FromResult(new Unit().ToResult());
    }
  }

  internal static BookingRepository Repo(MainDbContext db, Events? events = null) =>
    new(db, NullLogger<BookingRepository>.Instance, events ?? new Events(), Keyer);
  internal static TxManager Tx() => new(NullLogger<TxManager>.Instance);

  internal static BookingService Service(MainDbContext db, Events? events = null)
  {
    var e = events ?? new Events();
    return new BookingService(Repo(db, e), null!, null!, null!, Tx(), null!, null!, null!, e,
      null!, null!, null!, null!, NullLogger<BookingService>.Instance);
  }

  internal static async Task GuardOn(MainDbContext db)
  {
    await PgMigrate.Once(db);
    await db.MultiSlotSafety.Where(x => x.Id == 1).ExecuteUpdateAsync(s =>
      s.SetProperty(x => x.PassportGuard, true)
        .SetProperty(x => x.PassportKeyId, Keyer.Identity)
        .SetProperty(x => x.PassportBackfillAt, DateTime.UtcNow)
        .SetProperty(x => x.TicketBackfillAt, DateTime.UtcNow));
  }

  internal static async Task<BookingData> Seed(MainDbContext db, string? passport = null, DateOnly? date = null,
    bool feature = true, Guid? party = null, BookStatus status = BookStatus.Pending)
  {
    var user = "ms_" + Guid.NewGuid().ToString("N");
    var wallet = new WalletData { Id = Guid.NewGuid(), UserId = user };
    db.Users.Add(new UserData { Id = user, Username = user });
    db.Wallets.Add(wallet);
    var transaction = new TransactionData
    {
      Id = Guid.NewGuid(), CreatedAt = DateTime.UtcNow, WalletId = wallet.Id,
      Name = "multi-slot fixture", Amount = 10, From = "card", To = "booking", TransactionType = 16,
    };
    db.Transactions.Add(transaction);
    var p = passport ?? Guid.NewGuid().ToString("N");
    var booking = new BookingData
    {
      Id = Guid.NewGuid(), UserId = user, TransactionId = transaction.Id, CreatedAt = DateTime.UtcNow,
      Date = date ?? new DateOnly(2200, 1, 1).AddDays(Random.Shared.Next(500_000)), Time = Early,
      Direction = TrainDirection.WToJ.ToData(),
      Status = (byte)status, PaymentMethod = (byte)PaymentMethod.Card,
      SlotOptions = feature ? [Early, Late] : null, LastSlotTime = feature ? Late : null, PartyId = party,
      Passenger = new BookingPassengerData
      { FullName = "Fixture Passenger", Gender = 0, PassportExpiry = new DateOnly(9999, 1, 1), PassportNumber = p },
    };
    Keyer.Stamp(booking);
    db.Bookings.Add(booking);
    await db.SaveChangesAsync();
    var cards = new CardRepository(db, TimeProvider.System, NullLogger<CardRepository>.Instance);
    (await cards.SaveCustomer(user, "customer_" + user)).IsSuccess().Should().BeTrue();
    var card = (await cards.CreatePending(user)).Get();
    (await cards.Activate(card.Id, new VerifiedCard
    { ConsentId = "consent_" + user, ExpYear = 9999, ExpMonth = 12 })).IsSuccess().Should().BeTrue();
    return booking;
  }

  internal static async Task<Result<BookingPrincipal?>> Buy(Guid id, TimeOnly time,
    ICardPaymentGateway? gateway = null)
  {
    await using var db = NewDb();
    var repo = Repo(db);
    var buyer = new CardBuyer(repo, Tx(),
      new CardRepository(db, TimeProvider.System, NullLogger<CardRepository>.Instance),
      new CardChargeRepository(db, TimeProvider.System, NullLogger<CardChargeRepository>.Instance),
      gateway ?? new FakePayGateway(), null!, null!, new CardSettings(), TimeProvider.System, NullLogger<CardBuyer>.Instance);
    return await buyer.Buy(id, time);
  }

  // Both gateway authorizations finish before either is adopted. This forces
  // the precise race the second check must handle, including its losing void.
  private sealed class RendezvousGateway(int expected = 2) : ICardPaymentGateway
  {
    private readonly FakePayGateway other = new();
    private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int arrivals;
    public readonly ConcurrentBag<Guid> Authorized = [];
    public readonly ConcurrentBag<Guid> Voided = [];
    public readonly ConcurrentBag<string> VoidIntents = [];
    public async Task<CardAuthOutcome> Authorize(CardAuthRequest request)
    {
      this.Authorized.Add(request.ChargeId);
      if (Interlocked.Increment(ref this.arrivals) == expected)
        this.release.TrySetResult();
      await this.release.Task.WaitAsync(TimeSpan.FromSeconds(20));
      return new CardAuthOutcome { Kind = CardAuthKind.Authorized, IntentId = "intent_" + request.ChargeId };
    }
    public Task<bool> Void(Guid id, string intent)
    { this.Voided.Add(id); this.VoidIntents.Add(intent); return Task.FromResult(true); }
    public Task<CaptureOutcome> Capture(CardCharge c) => this.other.Capture(c);
    public Task<RefundOutcome> Refund(CardRefund r) => this.other.Refund(r);
    public Task<RefundOutcome> GetRefund(string id) => this.other.GetRefund(id);
    public Task<decimal?> RefundedSoFar(string id) => this.other.RefundedSoFar(id);
    public Task<IReadOnlyList<ProviderRefund>?> RefundsOf(string id) => this.other.RefundsOf(id);
    public Task<Result<GatewayIntent?>> Inspect(string id) => this.other.Inspect(id);
    public Task<Result<GatewayIntent?>> FindByOrder(string id) => this.other.FindByOrder(id);
    public Task<bool> SettleOrder(CardCharge c, string user) => this.other.SettleOrder(c, user);
  }

  [Fact]
  public async Task PartyPinIsRecheckedAfterAuthorizationAndLostRaceIsVoided()
  {
    if (Conn == null) return;
    await using var setup = NewDb();
    await GuardOn(setup);
    var a = await Seed(setup);
    var b = await Seed(setup, date: a.Date);
    var party = new BookingPartyData
    { Id = Guid.NewGuid(), UserId = a.UserId, CreatedAt = DateTime.UtcNow };
    setup.BookingParties.Add(party);
    a.PartyId = b.PartyId = party.Id;
    b.UserId = a.UserId;
    await setup.SaveChangesAsync();
    var gateway = new RendezvousGateway();
    var results = await Task.WhenAll(Buy(a.Id, Early, gateway), Buy(b.Id, Late, gateway));
    results.Count(x => x.IsSuccess()).Should().Be(1);
    results.Single(x => x.IsFailure()).FailureOrDefault().Should().BeOfType<BookingSubmitException>()
      .Which.Code.Should().Be("party_pinned");
    gateway.Authorized.Should().HaveCount(2);
    gateway.Voided.Should().ContainSingle();
    await using var check = NewDb();
    var charges = await check.CardCharges.Where(x => x.BookingId == a.Id || x.BookingId == b.Id).ToArrayAsync();
    charges.Count(x => x.State == (byte)CardChargeState.Authorized).Should().Be(1);
    charges.Count(x => x.State == (byte)CardChargeState.Voided).Should().Be(1);
    var pin = (await check.BookingParties.SingleAsync(x => x.Id == party.Id)).PinnedTime;
    pin.Should().Be(results.Single(x => x.IsSuccess()).Get()!.Record.Time);
  }

  [Fact]
  public async Task TwoTimesRaceForOneCardBookingTwoHundredRuns()
  {
    if (Conn == null) return;
    await using var setup = NewDb();
    await GuardOn(setup);
    for (var run = 0; run < 200; run++)
    {
      var b = await Seed(setup);
      var gateway = new RendezvousGateway(1);
      var results = await Task.WhenAll(Buy(b.Id, Early, gateway), Buy(b.Id, Late, gateway));
      results.Count(x => x.IsSuccess()).Should().Be(1, $"run {run}: {string.Join(Environment.NewLine, results.Select(x => x.FailureOrDefault()?.ToString()))}");
      results.Single(x => x.IsFailure()).FailureOrDefault().Should().BeOfType<BookingSubmitException>()
        .Which.Code.Should().Be("booking_not_pending");
      await using var verify = NewDb();
      var stored = await verify.Bookings.SingleAsync(x => x.Id == b.Id);
      stored.Status.Should().Be((byte)BookStatus.Buying);
      stored.BuyAttemptId.Should().NotBeNull();
      gateway.Authorized.Should().ContainSingle().Which.Should().Be(stored.BuyAttemptId.Value);
      gateway.Voided.Should().BeEmpty("the concurrent open-charge guard permits just one gateway authorization");
      new[] { Early, Late }.Should().Contain(stored.Time);
      (await verify.CardCharges.CountAsync(x => x.BookingId == b.Id
        && x.State == (byte)CardChargeState.Authorized)).Should().Be(1);
    }
  }

  [Fact]
  public async Task TwoAccountsSamePassportDifferentTimesSerializeTwoHundredRuns()
  {
    if (Conn == null) return;
    await using var setup = NewDb();
    await GuardOn(setup);
    for (var run = 0; run < 200; run++)
    {
      var passport = "same_" + Guid.NewGuid().ToString("N");
      var a = await Seed(setup, passport);
      var b = await Seed(setup, passport, a.Date);
      var gateway = new RendezvousGateway();
      var results = await Task.WhenAll(Buy(a.Id, Early, gateway), Buy(b.Id, Late, gateway));
      results.Count(x => x.IsSuccess()).Should().Be(1, $"run {run}: {string.Join(Environment.NewLine, results.Select(x => x.FailureOrDefault()?.ToString()))}");
      results.Single(x => x.IsFailure()).FailureOrDefault().Should().BeOfType<BookingSubmitException>()
        .Which.Code.Should().Be("passenger_busy");
      await using var verify = NewDb();
      (await verify.Bookings.CountAsync(x => (x.Id == a.Id || x.Id == b.Id)
        && x.Status == (byte)BookStatus.Buying)).Should().Be(1);
      (await verify.CardCharges.CountAsync(x => (x.BookingId == a.Id || x.BookingId == b.Id)
        && x.State == (byte)CardChargeState.Authorized)).Should().Be(1);
      var loser = await verify.CardCharges.SingleAsync(x => (x.BookingId == a.Id || x.BookingId == b.Id)
        && x.State == (byte)CardChargeState.Voided);
      gateway.Authorized.Should().HaveCount(2, "the rendezvous forces both holds to exist before adoption");
      gateway.Voided.Should().ContainSingle().Which.Should().Be(loser.Id);
      gateway.VoidIntents.Should().ContainSingle().Which.Should().Be(loser.IntentId);
    }
  }

  [Fact]
  public async Task PayingAndRevertNeverBothSucceed()
  {
    if (Conn == null) return;
    await using var setup = NewDb();
    await GuardOn(setup);
    for (var run = 0; run < 200; run++)
    {
      var b = await Seed(setup, status: BookStatus.Buying);
      b.BuyAttemptId = Guid.NewGuid();
      b.LastBuyingAt = DateTime.UtcNow.AddMinutes(-10);
      await setup.SaveChangesAsync();
      var attempt = b.BuyAttemptId.Value;
      async Task<Result<BookingPrincipal?>> Pay()
      {
        await using var db = NewDb();
        return await Service(db).Paying(b.Id, attempt, Guid.NewGuid());
      }
      async Task<Result<BookingPrincipal?>> Revert()
      {
        await using var db = NewDb();
        return await Service(db).Revert(b.Id, false, attempt, true);
      }
      var outcomes = await Task.WhenAll(Pay(), Revert());
      outcomes.Count(x => x.IsSuccess()).Should().Be(1, $"run {run}: {string.Join(Environment.NewLine, outcomes.Select(x => x.FailureOrDefault()?.ToString()))}");
      await using var check = NewDb();
      var row = await check.Bookings.SingleAsync(x => x.Id == b.Id);
      (row.Status == (byte)BookStatus.Pending && row.PayStartedAt != null).Should().BeFalse();
    }
  }

  [Fact]
  public async Task GrantIsSingleUseAndDelayedAbortCannotReopenEndedBooking()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    await GuardOn(db);
    var b = await Seed(db, status: BookStatus.Buying);
    b.BuyAttemptId = Guid.NewGuid();
    await db.SaveChangesAsync();
    var service = Service(db);
    var token = Guid.NewGuid();
    var granted = await service.Paying(b.Id, b.BuyAttemptId.Value, token);
    granted.IsSuccess().Should().BeTrue(granted.FailureOrDefault()?.ToString());
    (await service.Paying(b.Id, b.BuyAttemptId.Value, token)).FailureOrDefault()
      .Should().BeOfType<BookingSubmitException>().Which.Code.Should().Be("already_granted");
    b = await db.Bookings.SingleAsync(x => x.Id == b.Id);
    b.Status = (byte)BookStatus.Refunded;
    await db.SaveChangesAsync();
    (await service.PayNotSent(b.Id, b.BuyAttemptId!.Value, token)).FailureOrDefault()
      .Should().BeOfType<BookingSubmitException>().Which.Code.Should().Be("stale");
    (await db.Bookings.AsNoTracking().SingleAsync(x => x.Id == b.Id)).PayStartedAt.Should().NotBeNull();
  }

  [Fact]
  public async Task ObservedEvidenceCannotCompleteButGrantHolderCanVerify()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    await GuardOn(db);
    var b = await Seed(db, status: BookStatus.Buying);
    b.BuyAttemptId = Guid.NewGuid();
    await db.SaveChangesAsync();
    var token = Guid.NewGuid();
    var service = Service(db);
    var granted = await service.Paying(b.Id, b.BuyAttemptId.Value, token);
    granted.IsSuccess().Should().BeTrue(granted.FailureOrDefault()?.ToString());
    var request = new BookingAttemptEvidenceRequest(Early, "booking_" + b.Id, "ticket_" + b.Id, "verified");
    var seen = await service.RecordAttemptEvidence(b.Id, b.BuyAttemptId.Value, Guid.NewGuid(), request);
    seen.Get().Kind.Should().Be("observed");
    var denied = await Tx().StartReadCommitted(() => Repo(db).CheckFeatureCompletion(
      b.Id, Early, request.BookingNumber, request.TicketNumber, b.BuyAttemptId, null, false));
    denied.FailureOrDefault().Should().BeOfType<BookingSubmitException>().Which.Code.Should().Be("evidence_required");
    var verified = await service.RecordAttemptEvidence(b.Id, b.BuyAttemptId.Value, token, request);
    verified.Get().Kind.Should().Be("verified");
    (await Tx().StartReadCommitted(() => Repo(db).CheckFeatureCompletion(
      b.Id, Early, request.BookingNumber, request.TicketNumber, b.BuyAttemptId, null, false)))
      .IsSuccess().Should().BeTrue();
    (await db.Bookings.AsNoTracking().SingleAsync(x => x.Id == b.Id)).Status.Should().Be((byte)BookStatus.Buying);
    (await service.AttemptEvidence(b.Id, b.BuyAttemptId.Value)).Get().Should().HaveCount(2);
  }
}
