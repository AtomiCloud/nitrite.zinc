using System.Net.Http.Json;
using System.Text.Json;
using App.Modules.Bookings.Data;
using App.Modules.Cards.Data;
using App.Modules.Payments.Airwallex;
using App.Modules.System;
using App.Modules.Timings.Data;
using App.StartUp.Database;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Booking;
using Domain.Card;
using Domain.Timings;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace UnitTest.Cards;

// The whole card path with REAL repositories on Postgres and the REAL Airwallex
// client talking to scripts/fake-airwallex (no mocks in between).
// Opt-in: ZINC_TEST_PG (see CardRepositoryPostgresTests) AND ZINC_TEST_FAKE_AIRWALLEX
// (e.g. http://127.0.0.1:9989, started with FAKE_AIRWALLEX_PORT=9989
// FAKE_AIRWALLEX_SLOW_MS=3000 bun scripts/fake-airwallex/server.ts).
public class CardBuyingEndToEndTests
{
  private static readonly string? Pg = Environment.GetEnvironmentVariable("ZINC_TEST_PG");
  private static readonly string? Fake = Environment.GetEnvironmentVariable("ZINC_TEST_FAKE_AIRWALLEX");
  private static bool Off => Pg == null || Fake == null;

  private sealed class Monitor<T>(T v) : IOptionsMonitor<T>
  {
    public T CurrentValue => v;

    public T Get(string? name) => v;

    public IDisposable? OnChange(Action<T, string?> listener) => null;
  }

  private sealed class OneClient : IHttpClientFactory
  {
    private static readonly HttpClient Shared = new() { BaseAddress = new Uri(Fake! + "/") };

    public HttpClient CreateClient(string name) => Shared;
  }

  private sealed class FakeLogin : IGatewayAuthenticator
  {
    public Task<Result<string>> GetToken() => Task.FromResult("fake-token".ToResult());
  }

  private sealed class NoCdc : IBookingCdcRepository
  {
    public Task<Result<Unit>> Add(string action) => Task.FromResult(new Unit().ToResult());
  }

  private sealed class Mail : ICardNotificationService
  {
    public readonly List<CardDeclinedNotice> Sent = [];

    public Task<Result<Unit>> NotifyCardDeclined(CardDeclinedNotice n)
    {
      this.Sent.Add(n);
      return Task.FromResult(new Unit().ToResult());
    }

    public readonly List<CardRefundNotice> Terminated = [];
    public readonly List<CardRefundNotice> RefundSent = [];

    public Task<Result<Unit>> NotifyCardTerminated(CardRefundNotice n)
    {
      this.Terminated.Add(n);
      return Task.FromResult(new Unit().ToResult());
    }

    public Task<Result<Unit>> NotifyCardRefundSent(CardRefundNotice n)
    {
      this.RefundSent.Add(n);
      return Task.FromResult(new Unit().ToResult());
    }
  }

  private sealed class World
  {
    public required MainDbContext Db;
    public required CardService Cards;
    public required CardBuyer Buyer;
    public required BookingRepository Bookings;
    public required Mail Mail;
    public required CardRepository CardRepo;
    public required string User;
    public required Guid Wallet;
  }

