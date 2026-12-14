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

// Capture and void with REAL repositories on Postgres and the REAL Airwallex client against
// scripts/fake-airwallex. Opt-in: ZINC_TEST_PG and ZINC_TEST_FAKE_AIRWALLEX.
public class CardCaptureEndToEndTests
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

  private sealed class NoMail : ICardNotificationService
  {
    public Task<Result<Unit>> NotifyCardDeclined(CardDeclinedNotice n) => Task.FromResult(new Unit().ToResult());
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
            Host = p["Host"],
            Port = int.Parse(p["Port"]),
            Database = p["Database"],
            User = p["Username"],
            Password = p["Password"],
          },
        }
      ),
      NullLoggerFactory.Instance
    );
  }

  private sealed record World(MainDbContext Db, CardSettlement Settle, CardBuyer Buyer, CardService Cards, string User, Guid Wallet);

  private static CardSettlement Settlement(MainDbContext db, AirWallexClient client) =>
    new(
      new CardChargeRepository(db, TimeProvider.System, NullLogger<CardChargeRepository>.Instance),
      new BookingRepository(db, NullLogger<BookingRepository>.Instance, new NoCdc()),
      new AirwallexCardPaymentGateway(client, new Monitor<BrandOptions>(new BrandOptions { SiteUrl = "https://site.test" }), NullLogger<AirwallexCardPaymentGateway>.Instance),
      NullLogger<CardSettlement>.Instance
    );

  private static async Task<World> NewWorld(string last4)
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
    var cardRepo = new CardRepository(db, clock, NullLogger<CardRepository>.Instance);
    var cards = new CardService(cardRepo, new AirwallexCardGateway(client), new CardTokenSigner(settings, clock), settings, clock, NullLogger<CardService>.Instance);
    var buyer = new CardBuyer(
      new BookingRepository(db, NullLogger<BookingRepository>.Instance, new NoCdc()),
      new TransactionManager(NullLogger<TransactionManager>.Instance),
      cardRepo,
      new CardChargeRepository(db, clock, NullLogger<CardChargeRepository>.Instance),
      new AirwallexCardPaymentGateway(client, new Monitor<BrandOptions>(new BrandOptions { SiteUrl = "https://site.test" }), NullLogger<AirwallexCardPaymentGateway>.Instance),
      new NoMail(), cards, settings, clock, NullLogger<CardBuyer>.Instance);

    var setup = (await cards.Setup(user)).SuccessOrDefault()!;
    using var http = new HttpClient();
    var res = await http.PostAsJsonAsync(Fake + "/_fake/cards", new { customerId = setup.CustomerId, last4, metadata = new { setup_ref = setup.SetupRef } });
    res.EnsureSuccessStatusCode();
    var consent = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!;
    (await cards.Complete(user, setup.SetupId, consent)).IsSuccess().Should().BeTrue();
    return new World(db, Settlement(db, client), buyer, cards, user, wallet.Id);
  }

  // a Pending card booking that the buyer takes to Buying (charge Authorized)
  private static async Task<Guid> Buying(World w)
  {
    var tx = new App.Modules.Transactions.Data.TransactionData
    {
      Id = Guid.NewGuid(),
      CreatedAt = DateTime.UtcNow,
      Name = "t",
      Description = "t",
      TransactionType = 16,
      Amount = 26.4m,
      From = "a",
      To = "b",
      WalletId = w.Wallet,
    };
    w.Db.Transactions.Add(tx);
    var b = new BookingData
    {
      Id = Guid.NewGuid(),
      CreatedAt = DateTime.UtcNow,
      Status = 0,
      PaymentMethod = 1,
      Date = new DateOnly(2100, 1, 1).AddDays(Random.Shared.Next(0, 2_500_000)),
      Time = new TimeOnly(8, 0),
      Direction = TrainDirection.WToJ.ToData(),
      Passenger = new BookingPassengerData
      {
        FullName = "Pax",
        Gender = 0,
        PassportExpiry = new DateOnly(2050, 1, 1),
        PassportNumber = "P" + Guid.NewGuid().ToString("N")[..8],
      },
      UserId = w.User,
      TransactionId = tx.Id,
    };
    w.Db.Bookings.Add(b);
    await w.Db.SaveChangesAsync();
    (await w.Buyer.Buy(b.Id)).IsSuccess().Should().BeTrue();
    return b.Id;
  }

  private static async Task<CardChargeData> Charge(World w, Guid booking) =>
    await w.Db.CardCharges.AsNoTracking().SingleAsync(x => x.BookingId == booking);

  private static async Task<string> FakeLog()
  {
    using var http = new HttpClient();
    return await http.GetStringAsync(Fake + "/_fake/log");
  }

  private static async Task<CardCharge> Begin(World w, Guid booking)
  {
    // exactly what Complete does: inside the booking transaction
    using var scope = new System.Transactions.TransactionScope(
      System.Transactions.TransactionScopeOption.Required,
      new System.Transactions.TransactionOptions { IsolationLevel = System.Transactions.IsolationLevel.RepeatableRead },
      System.Transactions.TransactionScopeAsyncFlowOption.Enabled
    );
    var c = (await w.Settle.BeginCapture(booking)).SuccessOrDefault()!;
    scope.Complete();
    return c;
  }

  [Fact]
  public async Task Capture_after_complete_ends_Captured_with_the_authorised_amount()
  {
    if (Off)
      return;
    var w = await NewWorld("4242");
    var id = await Buying(w);

    var c = await Begin(w, id);
    (await Charge(w, id)).State.Should().Be((byte)CardChargeState.Capturing);
    await w.Settle.Capture(c);

    var after = await Charge(w, id);
    after.State.Should().Be((byte)CardChargeState.Captured);
    after.CapturedAmount.Should().Be(26.4m);
    (await FakeLog()).Should().Contain($"ssk_{c.Id:N}");
  }

  [Fact]
  public async Task A_capture_the_issuer_refuses_is_CaptureFailed_and_listed_for_the_admin()
  {
    if (Off)
      return;
    var w = await NewWorld("0341");
    var id = await Buying(w);

    await w.Settle.Capture(await Begin(w, id));

    (await Charge(w, id)).State.Should().Be((byte)CardChargeState.CaptureFailed);
    var failed = await new CardChargeRepository(w.Db, TimeProvider.System, NullLogger<CardChargeRepository>.Instance)
      .ListByState(CardChargeState.CaptureFailed, 500);
    failed.SuccessOrDefault()!.Should().Contain(x => x.BookingId == id);
  }

  [Fact]
  public async Task Capturing_the_same_charge_twice_is_idempotent()
  {
    if (Off)
      return;
    var w = await NewWorld("4242");
    var id = await Buying(w);
    var c = await Begin(w, id);

    await w.Settle.Capture(c);
    await w.Settle.Capture(c);

    (await Charge(w, id)).State.Should().Be((byte)CardChargeState.Captured);
  }

  [Fact]
  public async Task Concurrent_BeginCapture_hands_the_charge_to_exactly_one_completer()
  {
    if (Off)
      return;
    var w = await NewWorld("4242");
    var id = await Buying(w);

    var got = await Task.WhenAll(Enumerable.Range(0, 5).Select(async _ =>
    {
      await using var db = NewDb();
      using var scope = new System.Transactions.TransactionScope(
        System.Transactions.TransactionScopeOption.Required,
        new System.Transactions.TransactionOptions { IsolationLevel = System.Transactions.IsolationLevel.RepeatableRead },
        System.Transactions.TransactionScopeAsyncFlowOption.Enabled
      );
      var repo = new CardChargeRepository(db, TimeProvider.System, NullLogger<CardChargeRepository>.Instance);
      var r = (await repo.StartCapture(id)).SuccessOrDefault();
      scope.Complete();
      return r;
    }));

    got.Count(x => x != null).Should().Be(1);
  }

  [Fact]
  public async Task The_worker_finishes_a_Capturing_charge_a_crash_left_behind()
  {
    if (Off)
      return;
    var w = await NewWorld("4242");
    var id = await Buying(w);
    await Begin(w, id); // committed, the process "died" before the gateway call
    await w.Db.Database.ExecuteSqlRawAsync("UPDATE \"CardCharges\" SET \"UpdatedAt\" = NOW() - interval '5 minutes' WHERE \"BookingId\" = {0}", id);

    (await w.Settle.RetryCaptures(DateTime.UtcNow.AddMinutes(-1))).Should().BeGreaterThanOrEqualTo(1);

    (await Charge(w, id)).State.Should().Be((byte)CardChargeState.Captured);
  }

  [Fact]
  public async Task Releasing_the_hold_voids_it_and_a_Capturing_charge_is_never_voided()
  {
    if (Off)
      return;
    var w = await NewWorld("4242");
    var voided = await Buying(w);
    var capturing = await Buying(w);
    await Begin(w, capturing);

    await w.Settle.ReleaseHold(voided);
    await w.Settle.ReleaseHold(capturing);

    var v = await Charge(w, voided);
    v.State.Should().Be((byte)CardChargeState.Voided);
    (await FakeLog()).Should().Contain($"ssv_{v.Id:N}");
    (await Charge(w, capturing)).State.Should().Be((byte)CardChargeState.Capturing);
  }

  [Fact]
  public async Task Admin_void_refuses_a_hold_whose_booking_is_buying()
  {
    if (Off)
      return;
    var w = await NewWorld("4242");
    var id = await Buying(w);
    var c = await Charge(w, id);

    (await w.Settle.AdminVoid(c.Id)).SuccessOrDefault().Should().BeFalse();

    (await Charge(w, id)).State.Should().Be((byte)CardChargeState.Authorized);
  }
}