  private static MainDbContext NewDb()
  {
    var p = Pg!.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Split('=', 2))
      .ToDictionary(x => x[0].Trim(), x => x[1].Trim(), StringComparer.OrdinalIgnoreCase);
    return new MainDbContext(
      new Monitor<Dictionary<string, DatabaseOption>>(
        new Dictionary<string, DatabaseOption>
        {
          [MainDbContext.Key] = new()
          {
            Host = p["Host"], Port = int.Parse(p["Port"]), Database = p["Database"],
            User = p["Username"], Password = p["Password"],
          },
        }
      ),
      NullLoggerFactory.Instance
    );
  }

  private static async Task<World> NewWorld(Func<CardSettings, CardSettings>? tweak = null)
  {
    var db = NewDb();
    await PgMigrate.Once(db);
    var user = "u_" + Guid.NewGuid().ToString("N");
    db.Users.Add(new App.Modules.Users.Data.UserData { Id = user, Username = user, Email = user + "@example.com" });
    var wallet = new App.Modules.Wallets.Data.WalletData { Id = Guid.NewGuid(), UserId = user };
    db.Wallets.Add(wallet);
    await db.SaveChangesAsync();

    var client = new AirWallexClient(new OneClient(), new FakeLogin(), NullLogger<AirWallexClient>.Instance);
    var clock = TimeProvider.System;
    var settings = new CardSettings { EmailTokenKey = "e2e-email-token-key-123456", AuthTimeoutSeconds = 10 };
    settings = tweak?.Invoke(settings) ?? settings;
    var cardRepo = new CardRepository(db, clock, NullLogger<CardRepository>.Instance);
    var cards = new CardService(
      cardRepo,
      new AirwallexCardGateway(client),
      new CardTokenSigner(settings, clock),
      settings,
      clock,
      NullLogger<CardService>.Instance
    );
    var bookings = new BookingRepository(db, NullLogger<BookingRepository>.Instance, new NoCdc());
    var mail = new Mail();
    var buyer = new CardBuyer(
      bookings,
      new TransactionManager(NullLogger<TransactionManager>.Instance),
      cardRepo,
      new CardChargeRepository(db, clock, NullLogger<CardChargeRepository>.Instance),
      new AirwallexCardPaymentGateway(
        client,
        new Monitor<BrandOptions>(new BrandOptions { SiteUrl = "https://site.test" }),
        NullLogger<AirwallexCardPaymentGateway>.Instance
      ),
      mail,
      cards,
      settings,
      clock,
      NullLogger<CardBuyer>.Instance
    );
    return new World
    {
      Db = db, Cards = cards, Buyer = buyer, Bookings = bookings, Mail = mail,
      CardRepo = cardRepo, User = user, Wallet = wallet.Id,
    };
  }

  // save a card through the real flow: setup -> the fake stands in for the browser's 3DS -> complete
  private static async Task<SavedCard> SaveCard(World w, string last4)
  {
    var started = await w.Cards.Setup(w.User);
    started.IsSuccess().Should().BeTrue(started.FailureOrDefault()?.ToString());
    var setup = started.SuccessOrDefault()!;
    using var http = new HttpClient();
    // the hosted page: the customer confirms zinc's amount-0 setup intent, which creates the consent (it inherits setup_ref)
    var res = await http.PostAsJsonAsync(Fake + "/_fake/cards", new { customerId = setup.CustomerId, last4, intentId = setup.IntentId });
    res.EnsureSuccessStatusCode();
    return (await w.Cards.Complete(w.User, setup.SetupId)).SuccessOrDefault()!;
  }

  private static async Task<Guid> NewBooking(World w, DateOnly date, DateTime created)
  {
    var tx = new App.Modules.Transactions.Data.TransactionData
    {
      Id = Guid.NewGuid(), CreatedAt = DateTime.UtcNow, Name = "t", Description = "t",
      TransactionType = 16, Amount = 26.4m, From = "a", To = "b", WalletId = w.Wallet,
    };
    w.Db.Transactions.Add(tx);
    var b = new BookingData
    {
      Id = Guid.NewGuid(), CreatedAt = created, Status = 0, PaymentMethod = 1, Date = date,
      Time = new TimeOnly(8, 0), Direction = TrainDirection.WToJ.ToData(),
      Passenger = new BookingPassengerData
      {
        FullName = "Pax", Gender = 0, PassportExpiry = new DateOnly(2050, 1, 1),
        PassportNumber = "P" + Guid.NewGuid().ToString("N")[..8],
      },
      UserId = w.User, TransactionId = tx.Id,
    };
    w.Db.Bookings.Add(b);
    await w.Db.SaveChangesAsync();
    return b.Id;
  }

  private static DateOnly Slot() => new DateOnly(2100, 1, 1).AddDays(Random.Shared.Next(0, 2_500_000));

  private static async Task<Guid?> Next(DateOnly date)
  {
    await using var db = NewDb();
    var r = await new BookingRepository(db, NullLogger<BookingRepository>.Instance, new NoCdc())
      .Reserve(TrainDirection.WToJ, date, new TimeOnly(8, 0));
    return r.SuccessOrDefault()?.Id;
  }

  [Fact]
  public async Task ReserveSkipsBookingsAlreadyOfferedForThisSeat()
  {
    // Arrange
    if (Off)
      return;
    var a = await NewWorld();
    await SaveCard(a, "4242");
    var date = Slot();
    var first = await NewBooking(a, date, DateTime.UtcNow.AddMinutes(-10));
    var second = await NewBooking(a, date, DateTime.UtcNow.AddMinutes(-9));
    await using var db = NewDb();
    var repo = new BookingRepository(db, NullLogger<BookingRepository>.Instance, new NoCdc());

    // Act & Assert
    (await repo.Reserve(TrainDirection.WToJ, date, new TimeOnly(8, 0), [first])).SuccessOrDefault()!.Id.Should().Be(second);
    (await repo.Reserve(TrainDirection.WToJ, date, new TimeOnly(8, 0), [first, second])).SuccessOrDefault().Should().BeNull();
    (await repo.Reserve(TrainDirection.WToJ, date, new TimeOnly(8, 0), [])).SuccessOrDefault()!.Id.Should().Be(first);
  }

  // The HOSTED page flow against the fake gateway: zinc's amount-0 intent carries setup_ref and forces 3DS, the customer
  // confirms it on the gateway's page (the fake), and zinc activates the consent THAT intent created.
  [Fact]
  public async Task AHostedSetupActivatesTheConsentOfItsOwnIntentWithItsThreeDsOutcome()
  {
    if (Off)
      return;
    var w = await NewWorld();
    var card = await SaveCard(w, "4242");
    card.Status.Should().Be(SavedCardStatus.Active);
    card.ThreeDsResult.Should().Be("Y");
    card.Last4.Should().Be("4242");
    // and the gateway really saw an amount-0 intent with the setup ref and forced 3DS
    using var http = new HttpClient();
    var log = await http.GetStringAsync(Fake + "/_fake/log");
    log.Should().Contain("three_ds_action").And.Contain("FORCE_3DS").And.Contain("card_setup");
    // completing again is a no-change report of the same card
    (await w.Cards.Complete(w.User, (await w.CardRepo.GetCurrent(w.User)).SuccessOrDefault()!.Id)).SuccessOrDefault()!.Id.Should().Be(card.Id);
  }

  [Fact]
  public async Task AHostedSetupWhoseCustomerNeverFinishedIsNotVerifiedYet()
  {
    if (Off)
      return;
    var w = await NewWorld();
    var setup = (await w.Cards.Setup(w.User)).SuccessOrDefault()!;
    var e = (CardOperationException)(await w.Cards.Complete(w.User, setup.SetupId)).FailureOrDefault()!;
    e.Kind.Should().Be(CardFailureKind.Conflict);
    e.Code.Should().Be(CardCodes.NotVerified);
    (await w.CardRepo.GetCurrent(w.User)).SuccessOrDefault().Should().BeNull();
  }

  [Fact]
  public async Task AHostedSetupWhereThreeDsNeverRanIsRefusedWhileThreeDsIsRequired()
  {
    if (Off)
      return;
    var w = await NewWorld();
    var setup = (await w.Cards.Setup(w.User)).SuccessOrDefault()!;
    using var http = new HttpClient();
    (await http.PostAsJsonAsync(Fake + "/_fake/cards", new { customerId = setup.CustomerId, last4 = "4242", intentId = setup.IntentId, threeDs = "none" })).EnsureSuccessStatusCode();
    var e = (CardOperationException)(await w.Cards.Complete(w.User, setup.SetupId)).FailureOrDefault()!;
    e.Code.Should().Be(CardCodes.NotVerified);
    (await w.CardRepo.GetCurrent(w.User)).SuccessOrDefault().Should().BeNull();
  }

  [Fact]
  public async Task ApprovedCardAuthorisesAndTheBookingBecomesBuying()
  {
    // Arrange
    if (Off)
      return;
    var w = await NewWorld();
    await SaveCard(w, "4242");
    var date = Slot();
    var id = await NewBooking(w, date, DateTime.UtcNow);

    // Act
    var r = await w.Buyer.Buy(id);

    // Assert
    r.IsSuccess().Should().BeTrue();
    r.SuccessOrDefault()!.Status.Status.Should().Be(BookStatus.Buying);
    var charge = await w.Db.CardCharges.AsNoTracking().SingleAsync(x => x.BookingId == id);
    charge.State.Should().Be((byte)CardChargeState.Authorized);
    charge.Amount.Should().Be(26.4m);
    charge.IntentId.Should().NotBeNullOrEmpty();
    // the fake saw an authorise-only confirm
    using var http = new HttpClient();
    var log = await http.GetStringAsync(Fake + "/_fake/log");
    log.Should().Contain($"ssa_{charge.Id:N}");
  }

  [Fact]
  public async Task DeclinedCardHandsTheSeatToTheNextBookingAndIsGivenBackWhenFixed()
  {
    // Arrange
    if (Off)
      return;
    var a = await NewWorld(); // 0002: do_not_honor
    var b = await NewWorld(); // 4242
    await SaveCard(a, "0002");
    await SaveCard(b, "4242");
    var date = Slot();
    var first = await NewBooking(a, date, DateTime.UtcNow.AddMinutes(-10));
    var second = await NewBooking(b, date, DateTime.UtcNow.AddMinutes(-9));
    // Act
    (await Next(date)).Should().Be(first);

    // Arrange
    // tin: reserve -> first; buying -> 402
    // Act
    var declined = await a.Buyer.Buy(first);
    // Assert
    declined.FailureOrDefault().Should().BeOfType<CardOperationException>().Which.Code.Should().Be(CardCodes.CardDeclined);

    // Arrange
    // zinc skips the declined booking: the next reserve is the next booking in the queue
    // Act & Assert
    (await Next(date)).Should().Be(second);
    (await b.Buyer.Buy(second)).IsSuccess().Should().BeTrue();

    // Assert
    // A: card Invalid, charge Declined, still Pending with its place, ONE email with a working button
    var cardA = (await a.Cards.GetCurrent(a.User)).SuccessOrDefault()!;
    cardA.Status.Should().Be(SavedCardStatus.Invalid);
    cardA.InvalidReason.Should().Be("issuer_declined", "the fake delivers the decline as an HTTP 400 issuer_declined");
    (await a.Db.CardCharges.AsNoTracking().SingleAsync(x => x.BookingId == first)).State.Should().Be((byte)CardChargeState.Declined);
    var stored = await a.Bookings.Get(null, first);
    stored.SuccessOrDefault()!.Principal.Status.Status.Should().Be(BookStatus.Pending);
    a.Mail.Sent.Should().ContainSingle();
    var token = a.Mail.Sent[0].ReactivationToken!;

    // Act
    // D3: the email link works with no login, and once
    (await a.Cards.PeekToken(token)).IsSuccess().Should().BeTrue();
    (await a.Cards.Reactivate(null, token)).SuccessOrDefault()!.Status.Should().Be(SavedCardStatus.Active);
    (await a.Cards.Reactivate(null, token)).IsFailure().Should().BeTrue();
    (await Next(date)).Should().Be(first, "the first booking kept its place and is pickable again");
  }

  [Fact]
  public async Task SecondDeclineOnTheSameCardGetsAnEmailWithoutTheButton()
  {
    // Arrange
    if (Off)
      return;
    var a = await NewWorld();
    await SaveCard(a, "0002");
    var id = await NewBooking(a, Slot(), DateTime.UtcNow);

    // Act
    await a.Buyer.Buy(id);
    await a.Cards.Reactivate(a.User, null);
    // let the 6h email window pass for the test by clearing the stamp
    await a.Db.Database.ExecuteSqlRawAsync("UPDATE \"CardCharges\" SET \"DeclineEmailSentAt\" = NOW() - interval '7 hours' WHERE \"UserId\" = {0}", a.User);
    await a.Buyer.Buy(id);

    // Assert
    a.Mail.Sent.Should().HaveCount(2);
    a.Mail.Sent[0].ReactivationToken.Should().NotBeNull();
    a.Mail.Sent[1].ReactivationToken.Should().BeNull("D2: one reactivation per card");
    (await a.Cards.Reactivate(a.User, null)).FailureOrDefault().Should().BeOfType<CardOperationException>().Which.Code.Should().Be(CardCodes.ReactivationLimit);
  }

  [Fact]
  public async Task SoftDeclineIsVoidedAndTreatedAsADecline()
  {
    // Arrange
    if (Off)
      return;
    var a = await NewWorld();
    await SaveCard(a, "3220"); // REQUIRES_CUSTOMER_ACTION
    var id = await NewBooking(a, Slot(), DateTime.UtcNow);

    // Act
    (await a.Buyer.Buy(id)).FailureOrDefault().Should().BeOfType<CardOperationException>().Which.Code.Should().Be(CardCodes.CardDeclined);

    // Assert
    (await a.Db.CardCharges.AsNoTracking().SingleAsync(x => x.BookingId == id)).State.Should().Be((byte)CardChargeState.Declined);
    (await a.Cards.GetCurrent(a.User)).SuccessOrDefault()!.Status.Should().Be(SavedCardStatus.Invalid);
  }

  [Fact]
  public async Task TimeoutLeavesTheChargeUnknownAndTheBookingUnpickable()
  {
    // Arrange
    if (Off)
      return;
    var a = await NewWorld(s => s with { AuthTimeoutSeconds = 1 });
    await SaveCard(a, "0119"); // the fake sleeps on confirm
    var date = Slot();
    var id = await NewBooking(a, date, DateTime.UtcNow);

    // Act
    var e = (await a.Buyer.Buy(id)).FailureOrDefault().Should().BeOfType<CardOperationException>().Subject;

    // Assert
    e.Code.Should().Be(CardCodes.CardAuthUnknown);
    (await a.Db.CardCharges.AsNoTracking().SingleAsync(x => x.BookingId == id)).State.Should().Be((byte)CardChargeState.Unknown);
    (await a.Cards.GetCurrent(a.User)).SuccessOrDefault()!.Status.Should().Be(SavedCardStatus.Active);
    (await Next(date)).Should().BeNull("an Unknown charge keeps the booking out of the queue until reconciled");
  }

  [Fact]
  public async Task DoubleBuyingMakesExactlyOneCharge()
  {
    // Arrange
    if (Off)
      return;
    var a = await NewWorld();
    await SaveCard(a, "4242");
    var id = await NewBooking(a, Slot(), DateTime.UtcNow);

    // Act
    var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(async _ =>
    {
      var w = await NewWorldSharing();
      return await w.Buy(id);
    }));

    // Assert
    results.Count(r => r.IsSuccess()).Should().Be(1);
    (await a.Db.CardCharges.AsNoTracking().CountAsync(x => x.BookingId == id)).Should().Be(1);
  }

  // a fresh buyer (own DbContext) over the same user, like parallel tin workers
  private sealed class Shared(CardBuyer buyer)
  {
    public Task<Result<BookingPrincipal?>> Buy(Guid id) => buyer.Buy(id);
  }

  private static async Task<Shared> NewWorldSharing()
  {
    var db = NewDb();
    var client = new AirWallexClient(new OneClient(), new FakeLogin(), NullLogger<AirWallexClient>.Instance);
    var clock = TimeProvider.System;
    var settings = new CardSettings { EmailTokenKey = "e2e-email-token-key-123456" };
    var cardRepo = new CardRepository(db, clock, NullLogger<CardRepository>.Instance);
    var cards = new CardService(cardRepo, new AirwallexCardGateway(client), new CardTokenSigner(settings, clock), settings, clock, NullLogger<CardService>.Instance);
    var buyer = new CardBuyer(
      new BookingRepository(db, NullLogger<BookingRepository>.Instance, new NoCdc()),
      new TransactionManager(NullLogger<TransactionManager>.Instance),
      cardRepo,
      new CardChargeRepository(db, clock, NullLogger<CardChargeRepository>.Instance),
      new AirwallexCardPaymentGateway(client, new Monitor<BrandOptions>(new BrandOptions { SiteUrl = "https://site.test" }), NullLogger<AirwallexCardPaymentGateway>.Instance),
      new Mail(), cards, settings, clock, NullLogger<CardBuyer>.Instance);
    await Task.CompletedTask;
    return new Shared(buyer);
  }
}
