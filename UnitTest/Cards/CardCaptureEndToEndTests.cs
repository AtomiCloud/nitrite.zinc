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

    public Task<Result<Unit>> NotifyCardTerminated(CardRefundNotice n) => Task.FromResult(new Unit().ToResult());

    public Task<Result<Unit>> NotifyCardRefundSent(CardRefundNotice n) => Task.FromResult(new Unit().ToResult());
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

  private sealed class FakeStore : IBookingStorage
  {
    public Task<Result<Unit>> Remove(string key) => Task.FromResult((Result<Unit>)new Unit());

    public Task<Result<string>> Save(Stream stream) => Task.FromResult((Result<string>)"file-id");

    public Task<Result<string>> Get(string key) => Task.FromResult((Result<string>)"file-url");

    public Task<Result<bool>> Exists(string key) => Task.FromResult((Result<bool>)true);
  }

  private sealed class Notified : IBookingNotificationService
  {
    public int Completed;

    private static Task<Result<Unit>> Ok() => Task.FromResult(new Unit().ToResult());

    public Task<Result<Unit>> NotifyBookingCompleted(Booking booking)
    {
      Interlocked.Increment(ref this.Completed);
      return Ok();
    }

    public Task<Result<Unit>> NotifyBookingCancelled(Booking booking) => Ok();

    public Task<Result<Unit>> NotifyBookingTerminated(Booking booking) => Ok();

    public Task<Result<Unit>> NotifyBookingRefunded(Booking booking) => Ok();

    public Task<Result<Unit>> NotifyBookingDuplicate(Booking booking) => Ok();

    public Task<Result<Unit>> NotifyBookingManualIntervention(Booking booking) => Ok();
  }

  private sealed record World(
    MainDbContext Db,
    CardSettlement Settle,
    CardBuyer Buyer,
    CardService Cards,
    BookingService Svc,
    Notified Mail,
    string User,
    Guid Wallet
  );

  private static CardSettlement Settlement(MainDbContext db, AirWallexClient client)
  {
    var clock = TimeProvider.System;
    var charges = new CardChargeRepository(db, clock, NullLogger<CardChargeRepository>.Instance);
    var gateway = new AirwallexCardPaymentGateway(client, new Monitor<BrandOptions>(new BrandOptions { SiteUrl = "https://site.test" }), NullLogger<AirwallexCardPaymentGateway>.Instance);
    var reconciler = new CardChargeReconciler(charges, gateway, new CardRepository(db, clock, NullLogger<CardRepository>.Instance), NullLogger<CardChargeReconciler>.Instance);
    return new CardSettlement(charges, gateway, reconciler, NullLogger<CardSettlement>.Instance);
  }

  // a REAL BookingService (real repositories, real transaction manager) over its own DbContext, like one tin worker
  private static BookingService NewService(MainDbContext db, ICardSettlement settle, Notified mail) =>
    new(
      new BookingRepository(db, NullLogger<BookingRepository>.Instance, new NoCdc()),
      new FakeStore(),
      null!,
      null!,
      new TransactionManager(NullLogger<TransactionManager>.Instance),
      null!,
      null!,
      null!,
      new NoCdc(),
      mail,
      null!,
      null!,
      null!,
      NullLogger<BookingService>.Instance,
      settlement: settle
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
    var settle = Settlement(db, client);
    var mail = new Notified();
    return new World(db, settle, buyer, cards, NewService(db, settle, mail), mail, user, wallet.Id);
  }

  // a Pending card booking that the buyer takes to Buying (charge Authorized)
  private static async Task<Guid> Buying(World w, string? line = null)
  {
    var id = await Pending(w, line);
    (await w.Buyer.Buy(id)).IsSuccess().Should().BeTrue();
    return id;
  }

  // a Pending card booking nobody has authorised yet (no charge)
  private static async Task<Guid> Pending(World w, string? line = null)
  {
    var tx = new App.Modules.Transactions.Data.TransactionData
    {
      Id = Guid.NewGuid(), CreatedAt = DateTime.UtcNow, Name = "t", Description = "t",
      TransactionType = 16, Amount = 26.4m, From = "a", To = "b", WalletId = w.Wallet,
    };
    w.Db.Transactions.Add(tx);
    var b = new BookingData
    {
      Id = Guid.NewGuid(), CreatedAt = DateTime.UtcNow, Status = 0, PaymentMethod = 1,
      Date = new DateOnly(2100, 1, 1).AddDays(Random.Shared.Next(0, 2_500_000)),
      Time = new TimeOnly(8, 0), Direction = TrainDirection.WToJ.ToData(),
      Passenger = new BookingPassengerData
      {
        FullName = "Pax", Gender = 0, PassportExpiry = new DateOnly(2050, 1, 1),
        PassportNumber = "P" + Guid.NewGuid().ToString("N")[..8],
      },
      UserId = w.User, TransactionId = tx.Id,
    };
    if (line != null)
      b.PriceBreakdown = new BookingPriceBreakdownData
      {
        BaseCost = 26.4m,
        Final = 26.4m,
        Lines = [new BookingPriceLineData { Kind = "policy", Name = line, Delta = 1m }],
      };
    w.Db.Bookings.Add(b);
    await w.Db.SaveChangesAsync();
    return b.Id;
  }

  private static async Task<CardChargeData> Charge(World w, Guid booking) =>
    await w.Db.CardCharges.AsNoTracking().OrderByDescending(x => x.CreatedAt).FirstAsync(x => x.BookingId == booking);

  private static async Task<byte> BookingStatus(World w, Guid booking) =>
    await w.Db.Bookings.AsNoTracking().Where(x => x.Id == booking).Select(x => x.Status).SingleAsync();

  private static async Task<string> FakeLog()
  {
    using var http = new HttpClient();
    return await http.GetStringAsync(Fake + "/_fake/log");
  }

  // names the booking's live attempt when the caller does not (a completion without one is its own test)
  private static async Task<Result<BookingPrincipal?>> Complete(BookingService svc, Guid id, Guid? attempt = null, bool required = false)
  {
    if (attempt == null && !required)
    {
      using var db = NewDb();
      var live = await db.CardCharges.AsNoTracking().Where(x => x.BookingId == id && (x.State == 0 || x.State == 1 || x.State == 3 || x.State == 5 || x.State == 9)).Select(x => (Guid?)x.Id).FirstOrDefaultAsync();
      attempt = live;
    }
    return await svc.Complete(id, "BN" + id.ToString("N")[..6], "TN", new MemoryStream(), null, attempt, required);
  }

  private static Task<Result<BookingPrincipal?>> CompleteUnnamed(BookingService svc, Guid id) =>
    svc.Complete(id, "BN" + id.ToString("N")[..6], "TN", new MemoryStream(), null, null, false);

  [Fact]
  public async Task Completing_through_BookingService_captures_the_exact_charge_and_notifies_without_touching_the_wallet()
  {
    // Arrange
    if (Off)
      return;
    var w = await NewWorld("4242");
    var id = await Buying(w);
    var before = await Charge(w, id);

    // Act
    var r = await Complete(w.Svc, id);

    // Assert
    r.IsSuccess().Should().BeTrue(r.FailureOrDefault()?.ToString());
    (await BookingStatus(w, id)).Should().Be((byte)BookStatus.Completed);
    var after = await Charge(w, id);
    after.State.Should().Be((byte)CardChargeState.Captured);
    after.CapturedAmount.Should().Be(26.4m);
    w.Mail.Completed.Should().Be(1, "the customer is told their ticket is delivered");
    (await FakeLog()).Should().Contain($"ssk_{before.Id:N}");
    (await w.Db.Transactions.CountAsync(x => x.WalletId == w.Wallet)).Should().Be(1, "no ledger row was written for a card booking");
  }

  [Fact]
  public async Task A_capture_the_issuer_refuses_still_delivers_the_ticket_lists_CaptureFailed_and_releases_the_hold_on_its_own_track()
  {
    // Arrange
    if (Off)
      return;
    var w = await NewWorld("0341");
    var id = await Buying(w);
    var before = await Charge(w, id);

    // Act
    var r = await Complete(w.Svc, id);

    // Assert
    r.IsSuccess().Should().BeTrue("D4: the ticket is delivered");
    (await BookingStatus(w, id)).Should().Be((byte)BookStatus.Completed);
    w.Mail.Completed.Should().Be(1);
    var failed = await Charge(w, id);
    failed.State.Should().Be((byte)CardChargeState.CaptureFailed);
    (await w.Settle.RetryReleases(DateTime.UtcNow.AddMinutes(1))).Should().BeGreaterThanOrEqualTo(0);
    var released = await Charge(w, id);
    released.State.Should().Be((byte)CardChargeState.CaptureFailed, "still on the collection worklist");
    released.ReleasePending.Should().BeFalse("the open hold was released and recorded");
    (await FakeLog()).Should().Contain($"ssv_{before.Id:N}");
    // the admin can write it off only once the hold is released
    (await w.Settle.AdminResolve(failed.Id)).SuccessOrDefault().Should().BeTrue();
    (await Charge(w, id)).State.Should().Be((byte)CardChargeState.Voided);
  }

  [Fact]
  public async Task A_capture_on_an_intent_that_was_cancelled_is_CaptureFailed_with_nothing_to_release()
  {
    // Arrange
    if (Off)
      return;
    var w = await NewWorld("4242");
    var id = await Buying(w);
    var c = await Charge(w, id);
    using (var http = new HttpClient())
      (await http.PostAsJsonAsync(Fake + $"/api/v1/pa/payment_intents/{c.IntentId}/cancel", new { request_id = "manual_" + c.Id.ToString("N") })).EnsureSuccessStatusCode();

    // Act
    (await Complete(w.Svc, id)).IsSuccess().Should().BeTrue();

    // Assert
    var after = await Charge(w, id);
    after.State.Should().Be((byte)CardChargeState.CaptureFailed);
    after.ReleasePending.Should().BeFalse("a cancelled intent holds nothing");
    after.DeclineCode.Should().Be("intent_cancelled");
  }

  [Fact]
  public async Task Capturing_the_same_charge_twice_is_idempotent_and_the_worker_finishes_a_crash_left_claim()
  {
    // Arrange
    if (Off)
      return;
    var w = await NewWorld("4242");
    var id = await Buying(w);
    CardCharge claimed;
    {
      // the completer committed (booking Completed + charge Capturing) and the process died before the gateway call
      using var scope = new System.Transactions.TransactionScope(
        System.Transactions.TransactionScopeOption.Required,
        new System.Transactions.TransactionOptions { IsolationLevel = System.Transactions.IsolationLevel.RepeatableRead },
        System.Transactions.TransactionScopeAsyncFlowOption.Enabled
      );
      claimed = (await w.Settle.BeginCompletion(id, null)).SuccessOrDefault()!.Capture!;
      scope.Complete();
    }
    await w.Db.Database.ExecuteSqlRawAsync("UPDATE \"CardCharges\" SET \"UpdatedAt\" = NOW() - interval '5 minutes' WHERE \"Id\" = {0}", claimed.Id);

    // Act
    (await w.Settle.RetryCaptures(DateTime.UtcNow.AddMinutes(-1))).Should().BeGreaterThanOrEqualTo(1);
    await w.Settle.Capture(claimed);

    // Assert
    (await Charge(w, id)).State.Should().Be((byte)CardChargeState.Captured);
  }

  [Fact]
  public async Task A_Complete_that_fails_after_the_claim_rolls_the_claim_back_and_captures_nothing()
  {
    // Arrange
    if (Off)
      return;
    var w = await NewWorld("4242");
    var id = await Buying(w);
    var c = await Charge(w, id);
    var trg = "t_" + Guid.NewGuid().ToString("N")[..10];
    await w.Db.Database.ExecuteSqlRawAsync($"CREATE FUNCTION {trg}() RETURNS trigger AS $$ BEGIN IF NEW.\"Id\" = '{id}' AND NEW.\"Status\" = {(byte)BookStatus.Completed} THEN RAISE EXCEPTION 'injected failure'; END IF; RETURN NEW; END; $$ LANGUAGE plpgsql");
    await w.Db.Database.ExecuteSqlRawAsync($"CREATE TRIGGER {trg} BEFORE UPDATE ON \"Bookings\" FOR EACH ROW EXECUTE FUNCTION {trg}()");
    try
    {
      // Act
      var r = await Complete(w.Svc, id, c.Id);

      // Assert
      r.IsFailure().Should().BeTrue("the booking write failed after the claim");
      (await Charge(w, id)).State.Should().Be((byte)CardChargeState.Authorized, "the claim rolled back with the booking transaction");
      (await BookingStatus(w, id)).Should().Be((byte)BookStatus.Buying);
      (await FakeLog()).Should().NotContain($"ssk_{c.Id:N}");
      w.Mail.Completed.Should().Be(0);
    }
    finally
    {
      await w.Db.Database.ExecuteSqlRawAsync($"DROP TRIGGER {trg} ON \"Bookings\"");
      await w.Db.Database.ExecuteSqlRawAsync($"DROP FUNCTION {trg}()");
    }
  }

  [Fact]
  public async Task A_claim_in_a_transaction_that_rolls_back_leaves_the_charge_Authorized()
  {
    // Arrange
    if (Off)
      return;
    var w = await NewWorld("4242");
    var id = await Buying(w);
    // Act
    {
      using var scope = new System.Transactions.TransactionScope(
        System.Transactions.TransactionScopeOption.Required,
        new System.Transactions.TransactionOptions { IsolationLevel = System.Transactions.IsolationLevel.RepeatableRead },
        System.Transactions.TransactionScopeAsyncFlowOption.Enabled
      );
      (await w.Settle.BeginCompletion(id, null)).SuccessOrDefault()!.Capture.Should().NotBeNull();
      // no scope.Complete(): the booking transaction failed
    }
    // Assert
    (await Charge(w, id)).State.Should().Be((byte)CardChargeState.Authorized);
  }

  [Fact]
  public async Task Concurrent_complete_and_revert_never_both_win_the_same_authorisation()
  {
    // Arrange
    if (Off)
      return;
    for (var round = 0; round < 6; round++)
    {
      var w = await NewWorld("4242");
      var id = await Buying(w);
      var c = await Charge(w, id);
      var other = NewDb();
      var svc2 = NewService(other, Settlement(other, new AirWallexClient(new OneClient(), new FakeLogin(), NullLogger<AirWallexClient>.Instance)), new Notified());

      // Act
      var done = await Task.WhenAll(
        Task.Run(() => Complete(w.Svc, id)),
        Task.Run(() => svc2.Revert(id, true))
      );
      await w.Settle.RetryVoids(DateTime.UtcNow.AddMinutes(1));

      // Assert
      var completed = done[0].IsSuccess();
      var reverted = done[1].IsSuccess();
      (completed ^ reverted).Should().BeTrue($"exactly one of capture and void claims the authorisation; complete={done[0].FailureOrDefault()} revert={done[1].FailureOrDefault()}");
      var log = await FakeLog();
      var charge = await w.Db.CardCharges.AsNoTracking().SingleAsync(x => x.Id == c.Id);
      if (completed)
      {
        charge.State.Should().Be((byte)CardChargeState.Captured);
        log.Should().NotContain($"ssv_{c.Id:N}");
        (await BookingStatus(w, id)).Should().Be((byte)BookStatus.Completed);
      }
      else
      {
        charge.State.Should().Be((byte)CardChargeState.Voided);
        log.Should().NotContain($"ssk_{c.Id:N}");
        (await BookingStatus(w, id)).Should().Be((byte)BookStatus.Pending);
      }
    }
  }

  [Fact]
  public async Task Reverting_voids_exactly_that_charge_and_a_replacement_attempt_is_never_touched()
  {
    // Arrange
    if (Off)
      return;
    var w = await NewWorld("4242");
    var id = await Buying(w);
    var first = await Charge(w, id);

    // Act
    (await w.Svc.Revert(id, true)).IsSuccess().Should().BeTrue();
    (await Charge(w, id)).State.Should().BeOneOf((byte)CardChargeState.Voiding, (byte)CardChargeState.Voided);
    (await w.Buyer.Buy(id)).IsSuccess().Should().BeTrue("the booking is bought again with a NEW charge");
    var second = await Charge(w, id);
    second.Id.Should().NotBe(first.Id);

    await w.Settle.RetryVoids(DateTime.UtcNow.AddMinutes(1));

    // Assert
    (await w.Db.CardCharges.AsNoTracking().SingleAsync(x => x.Id == first.Id)).State.Should().Be((byte)CardChargeState.Voided);
    (await Charge(w, id)).State.Should().Be((byte)CardChargeState.Authorized, "the replacement attempt keeps its hold");
  }

  [Fact]
  public async Task An_unconfirmed_void_stays_Voiding_and_the_worker_finishes_it_with_the_same_request_id()
  {
    // Arrange
    if (Off)
      return;
    var w = await NewWorld("4242");
    var id = await Buying(w);
    var c = await Charge(w, id);
    // claimed in the exit transaction, process died before the gateway call
    using (var scope = new System.Transactions.TransactionScope(
      System.Transactions.TransactionScopeOption.Required,
      new System.Transactions.TransactionOptions { IsolationLevel = System.Transactions.IsolationLevel.RepeatableRead },
      System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
    {
      (await w.Settle.BeginVoid(id)).SuccessOrDefault().Should().NotBeNull();
      scope.Complete();
    }
    (await Charge(w, id)).State.Should().Be((byte)CardChargeState.Voiding);
    await w.Db.Database.ExecuteSqlRawAsync("UPDATE \"CardCharges\" SET \"UpdatedAt\" = NOW() - interval '5 minutes' WHERE \"Id\" = {0}", c.Id);

    // Act
    (await w.Settle.RetryVoids(DateTime.UtcNow.AddMinutes(-1))).Should().BeGreaterThanOrEqualTo(1);

    // Assert
    (await Charge(w, id)).State.Should().Be((byte)CardChargeState.Voided);
    (await FakeLog()).Should().Contain($"ssv_{c.Id:N}");
  }

  [Fact]
  public async Task Admin_void_refuses_a_hold_whose_booking_is_buying_and_a_capture_claim_blocks_every_void()
  {
    // Arrange
    if (Off)
      return;
    var w = await NewWorld("4242");
    var id = await Buying(w);
    var c = await Charge(w, id);

    // Act
    (await w.Settle.AdminVoid(c.Id)).SuccessOrDefault().Should().BeFalse("the booking is buying");
    (await Complete(w.Svc, id)).IsSuccess().Should().BeTrue();
    (await w.Settle.AdminVoid(c.Id)).SuccessOrDefault().Should().BeFalse("it is captured now");
    // Assert
    (await w.Db.CardCharges.AsNoTracking().SingleAsync(x => x.Id == c.Id)).State.Should().Be((byte)CardChargeState.Captured);
  }

  [Fact]
  public async Task A_charge_webhook_settles_a_Capturing_charge_from_the_provider_truth()
  {
    // Arrange
    if (Off)
      return;
    var w = await NewWorld("4242");
    var id = await Buying(w);
    var c = await Charge(w, id);
    // captured at the gateway, but our worker never recorded it
    using (var scope = new System.Transactions.TransactionScope(
      System.Transactions.TransactionScopeOption.Required,
      new System.Transactions.TransactionOptions { IsolationLevel = System.Transactions.IsolationLevel.RepeatableRead },
      System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
    {
      (await w.Settle.BeginCompletion(id, null)).SuccessOrDefault()!.Capture.Should().NotBeNull();
      scope.Complete();
    }
    using (var http = new HttpClient())
      (await http.PostAsJsonAsync(Fake + $"/api/v1/pa/payment_intents/{c.IntentId}/capture", new { request_id = $"ssk_{c.Id:N}", amount = 26.4m })).EnsureSuccessStatusCode();

    // Act
    await w.Settle.OnChargeEvent($"ssa_{c.Id:N}");
    await w.Settle.OnChargeEvent("ssa_not-a-guid");
    await w.Settle.OnChargeEvent("something-else");

    // Assert
    (await Charge(w, id)).State.Should().Be((byte)CardChargeState.Captured);
  }

  [Fact]
  public async Task Revenue_follows_what_was_captured_and_a_refused_capture_still_counts_the_delivered_ticket()
  {
    // Arrange
    if (Off)
      return;
    var ok = await NewWorld("4242");
    var bad = await NewWorld("0341");
    var okId = await Buying(ok);
    var badId = await Buying(bad);
    // Act
    await Complete(ok.Svc, okId);
    await Complete(bad.Svc, badId);

    var rows = await ok.Db.Database
      .SqlQuery<RevenueRow>($"SELECT \"BookingId\", \"Revenue\", \"Collected\" FROM \"BookingRevenue\" WHERE \"BookingId\" IN ({okId}, {badId})")
      .ToListAsync();

    // Assert
    rows.Single(x => x.BookingId == okId).Collected.Should().Be(26.4m);
    rows.Single(x => x.BookingId == okId).Revenue.Should().Be(26.4m, "a card boost is part of what was captured, never subtracted");
    rows.Single(x => x.BookingId == badId).Collected.Should().Be(0m, "nothing was collected from the refused card");
    (await ok.Db.Bookings.AsNoTracking().CountAsync(x => (x.Id == okId || x.Id == badId) && x.Status == (byte)BookStatus.Completed)).Should().Be(2, "both tickets were delivered");
  }

  public class RevenueRow
  {
    public Guid BookingId { get; set; }
    public decimal Revenue { get; set; }
    public decimal Collected { get; set; }
  }

  [Fact]
  public void The_admin_card_routes_are_OnlyAdmin()
  {
    // Act & Assert
    foreach (var name in new[] { nameof(App.Modules.Cards.API.V1.CardController.Charges), nameof(App.Modules.Cards.API.V1.CardController.VoidCharge), nameof(App.Modules.Cards.API.V1.CardController.ResolveCharge) })
      typeof(App.Modules.Cards.API.V1.CardController).GetMethod(name)!
        .GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), false)
        .Cast<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>().Single().Policy.Should().Be(App.StartUp.Registry.AuthPolicies.OnlyAdmin);
  }

  // ---- review round 2 ----

  [Fact]
  public async Task Buying_returns_the_attempt_id_and_the_robot_route_refuses_a_completion_without_it()
  {
    // Arrange
    if (Off)
      return;
    var w = await NewWorld("4242");
    var id = await Buying(w);
    var c = await Charge(w, id);

    // Act
    (await Complete(w.Svc, id, null, required: true)).FailureOrDefault().Should().BeOfType<Domain.Card.CardOperationException>().Which.Code.Should().Be("attempt_required");
    // Assert
    (await BookingStatus(w, id)).Should().Be((byte)BookStatus.Buying);

    (await Complete(w.Svc, id, c.Id, required: true)).IsSuccess().Should().BeTrue();
    (await Charge(w, id)).State.Should().Be((byte)CardChargeState.Captured);
  }

  [Fact]
  public async Task The_Buying_response_carries_the_attempt_id()
  {
    // Arrange
    if (Off)
      return;
    var w = await NewWorld("4242");
    var id = await Buying(w);
    var first = await Charge(w, id);
    (await w.Svc.Revert(id, true)).IsSuccess().Should().BeTrue();
    await w.Settle.RetryVoids(DateTime.UtcNow.AddMinutes(1));

    // Act
    var again = (await w.Buyer.Buy(id)).SuccessOrDefault()!;

    // Assert
    again.PaymentAttemptId.Should().Be((await Charge(w, id)).Id);
    again.PaymentAttemptId.Should().NotBe(first.Id);
  }

  [Fact]
  public async Task A_late_ticket_for_a_voided_attempt_is_delivered_and_recorded_for_collection_never_silently_unpaid()
  {
    // Arrange
    if (Off)
      return;
    var w = await NewWorld("4242");
    var id = await Buying(w);
    var a = await Charge(w, id);
    (await w.Svc.Revert(id, true)).IsSuccess().Should().BeTrue();
    await w.Settle.RetryVoids(DateTime.UtcNow.AddMinutes(1));

    // Act
    var r = await Complete(w.Svc, id, a.Id, required: true);

    // Assert
    r.IsSuccess().Should().BeTrue("the ticket was really bought at KTMB");
    (await BookingStatus(w, id)).Should().Be((byte)BookStatus.Completed);
    (await w.Db.CardCharges.AsNoTracking().SingleAsync(x => x.Id == a.Id)).State.Should().Be((byte)CardChargeState.Voided, "the voided attempt is never captured");
    var unpaid = await w.Db.CardCharges.AsNoTracking().SingleAsync(x => x.BookingId == id && x.DeclineCode == "late_ticket_unpaid");
    unpaid.State.Should().Be((byte)CardChargeState.CaptureFailed);
    unpaid.Amount.Should().Be(a.Amount);
    (await FakeLog()).Should().NotContain($"ssk_{a.Id:N}");
  }

  [Fact]
  public async Task A_late_ticket_for_an_old_attempt_never_captures_the_replacement_hold_and_releases_it()
  {
    // Arrange
    if (Off)
      return;
    var w = await NewWorld("4242");
    var id = await Buying(w);
    var a = await Charge(w, id);
    (await w.Svc.Revert(id, true)).IsSuccess().Should().BeTrue();
    await w.Settle.RetryVoids(DateTime.UtcNow.AddMinutes(1));
    (await w.Buyer.Buy(id)).IsSuccess().Should().BeTrue();
    var b = await w.Db.CardCharges.AsNoTracking().SingleAsync(x => x.BookingId == id && x.State == (byte)CardChargeState.Authorized);
    b.Id.Should().NotBe(a.Id);

    // Act
    (await Complete(w.Svc, id, a.Id, required: true)).IsSuccess().Should().BeTrue();
    await w.Settle.RetryVoids(DateTime.UtcNow.AddMinutes(1));

    // Assert
    (await FakeLog()).Should().NotContain($"ssk_{b.Id:N}", "attempt B was never bought");
    (await w.Db.CardCharges.AsNoTracking().SingleAsync(x => x.Id == b.Id)).State.Should().Be((byte)CardChargeState.Voided, "nothing will ever capture B");
    (await w.Db.CardCharges.AsNoTracking().CountAsync(x => x.BookingId == id && x.DeclineCode == "late_ticket_unpaid")).Should().Be(1);
  }

  [Fact]
  public async Task A_delayed_authorisation_event_never_voids_a_hold_parked_for_manual_intervention()
  {
    // Arrange
    if (Off)
      return;
    var w = await NewWorld("4242");
    var id = await Buying(w);
    var c = await Charge(w, id);
    await w.Db.Database.ExecuteSqlRawAsync("UPDATE \"Bookings\" SET \"Status\" = {0} WHERE \"Id\" = {1}", (byte)BookStatus.RequireManualIntervention, id);
    // even past the orphan age: the operator has not decided yet
    await w.Db.Database.ExecuteSqlRawAsync("UPDATE \"CardCharges\" SET \"UpdatedAt\" = NOW() - interval '1 hour' WHERE \"Id\" = {0}", c.Id);

    // Act
    await w.Settle.OnChargeEvent($"ssa_{c.Id:N}");
    (await w.Settle.AdminVoid(c.Id)).SuccessOrDefault().Should().BeFalse();
    var rec = new CardChargeReconciler(
      new CardChargeRepository(w.Db, TimeProvider.System, NullLogger<CardChargeRepository>.Instance),
      new AirwallexCardPaymentGateway(new AirWallexClient(new OneClient(), new FakeLogin(), NullLogger<AirWallexClient>.Instance), new Monitor<BrandOptions>(new BrandOptions { SiteUrl = "https://site.test" }), NullLogger<AirwallexCardPaymentGateway>.Instance),
      new CardRepository(w.Db, TimeProvider.System, NullLogger<CardRepository>.Instance),
      NullLogger<CardChargeReconciler>.Instance
    );
    await rec.Run(DateTime.UtcNow.AddMinutes(1));

    // Assert
    (await Charge(w, id)).State.Should().Be((byte)CardChargeState.Authorized);
    // the operator resolves it as bought: the ticket captures the very hold that was kept
    (await Complete(w.Svc, id, c.Id)).IsSuccess().Should().BeTrue();
    (await Charge(w, id)).State.Should().Be((byte)CardChargeState.Captured);
  }

  [Fact]
  public async Task A_fresh_authorisation_event_does_not_void_an_idle_booking_s_hold_before_the_orphan_age()
  {
    // Arrange
    if (Off)
      return;
    var w = await NewWorld("4242");
    var id = await Buying(w);
    var c = await Charge(w, id);
    await w.Db.Database.ExecuteSqlRawAsync("UPDATE \"Bookings\" SET \"Status\" = {0} WHERE \"Id\" = {1}", (byte)BookStatus.Pending, id);

    // Act
    await w.Settle.OnChargeEvent($"ssa_{c.Id:N}");
    // Assert
    (await Charge(w, id)).State.Should().Be((byte)CardChargeState.Authorized, "too young to be an orphan");

    await w.Db.Database.ExecuteSqlRawAsync("UPDATE \"CardCharges\" SET \"UpdatedAt\" = NOW() - interval '1 hour' WHERE \"Id\" = {0}", c.Id);
    await w.Settle.OnChargeEvent($"ssa_{c.Id:N}");
    (await Charge(w, id)).State.Should().BeOneOf((byte)CardChargeState.Voiding, (byte)CardChargeState.Voided);
  }

  // ---- review 3: robot transitions carry the attempt they were decided for ----

  private static readonly RecoveryPolicy OpenPolicy = new()
  {
    MaxRetries = 5,
    MaxWindow = TimeSpan.FromDays(3650),
    MinDepartureLead = TimeSpan.Zero,
  };

  // booking with attempt A voided and a newer attempt B live in Buying
  private static async Task<(Guid id, Guid a, Guid b)> TwoAttempts(World w)
  {
    var id = await Buying(w);
    var a = (await Charge(w, id)).Id;
    (await w.Svc.Revert(id, true)).IsSuccess().Should().BeTrue();
    await w.Settle.RetryVoids(DateTime.UtcNow.AddMinutes(1));
    (await w.Buyer.Buy(id)).IsSuccess().Should().BeTrue();
    var b = (await Charge(w, id)).Id;
    b.Should().NotBe(a);
    return (id, a, b);
  }

  [Fact]
  public async Task A_stale_recovery_item_for_an_old_attempt_cannot_park_the_newer_attempts_booking()
  {
    // Arrange
    if (Off)
      return;
    var w = await NewWorld("4242");
    var (id, a, b) = await TwoAttempts(w);

    // Act
    var stale = await w.Svc.Recovering(id, a, true);
    var missing = await w.Svc.Recovering(id, null, true);

    // Assert
    stale.FailureOrDefault().Should().BeOfType<Domain.Card.CardOperationException>().Which.Code.Should().Be("stale_attempt");
    missing.FailureOrDefault().Should().BeOfType<Domain.Card.CardOperationException>().Which.Code.Should().Be("attempt_required");
    (await BookingStatus(w, id)).Should().Be((byte)BookStatus.Buying);
    (await w.Db.CardCharges.AsNoTracking().SingleAsync(x => x.Id == b)).State.Should().Be((byte)CardChargeState.Authorized);
    (await w.Svc.Recovering(id, b, true)).IsSuccess().Should().BeTrue();
    (await BookingStatus(w, id)).Should().Be((byte)BookStatus.Recovering);
  }

  [Fact]
  public async Task A_stale_recycle_never_voids_the_newer_attempts_live_hold_and_the_current_one_does()
  {
    // Arrange
    if (Off)
      return;
    var w = await NewWorld("4242");
    var (id, a, b) = await TwoAttempts(w);
    (await w.Svc.Recovering(id, b, true)).IsSuccess().Should().BeTrue();

    // Act
    var stale = await w.Svc.RecoverRevert(id, OpenPolicy, a, true);

    // Assert
    stale.FailureOrDefault().Should().BeOfType<Domain.Card.CardOperationException>().Which.Code.Should().Be("stale_attempt");
    (await BookingStatus(w, id)).Should().Be((byte)BookStatus.Recovering);
    (await w.Db.CardCharges.AsNoTracking().SingleAsync(x => x.Id == b)).State.Should().Be((byte)CardChargeState.Authorized);
    (await w.Svc.RecoverRevert(id, OpenPolicy, b, true)).IsSuccess().Should().BeTrue();
    await w.Settle.RetryVoids(DateTime.UtcNow.AddMinutes(1));
    (await w.Db.CardCharges.AsNoTracking().SingleAsync(x => x.Id == b)).State.Should().Be((byte)CardChargeState.Voided);
  }

  [Fact]
  public async Task A_stale_machine_revert_is_refused_and_the_current_attempt_reverts()
  {
    // Arrange
    if (Off)
      return;
    var w = await NewWorld("4242");
    var (id, a, b) = await TwoAttempts(w);

    // Act
    var stale = await w.Svc.Revert(id, true, a, true);
    var noAttempt = await w.Svc.Revert(id, true, null, true);

    // Assert
    stale.FailureOrDefault().Should().BeOfType<Domain.Card.CardOperationException>().Which.Code.Should().Be("stale_attempt");
    noAttempt.FailureOrDefault().Should().BeOfType<Domain.Card.CardOperationException>().Which.Code.Should().Be("attempt_required");
    (await BookingStatus(w, id)).Should().Be((byte)BookStatus.Buying);
    (await w.Db.CardCharges.AsNoTracking().SingleAsync(x => x.Id == b)).State.Should().Be((byte)CardChargeState.Authorized);
    (await w.Svc.Revert(id, true, b, true)).IsSuccess().Should().BeTrue();
    (await BookingStatus(w, id)).Should().Be((byte)BookStatus.Pending);
  }

  [Fact]
  public async Task A_stale_recovery_item_racing_a_new_buy_is_decided_under_the_lock_so_only_one_side_wins()
  {
    // Arrange
    if (Off)
      return;
    var w = await NewWorld("4242");
    var id = await Buying(w);
    var a = (await Charge(w, id)).Id;

    var other = NewDb();
    var svc2 = NewService(other, Settlement(other, new AirWallexClient(new OneClient(), new FakeLogin(), NullLogger<AirWallexClient>.Instance)), new Notified());

    // Act: revert A and (stale) recover A at once; at most one transition wins, never a half state
    var results = await Task.WhenAll(
      Task.Run(() => w.Svc.Revert(id, true, a, true)),
      Task.Run(() => svc2.Recovering(id, a, true))
    );

    // Assert
    results.Count(r => r.IsSuccess()).Should().BeLessThanOrEqualTo(1, "the second sees the first's outcome under the lock or loses the status guard");
    var status = await BookingStatus(w, id);
    status.Should().BeOneOf((byte)BookStatus.Pending, (byte)BookStatus.Recovering);
  }

  [Fact]
  public async Task The_machine_read_exposes_the_current_attempt_and_whether_it_is_unresolved()
  {
    // Arrange
    if (Off)
      return;
    var w = await NewWorld("4242");
    var (id, _, b) = await TwoAttempts(w);

    // Act
    var settled = (await w.Svc.MachineGet(id)).SuccessOrDefault()!;
    await w.Db.Database.ExecuteSqlRawAsync("UPDATE \"CardCharges\" SET \"State\" = {0} WHERE \"Id\" = {1}", (byte)CardChargeState.Unknown, b);
    var unsure = (await w.Svc.MachineGet(id)).SuccessOrDefault()!;

    // Assert
    settled.PaymentAttemptId.Should().Be(b);
    settled.PaymentAttemptUncertain.Should().BeFalse();
    unsure.PaymentAttemptId.Should().Be(b);
    unsure.PaymentAttemptUncertain.Should().BeTrue();
  }

  [Fact]
  public async Task A_stale_manual_intervention_or_duplicate_item_moves_nothing_and_never_voids_the_newer_hold()
  {
    // Arrange
    if (Off)
      return;
    var w = await NewWorld("4242");
    var (id, a, b) = await TwoAttempts(w);

    // Act
    var manual = await w.Svc.ManualIntervention(id, a, true);
    var manualMissing = await w.Svc.ManualIntervention(id, null, true);
    await w.Db.Database.ExecuteSqlRawAsync("UPDATE \"Bookings\" SET \"Status\" = {0} WHERE \"Id\" = {1}", (byte)BookStatus.Recovering, id);
    w.Db.ChangeTracker.Clear();
    var dup = await w.Svc.Duplicate(id, a, true);
    await w.Settle.RetryVoids(DateTime.UtcNow.AddMinutes(1));

    // Assert
    manual.FailureOrDefault().Should().BeOfType<Domain.Card.CardOperationException>().Which.Code.Should().Be("stale_attempt");
    manualMissing.FailureOrDefault().Should().BeOfType<Domain.Card.CardOperationException>().Which.Code.Should().Be("attempt_required");
    dup.FailureOrDefault().Should().BeOfType<Domain.Card.CardOperationException>().Which.Code.Should().Be("stale_attempt");
    (await BookingStatus(w, id)).Should().Be((byte)BookStatus.Recovering, "nothing moved");
    (await w.Db.CardCharges.AsNoTracking().SingleAsync(x => x.Id == b)).State.Should().Be((byte)CardChargeState.Authorized);
    (await w.Svc.ManualIntervention(id, b, true)).IsSuccess().Should().BeTrue();
    (await BookingStatus(w, id)).Should().Be((byte)BookStatus.RequireManualIntervention);
  }

  [Fact]
  public async Task A_stale_recycle_is_a_stale_attempt_even_when_the_recycle_budget_is_spent()
  {
    // Arrange
    if (Off)
      return;
    var w = await NewWorld("4242");
    var (id, a, b) = await TwoAttempts(w);
    (await w.Svc.Recovering(id, b, true)).IsSuccess().Should().BeTrue();
    var spent = OpenPolicy with { MaxRetries = 0 };

    // Act
    var stale = await w.Svc.RecoverRevert(id, spent, a, true);
    var current = await w.Svc.RecoverRevert(id, spent, b, true);

    // Assert
    stale.FailureOrDefault().Should().BeOfType<Domain.Card.CardOperationException>().Which.Code.Should().Be("stale_attempt");
    current.FailureOrDefault().Should().BeOfType<Domain.Exceptions.RecoveryRetriesExhaustedException>("the current attempt still meets the budget rule");
  }

  [Fact]
  public async Task A_hold_that_authorised_after_the_ticket_was_delivered_is_listed_and_voided()
  {
    // Arrange: the replacement attempt authorised, but the booking was completed by the old ticket meanwhile
    if (Off)
      return;
    var w = await NewWorld("4242");
    var id = await Buying(w);
    var ch = await Charge(w, id);
    await w.Db.Database.ExecuteSqlRawAsync("UPDATE \"Bookings\" SET \"Status\" = {0} WHERE \"Id\" = {1}", (byte)BookStatus.Completed, id);
    var repo = new CardChargeRepository(w.Db, TimeProvider.System, NullLogger<CardChargeRepository>.Instance);

    // Act
    var listed = await repo.ListUnresolved(DateTime.UtcNow.AddMinutes(1), 5000);
    var voided = await w.Settle.AdminVoid(ch.Id);

    // Assert
    listed.SuccessOrDefault()!.Select(x => x.Charge.Id).Should().Contain(ch.Id, "the retry and the sweep must see it");
    voided.SuccessOrDefault().Should().BeTrue("an operator can release a stray hold too");
    (await Charge(w, id)).State.Should().Be((byte)CardChargeState.Voided);
  }

  [Fact]
  public async Task Completing_a_card_booking_that_never_had_a_charge_still_lands_on_the_collection_list()
  {
    // Arrange
    if (Off)
      return;
    var w = await NewWorld("4242");
    var id = await Pending(w);

    // Act
    var r = await Complete(w.Svc, id);

    // Assert
    r.IsSuccess().Should().BeTrue("the ticket was delivered");
    var row = await w.Db.CardCharges.AsNoTracking().SingleAsync(x => x.BookingId == id);
    row.State.Should().Be((byte)CardChargeState.CaptureFailed);
    row.DeclineCode.Should().Be("late_ticket_unpaid");
    row.Amount.Should().Be(26.4m);
    row.UserId.Should().Be(w.User);
  }

  [Fact]
  public async Task Price_component_revenue_ignores_a_booking_whose_card_never_paid()
  {
    // Arrange
    if (Off)
      return;
    var ok = await NewWorld("4242");
    var bad = await NewWorld("0341");
    var okLine = "ok_" + Guid.NewGuid().ToString("N")[..8];
    var badLine = "bad_" + Guid.NewGuid().ToString("N")[..8];
    var okId = await Buying(ok, okLine);
    var badId = await Buying(bad, badLine);
    await Complete(ok.Svc, okId);
    await Complete(bad.Svc, badId);
    var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(8));
    var repo = new BookingAnalysisRepository(ok.Db, NullLogger<BookingAnalysisRepository>.Instance);

    // Act
    var a = (await repo.Analyze(new BookingAnalysisQuery { After = today.AddDays(-1), Before = today.AddDays(1) })).SuccessOrDefault()!;

    // Assert
    a.Components.Select(x => x.Name).Should().Contain(okLine);
    a.Components.Select(x => x.Name).Should().NotContain(badLine, "a refused capture earned nothing");
  }

  [Fact]
  public async Task A_manual_intervention_decided_for_another_status_is_a_409_and_parks_nothing()
  {
    // Arrange
    if (Off)
      return;
    var w = await NewWorld("4242");
    var id = await Buying(w);
    var a = (await Charge(w, id)).Id;

    // Act
    var stale = await w.Svc.ManualIntervention(id, a, true, BookStatus.Pending);
    var statusAfterStale = await BookingStatus(w, id);
    await w.Db.Database.ExecuteSqlRawAsync("UPDATE \"Bookings\" SET \"Status\" = {0} WHERE \"Id\" = {1}", (byte)BookStatus.Cancelled, id);
    w.Db.ChangeTracker.Clear();
    var ended = await w.Svc.ManualIntervention(id, a, true, BookStatus.Buying);
    await w.Db.Database.ExecuteSqlRawAsync("UPDATE \"Bookings\" SET \"Status\" = {0} WHERE \"Id\" = {1}", (byte)BookStatus.Buying, id);
    w.Db.ChangeTracker.Clear();
    var ok = await w.Svc.ManualIntervention(id, a, true, BookStatus.Buying);

    // Assert
    stale.FailureOrDefault().Should().BeOfType<Domain.Card.CardOperationException>().Which.Code.Should().Be("stale_status");
    statusAfterStale.Should().Be((byte)BookStatus.Buying, "nothing moved");
    ended.FailureOrDefault().Should().BeOfType<Domain.Card.CardOperationException>().Which.Code.Should().Be("stale_status", "a booking that already ended is a 409 too, not a 400");
    ok.IsSuccess().Should().BeTrue();
    (await BookingStatus(w, id)).Should().Be((byte)BookStatus.RequireManualIntervention);
  }

  [Fact]
  public async Task The_machine_read_says_since_when_the_attempt_is_uncertain_and_that_time_never_restarts()
  {
    // Arrange
    if (Off)
      return;
    var w = await NewWorld("4242");
    var id = await Buying(w);
    var b = await Charge(w, id);

    // Act
    var settled = (await w.Svc.MachineGet(id)).SuccessOrDefault()!;
    await w.Db.Database.ExecuteSqlRawAsync("UPDATE \"CardCharges\" SET \"State\" = {0}, \"UpdatedAt\" = now() WHERE \"Id\" = {1}", (byte)CardChargeState.Unknown, b.Id);
    var first = (await w.Svc.MachineGet(id)).SuccessOrDefault()!;
    await w.Db.Database.ExecuteSqlRawAsync("UPDATE \"CardCharges\" SET \"UpdatedAt\" = now() WHERE \"Id\" = {0}", b.Id);
    var second = (await w.Svc.MachineGet(id)).SuccessOrDefault()!;

    // Assert
    settled.PaymentAttemptUncertainAt.Should().BeNull("a settled attempt is not uncertain");
    first.PaymentAttemptUncertainAt.Should().NotBeNull();
    first.PaymentAttemptUncertainAt!.Value.Kind.Should().Be(DateTimeKind.Utc);
    first.PaymentAttemptUncertainAt!.Value.Should().BeCloseTo(b.CreatedAt, TimeSpan.FromSeconds(1));
    second.PaymentAttemptUncertainAt.Should().Be(first.PaymentAttemptUncertainAt);
  }

  [Fact]
  public async Task An_admin_completion_that_names_no_attempt_never_captures_the_live_hold()
  {
    // Arrange: attempt A voided, attempt B live and authorised; the old ticket arrives with no attempt id
    if (Off)
      return;
    var w = await NewWorld("4242");
    var (id, _, b) = await TwoAttempts(w);

    // Act
    var r = await CompleteUnnamed(w.Svc, id);

    // Assert
    r.FailureOrDefault().Should().BeOfType<Domain.Card.CardOperationException>().Which.Code.Should().Be("attempt_required");
    (await w.Db.CardCharges.AsNoTracking().SingleAsync(x => x.Id == b)).State.Should().Be((byte)CardChargeState.Authorized, "B's authorisation is untouched");
    (await BookingStatus(w, id)).Should().Be((byte)BookStatus.Buying);
  }

  [Fact]
  public async Task An_unnamed_completion_of_a_parked_booking_never_captures_a_hold_it_cannot_prove_is_the_tickets()
  {
    // Arrange: A voided, B authorised and parked, then A's late ticket arrives with no attempt id
    if (Off)
      return;
    var w = await NewWorld("4242");
    var (id, a, b) = await TwoAttempts(w);
    (await w.Svc.ManualIntervention(id, b, true)).IsSuccess().Should().BeTrue();
    w.Db.ChangeTracker.Clear();

    // Act
    var unnamed = await CompleteUnnamed(w.Svc, id);
    var named = await w.Svc.Complete(id, "BN" + id.ToString("N")[..6], "TN", new MemoryStream(), null, b, false);

    // Assert
    unnamed.FailureOrDefault().Should().BeOfType<Domain.Card.CardOperationException>().Which.Code.Should().Be("attempt_required");
    named.IsSuccess().Should().BeTrue("naming the parked attempt is the operator's explicit decision");
    (await w.Db.CardCharges.AsNoTracking().SingleAsync(x => x.Id == b)).State.Should().Be((byte)CardChargeState.Captured);
    (await w.Db.CardCharges.AsNoTracking().SingleAsync(x => x.Id == a)).State.Should().Be((byte)CardChargeState.Voided);
  }

  [Fact]
  public async Task An_unknown_hold_of_a_booking_parked_for_manual_intervention_is_refused_by_the_void_claim()
  {
    // Arrange
    if (Off)
      return;
    var w = await NewWorld("4242");
    var id = await Buying(w);
    var a = await Charge(w, id);
    (await w.Svc.ManualIntervention(id, a.Id, true)).IsSuccess().Should().BeTrue();
    await w.Db.Database.ExecuteSqlRawAsync("UPDATE \"CardCharges\" SET \"State\" = {0} WHERE \"Id\" = {1}", (byte)CardChargeState.Unknown, a.Id);
    w.Db.ChangeTracker.Clear();

    // Act
    var voided = await w.Settle.AdminVoid(a.Id);

    // Assert
    voided.SuccessOrDefault().Should().BeFalse("an operator is deciding this hold");
    (await Charge(w, id)).State.Should().Be((byte)CardChargeState.Unknown);
  }

  [Fact]
  public async Task A_serialisation_failure_while_parking_is_retried_and_decided_on_the_fresh_status()
  {
    // Arrange: the booking is recycled (committed) between the status read and the per-user lock
    if (Off)
      return;
    var w = await NewWorld("4242");
    var id = await Buying(w);
    var a = await Charge(w, id);
    var raced = false;
    var racing = new RacingSettlement(
      w.Settle,
      async () =>
      {
        if (raced)
          return null;
        raced = true;
        // a different connection and transaction: the concurrent recycle is not part of ours
        using var apart = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeOption.Suppress, System.Transactions.TransactionScopeAsyncFlowOption.Enabled);
        using var other = NewDb();
        await other.Database.ExecuteSqlRawAsync("UPDATE \"Bookings\" SET \"Status\" = {0} WHERE \"Id\" = {1}", (byte)BookStatus.Pending, id);
        // what PostgreSQL answers the lock with when a concurrent commit touched the user row after our snapshot
        return new Domain.Card.CardOperationException(Domain.Card.CardFailureKind.Unavailable, Domain.Card.CardCodes.DependencyUnavailable, "retry", new SerializationFailure());
      }
    );
    var svc = NewService(NewDb(), racing, new Notified());

    // Act
    var r = await svc.ManualIntervention(id, a.Id, true, BookStatus.Buying);

    // Assert
    raced.Should().BeTrue();
    var e = r.FailureOrDefault();
    e.Should().BeOfType<Domain.Card.CardOperationException>();
    ((Domain.Card.CardOperationException)e!).Code.Should().Be("stale_status", "not a 503: the retry sees the recycled booking");
  }

  private sealed class SerializationFailure : System.Data.Common.DbException
  {
    public override string? SqlState => "40001";
  }

  private sealed class RacingSettlement(ICardSettlement inner, Func<Task<Exception?>> before) : ICardSettlement
  {
    public async Task<Result<CardCharge?>> CurrentAttempt(Guid bookingId)
    {
      if (await before() is { } failure)
        return failure;
      return await inner.CurrentAttempt(bookingId);
    }

    public Task<Result<CompletionClaim>> BeginCompletion(Guid bookingId, Guid? attemptId) => inner.BeginCompletion(bookingId, attemptId);

    public Task<Result<CardCharge?>> BeginVoid(Guid bookingId) => inner.BeginVoid(bookingId);

    public Task Capture(CardCharge claimed) => inner.Capture(claimed);

    public Task Void(CardCharge claimed) => inner.Void(claimed);

    public Task<int> RetryCaptures(DateTime olderThan, int limit = 50, CancellationToken ct = default) => inner.RetryCaptures(olderThan, limit, ct);

    public Task<int> RetryVoids(DateTime olderThan, int limit = 50, CancellationToken ct = default) => inner.RetryVoids(olderThan, limit, ct);

    public Task<int> RetryReleases(DateTime olderThan, int limit = 50, CancellationToken ct = default) => inner.RetryReleases(olderThan, limit, ct);

    public Task<Result<bool>> AdminVoid(Guid chargeId) => inner.AdminVoid(chargeId);

    public Task<Result<bool>> AdminResolve(Guid chargeId) => inner.AdminResolve(chargeId);

    public Task OnChargeEvent(string requestId) => inner.OnChargeEvent(requestId);
  }

  [Fact]
  public async Task A_capture_that_took_less_than_owed_lists_the_residual_for_collection_in_postgres()
  {
    // Arrange
    if (Off)
      return;
    var w = await NewWorld("4242");
    var id = await Buying(w);
    var a = await Charge(w, id);
    await w.Db.Database.ExecuteSqlRawAsync("UPDATE \"CardCharges\" SET \"State\" = {0} WHERE \"Id\" = {1}", (byte)CardChargeState.Capturing, a.Id);
    w.Db.ChangeTracker.Clear();
    var repo = new CardChargeRepository(w.Db, TimeProvider.System, NullLogger<CardChargeRepository>.Instance);

    // Act
    var done = await repo.MarkCaptured(a.Id, 10m);

    // Assert
    done.SuccessOrDefault().Should().BeTrue();
    var rows = await w.Db.CardCharges.AsNoTracking().Where(x => x.BookingId == id).ToListAsync();
    rows.Single(x => x.Id == a.Id).CapturedAmount.Should().Be(10m);
    var rest = rows.Single(x => x.DeclineCode == "capture_shortfall");
    rest.State.Should().Be((byte)CardChargeState.CaptureFailed);
    rest.Amount.Should().Be(a.Amount - 10m);
  }

  [Fact]
  public async Task A_sweep_that_lost_the_charge_to_the_capture_worker_does_not_touch_its_retry_schedule()
  {
    // Arrange
    if (Off)
      return;
    var w = await NewWorld("4242");
    var id = await Buying(w);
    var a = await Charge(w, id);
    await w.Db.Database.ExecuteSqlRawAsync("UPDATE \"CardCharges\" SET \"State\" = {0} WHERE \"Id\" = {1}", (byte)CardChargeState.Capturing, a.Id);
    w.Db.ChangeTracker.Clear();
    var repo = new CardChargeRepository(w.Db, TimeProvider.System, NullLogger<CardChargeRepository>.Instance);

    // Act: the sweep read it as Authorized
    await repo.Backoff(a.Id, CardChargeState.Authorized);

    // Assert
    var now = await Charge(w, id);
    now.NextAttemptAt.Should().BeNull();
    now.ReconcileAttempts.Should().Be(0);
  }

  // ---- WP7: refund to the card ----

  private static CardRefundService Refunds(World w)
  {
    var client = new AirWallexClient(new OneClient(), new FakeLogin(), NullLogger<AirWallexClient>.Instance);
    var clock = TimeProvider.System;
    return new CardRefundService(
      new CardRefundRepository(w.Db, clock, NullLogger<CardRefundRepository>.Instance),
      new CardChargeRepository(w.Db, clock, NullLogger<CardChargeRepository>.Instance),
      new AirwallexCardPaymentGateway(client, new Monitor<BrandOptions>(new BrandOptions { SiteUrl = "https://site.test" }), NullLogger<AirwallexCardPaymentGateway>.Instance),
      new CardRepository(w.Db, clock, NullLogger<CardRepository>.Instance),
      new BookingRepository(w.Db, NullLogger<BookingRepository>.Instance, new NoCdc()),
      new NoMail(),
      NullLogger<CardRefundService>.Instance
    );
  }

  // a Captured charge and a Terminated booking, refund Due then Requested (KTMB confirmed)
  private static async Task<(Guid Booking, CardRefund Refund)> Requested(World w, CardRefundService svc, decimal amount = 18m)
  {
    var id = await Buying(w);
    await w.Settle.Capture((await w.Settle.BeginCompletion(id, null)).SuccessOrDefault()!.Capture!);
    await w.Db.Database.ExecuteSqlRawAsync("UPDATE \"Bookings\" SET \"Status\" = {0} WHERE \"Id\" = {1}", (byte)BookStatus.Terminated, id);
    var dueRes = await svc.RecordDue(id, amount);
    dueRes.IsSuccess().Should().BeTrue(dueRes.FailureOrDefault()?.ToString());
    dueRes.SuccessOrDefault().Should().NotBeNull("the charge is Captured");
    return (id, (await svc.StartRequest(id, "run-1")).SuccessOrDefault()!);
  }

  [Fact]
  public async Task A_refund_is_created_once_at_the_gateway_with_the_ssr_request_id_and_becomes_Accepted()
  {
    if (Off)
      return;
    var w = await NewWorld("4242");
    var svc = Refunds(w);
    var (id, r) = await Requested(w, svc);

    await svc.Send(r);
    await svc.Send(r); // a replay (worker after a slow answer) reuses ssr_{id}: the gateway cannot refund twice

    var after = (await svc.List(CardRefundStatus.Accepted, 500)).SuccessOrDefault()!.Single(x => x.BookingId == id);
    after.AirwallexRefundId.Should().NotBeNullOrEmpty();
    after.Amount.Should().Be(18m);
    (await FakeLog()).Should().Contain(r.RequestId);
  }

  [Fact]
  public async Task The_settled_webhook_settles_it_and_a_late_failed_event_changes_nothing()
  {
    if (Off)
      return;
    var w = await NewWorld("4242");
    var svc = Refunds(w);
    var (id, r) = await Requested(w, svc);
    await svc.Send(r);
    var gid = (await w.Db.CardRefunds.AsNoTracking().SingleAsync(x => x.BookingId == id)).AirwallexRefundId!;
    // the gateway itself settles the refund (the fake advances its stored refund, then posts its own webhook)
    using (var http = new HttpClient())
      await http.PostAsJsonAsync(Fake + "/_fake/webhook", new { name = "refund.settled", objectId = gid });

    (await svc.OnEvent(r.RequestId, gid, "SETTLED")).Should().Be(RefundEventResult.Applied);
    (await svc.OnEvent(r.RequestId, gid, "FAILED")).Should().Be(RefundEventResult.Ignored, "the gateway says it is settled");

    var row = await w.Db.CardRefunds.AsNoTracking().SingleAsync(x => x.BookingId == id);
    row.Status.Should().Be((byte)CardRefundStatus.Settled);
    row.Arn.Should().NotBeNullOrEmpty("the gateway's own acquirer reference");
  }

  [Fact]
  public async Task A_later_event_for_another_gateway_refund_never_replaces_the_recorded_one()
  {
    if (Off)
      return;
    var w = await NewWorld("4242");
    var svc = Refunds(w);
    var (id, r) = await Requested(w, svc);
    var repo = new CardRefundRepository(w.Db, TimeProvider.System, NullLogger<CardRefundRepository>.Instance);
    var mine = "rf_" + Guid.NewGuid().ToString("N");
    (await repo.Apply(r.Id, 0, CardRefundStatus.Accepted, mine, null, null)).SuccessOrDefault().Should().NotBeNull();

    var other = await repo.Apply(r.Id, 0, CardRefundStatus.Settled, "rf_" + Guid.NewGuid().ToString("N"), "ARN-X", null);

    other.SuccessOrDefault().Should().BeNull("another refund's id is not merged into this row");
    var row = await w.Db.CardRefunds.AsNoTracking().SingleAsync(x => x.BookingId == id);
    row.AirwallexRefundId.Should().Be(mine);
    row.Status.Should().Be((byte)CardRefundStatus.Accepted);
  }

  [Fact]
  public async Task Concurrent_conflicting_events_leave_exactly_one_final_status()
  {
    if (Off)
      return;
    var w = await NewWorld("4242");
    var svc = Refunds(w);
    var (id, r) = await Requested(w, svc);

    var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(async i =>
    {
      await using var db = NewDb();
      var repo = new CardRefundRepository(db, TimeProvider.System, NullLogger<CardRefundRepository>.Instance);
      var to = i % 2 == 0 ? CardRefundStatus.Settled : CardRefundStatus.Failed;
      return (await repo.Apply(r.Id, 0, to, null, null, "x")).SuccessOrDefault() != null;
    }));

    results.Count(x => x).Should().Be(1, "settled and failed are both final: the first one wins");
    (await w.Db.CardRefunds.AsNoTracking().SingleAsync(x => x.BookingId == id)).Status.Should().BeOneOf((byte)CardRefundStatus.Settled, (byte)CardRefundStatus.Failed);
  }

  [Fact]
  public async Task Nothing_is_due_unless_the_charge_is_Captured_and_one_booking_has_one_refund()
  {
    if (Off)
      return;
    var w = await NewWorld("4242");
    var svc = Refunds(w);
    var notCaptured = await Buying(w); // Authorized only
    (await svc.RecordDue(notCaptured, 10m)).SuccessOrDefault().Should().BeNull();

    var (id, r) = await Requested(w, svc);
    var again = (await svc.RecordDue(id, 5m)).SuccessOrDefault()!;
    again.Id.Should().Be(r.Id, "unique per booking: the existing row is returned");
    (await w.Db.CardRefunds.CountAsync(x => x.BookingId == id)).Should().Be(1);
  }

  [Fact]
  public async Task A_refund_is_never_larger_than_what_was_captured()
  {
    if (Off)
      return;
    var w = await NewWorld("4242");
    var svc = Refunds(w);
    var (_, r) = await Requested(w, svc, amount: 999m);
    r.Amount.Should().Be(26.4m);
  }

  [Fact]
  public async Task The_worker_finishes_a_Requested_refund_a_crash_left_without_a_gateway_call()
  {
    if (Off)
      return;
    var w = await NewWorld("4242");
    var svc = Refunds(w);
    var (id, r) = await Requested(w, svc);
    await w.Db.Database.ExecuteSqlRawAsync("UPDATE \"CardRefunds\" SET \"UpdatedAt\" = NOW() - interval '5 minutes' WHERE \"Id\" = {0}", r.Id);

    (await svc.RetryOpen(DateTime.UtcNow.AddMinutes(-1))).Should().BeGreaterThanOrEqualTo(1);

    (await w.Db.CardRefunds.AsNoTracking().SingleAsync(x => x.BookingId == id)).Status.Should().Be((byte)CardRefundStatus.Accepted);
  }

  [Fact]
  public async Task An_unsettled_refund_blocks_the_account_erasure_until_it_is_accepted()
  {
    if (Off)
      return;
    var w = await NewWorld("4242");
    var svc = Refunds(w);
    var (_, r) = await Requested(w, svc);
    var guard = new CardWipeGuard(w.Db, TimeProvider.System, NullLogger<CardWipeGuard>.Instance);

    (await guard.EnsureSettled(w.User)).IsFailure().Should().BeTrue();
    await svc.Send(r);
    (await guard.EnsureSettled(w.User)).IsSuccess().Should().BeTrue();
  }

  [Fact]
  public async Task Confirming_the_cancellation_is_the_only_move_from_Due_and_is_recorded_once()
  {
    if (Off)
      return;
    var w = await NewWorld("4242");
    var svc = Refunds(w);
    var id = await Buying(w);
    await w.Settle.Capture((await w.Settle.BeginCompletion(id, null)).SuccessOrDefault()!.Capture!);
    await w.Db.Database.ExecuteSqlRawAsync("UPDATE \"Bookings\" SET \"Status\" = {0} WHERE \"Id\" = {1}", (byte)BookStatus.Terminated, id);
    (await svc.RecordDue(id, 18m)).SuccessOrDefault().Should().NotBeNull();
    (await w.Db.CardRefunds.AsNoTracking().SingleAsync(x => x.BookingId == id)).Status.Should().Be((byte)CardRefundStatus.Due);

    var first = await svc.StartRequest(id, "run-77");
    var second = await svc.StartRequest(id, "run-78");

    first.SuccessOrDefault()!.Status.Should().Be(CardRefundStatus.Requested);
    second.SuccessOrDefault().Should().BeNull("the repeat changes nothing");
    var row = await w.Db.CardRefunds.AsNoTracking().SingleAsync(x => x.BookingId == id);
    row.KtmbAttemptId.Should().Be("run-77", "the first confirmation is the proof that is kept");
    row.KtmbConfirmedAt.Should().NotBeNull();
  }

  [Fact]
  public async Task A_refund_the_gateway_failed_is_re_issued_under_a_new_request_id_and_the_old_one_never_applies()
  {
    if (Off)
      return;
    var w = await NewWorld("4242");
    var svc = Refunds(w);
    var (id, r) = await Requested(w, svc);
    await svc.Send(r);
    var first = await w.Db.CardRefunds.AsNoTracking().SingleAsync(x => x.BookingId == id);
    using (var http = new HttpClient())
      await http.PostAsJsonAsync(Fake + "/_fake/webhook", new { name = "refund.failed", objectId = first.AirwallexRefundId });
    (await svc.OnEvent(r.RequestId, first.AirwallexRefundId, "FAILED")).Should().Be(RefundEventResult.Applied);
    (await w.Db.CardRefunds.AsNoTracking().SingleAsync(x => x.BookingId == id)).Status.Should().Be((byte)CardRefundStatus.Failed);

    var outcome = await svc.AdminRetry(r.Id);

    outcome.IsSuccess().Should().BeTrue(outcome.FailureOrDefault()?.ToString());
    outcome.SuccessOrDefault().Should().Be(CardRefundStatus.Accepted);
    var again = await w.Db.CardRefunds.AsNoTracking().SingleAsync(x => x.BookingId == id);
    again.Generation.Should().Be(1);
    again.AirwallexRefundId.Should().NotBe(first.AirwallexRefundId).And.NotBeNullOrEmpty();
    (await FakeLog()).Should().Contain(r.RequestId + "_1");
    // the first generation's late event is stale
    (await svc.OnEvent(r.RequestId, first.AirwallexRefundId, "FAILED")).Should().Be(RefundEventResult.Ignored);
  }

  [Fact]
  public async Task Admin_retry_is_refused_while_the_payment_is_already_refunded_for_that_amount()
  {
    if (Off)
      return;
    var w = await NewWorld("4242");
    var svc = Refunds(w);
    var (id, r) = await Requested(w, svc);
    await svc.Send(r);
    var accepted = await w.Db.CardRefunds.AsNoTracking().SingleAsync(x => x.BookingId == id);
    // the refund is alive at the gateway but our row says Failed (e.g. an operator marked it): a second one would double it
    await w.Db.Database.ExecuteSqlRawAsync("UPDATE \"CardRefunds\" SET \"Status\" = {0}, \"FailureReason\" = 'gateway_failed' WHERE \"Id\" = {1}", (byte)CardRefundStatus.Failed, r.Id);
    w.Db.ChangeTracker.Clear();

    var outcome = await svc.AdminRetry(r.Id);

    outcome.FailureOrDefault().Should().BeOfType<CardOperationException>().Which.Code.Should().Be(CardCodes.RefundOutstanding);
    (await w.Db.CardRefunds.AsNoTracking().SingleAsync(x => x.BookingId == id)).AirwallexRefundId.Should().Be(accepted.AirwallexRefundId);
  }

  [Fact]
  public async Task The_arn_of_an_event_for_another_refund_is_never_written_to_the_row()
  {
    if (Off)
      return;
    var w = await NewWorld("4242");
    var svc = Refunds(w);
    var (id, r) = await Requested(w, svc);
    var repo = new CardRefundRepository(w.Db, TimeProvider.System, NullLogger<CardRefundRepository>.Instance);
    var mine = "rf_" + Guid.NewGuid().ToString("N");
    (await repo.Apply(r.Id, 0, CardRefundStatus.Accepted, mine, null, null)).SuccessOrDefault().Should().NotBeNull();

    (await repo.Apply(r.Id, 0, CardRefundStatus.Accepted, "rf_" + Guid.NewGuid().ToString("N"), "ARN-OTHER", null)).SuccessOrDefault().Should().BeNull();

    var row = await w.Db.CardRefunds.AsNoTracking().SingleAsync(x => x.BookingId == id);
    row.Arn.Should().BeNull("the metadata write is guarded by the same refund id");
    row.AirwallexRefundId.Should().Be(mine);
  }

  [Fact]
  public async Task The_booking_payment_summary_reads_the_real_refund_row_and_never_another_users()
  {
    if (Off)
      return;
    var w = await NewWorld("4242");
    var svc = Refunds(w);
    var (id, r) = await Requested(w, svc);
    var reader = new BookingPaymentReader(w.Db, NullLogger<BookingPaymentReader>.Instance);
    async Task<BookingPaymentSummary> Read(string user) =>
      (await reader.Summaries([(id, user)])).SuccessOrDefault()![id];

    (await Read(w.User)).RefundState.Should().Be(BookingRefundState.Pending, "KTMB confirmed, the refund is owed");
    (await Read(w.User)).RefundAmount.Should().Be(18m);

    await svc.Send(r);
    var repo = new CardRefundRepository(w.Db, TimeProvider.System, NullLogger<CardRefundRepository>.Instance);
    var gid = (await w.Db.CardRefunds.AsNoTracking().SingleAsync(x => x.BookingId == id)).AirwallexRefundId!;
    (await repo.Apply(r.Id, 0, CardRefundStatus.Settled, gid, null, null)).SuccessOrDefault().Should().NotBeNull();
    var settled = await Read(w.User);
    settled.RefundState.Should().Be(BookingRefundState.Settled);
    settled.RefundAmount.Should().Be(18m);
    settled.PaymentAmount.Should().NotBeNull();

    // the amount shown is what is actually sent after a partial dashboard refund
    await w.Db.Database.ExecuteSqlRawAsync("UPDATE \"CardRefunds\" SET \"RequestedAmount\" = 13 WHERE \"BookingId\" = {0}", id);
    (await Read(w.User)).RefundAmount.Should().Be(13m);

    // a refund row of another user is ignored
    await w.Db.Database.ExecuteSqlRawAsync("UPDATE \"CardRefunds\" SET \"UserId\" = 'someone-else' WHERE \"BookingId\" = {0}", id);
    (await Read(w.User)).RefundState.Should().Be(BookingRefundState.None);
  }

  [Fact]
  public async Task Waiting_on_a_provider_refund_defers_the_next_look_without_counting_an_attempt()
  {
    if (Off)
      return;
    var w = await NewWorld("4242");
    var svc = Refunds(w);
    var (id, r) = await Requested(w, svc);
    var repo = new CardRefundRepository(w.Db, TimeProvider.System, NullLogger<CardRefundRepository>.Instance);

    var after = TimeSpan.FromDays(3);
    var every = TimeSpan.FromDays(1);

    // an OLD refund whose wait only just began: no alert (the clock starts with the wait, not with the refund)
    await w.Db.Database.ExecuteSqlRawAsync("UPDATE \"CardRefunds\" SET \"CreatedAt\" = now() - interval '30 days' WHERE \"BookingId\" = {0}", id);
    (await repo.Defer(r.Id, 0, after, every)).SuccessOrDefault().Should().BeFalse();
    (await repo.Defer(r.Id, 0, after, every)).SuccessOrDefault().Should().BeFalse();
    (await repo.Defer(r.Id, 7, after, every)).SuccessOrDefault().Should().BeFalse("another generation's wait is not ours");

    var row = await w.Db.CardRefunds.AsNoTracking().SingleAsync(x => x.BookingId == id);
    row.Attempts.Should().Be(0);
    row.NextAttemptAt.Should().NotBeNull().And.BeAfter(DateTime.UtcNow);
    row.WaitingSince.Should().NotBeNull();

    // the wait goes past the bound: ONE alert, then none until a day has passed
    await w.Db.Database.ExecuteSqlRawAsync("UPDATE \"CardRefunds\" SET \"WaitingSince\" = now() - interval '4 days' WHERE \"BookingId\" = {0}", id);
    (await repo.Defer(r.Id, 0, after, every)).SuccessOrDefault().Should().BeTrue();
    (await repo.Defer(r.Id, 0, after, every)).SuccessOrDefault().Should().BeFalse("alerted already, every 30 minutes is not a reminder");
    await w.Db.Database.ExecuteSqlRawAsync("UPDATE \"CardRefunds\" SET \"StuckAlertedAt\" = now() - interval '2 days' WHERE \"BookingId\" = {0}", id);
    (await repo.Defer(r.Id, 0, after, every)).SuccessOrDefault().Should().BeTrue("a daily reminder");

    // moving the refund ends the wait
    (await repo.Apply(r.Id, 0, CardRefundStatus.Accepted, "rf_x", null, null)).SuccessOrDefault().Should().NotBeNull();
    var moved = await w.Db.CardRefunds.AsNoTracking().SingleAsync(x => x.BookingId == id);
    moved.WaitingSince.Should().BeNull();
    moved.StuckAlertedAt.Should().BeNull();
  }

  [Fact]
  public async Task Reopening_a_refund_parked_as_entitlement_changed_clears_the_fixed_amount_and_keeps_the_key()
  {
    if (Off)
      return;
    var w = await NewWorld("4242");
    var svc = Refunds(w);
    var (id, r) = await Requested(w, svc);
    var repo = new CardRefundRepository(w.Db, TimeProvider.System, NullLogger<CardRefundRepository>.Instance);
    (await repo.SetSendAmount(r.Id, 0, 13m)).SuccessOrDefault().Should().BeTrue();
    (await repo.Apply(r.Id, 0, CardRefundStatus.Failed, null, null, "entitlement_changed")).SuccessOrDefault().Should().NotBeNull();

    (await repo.Reopen(r.Id, 0, newRequestId: false)).SuccessOrDefault().Should().BeTrue();

    var row = await w.Db.CardRefunds.AsNoTracking().SingleAsync(x => x.BookingId == id);
    row.RequestedAmount.Should().BeNull("the next pass recomputes it");
    row.Generation.Should().Be(0, "nothing was ever created under this request id");
    row.Status.Should().Be((byte)CardRefundStatus.Requested);
  }

  [Fact]
  public async Task Every_write_of_a_refund_is_bound_to_the_request_id_generation_it_read()
  {
    if (Off)
      return;
    var w = await NewWorld("4242");
    var svc = Refunds(w);
    var (id, r) = await Requested(w, svc);
    var repo = new CardRefundRepository(w.Db, TimeProvider.System, NullLogger<CardRefundRepository>.Instance);
    var old = "rf_" + Guid.NewGuid().ToString("N");
    (await repo.Apply(r.Id, 0, CardRefundStatus.Accepted, old, null, null)).SuccessOrDefault().Should().NotBeNull();
    (await repo.Apply(r.Id, 0, CardRefundStatus.Failed, old, null, "gateway_failed")).SuccessOrDefault().Should().NotBeNull();
    (await repo.Reopen(r.Id, 0, newRequestId: true)).SuccessOrDefault().Should().BeTrue();

    // the old attempt's answers arrive late: none of them lands
    (await repo.Apply(r.Id, 0, CardRefundStatus.Failed, old, "ARN-OLD", "gateway_failed")).SuccessOrDefault().Should().BeNull();
    (await repo.Apply(r.Id, 0, CardRefundStatus.Accepted, old, "ARN-OLD", null)).SuccessOrDefault().Should().BeNull();
    (await repo.Backoff(r.Id, 0)).IsSuccess().Should().BeTrue();
    (await repo.Reopen(r.Id, 0, newRequestId: true)).SuccessOrDefault().Should().BeFalse("a second admin click on the old generation moves nothing");

    var row = await w.Db.CardRefunds.AsNoTracking().SingleAsync(x => x.BookingId == id);
    row.Generation.Should().Be(1);
    row.Status.Should().Be((byte)CardRefundStatus.Requested);
    row.AirwallexRefundId.Should().BeNull();
    row.Arn.Should().BeNull();
    row.Attempts.Should().Be(0, "the old generation's back-off does not count against the new attempt");
  }

  [Fact]
  public async Task The_cancellation_outbox_is_idempotent_backs_off_and_stops_at_the_confirmation()
  {
    if (Off)
      return;
    var w = await NewWorld("4242");
    var id = await Buying(w);
    var outbox = new BookingCancellationRepository(w.Db, TimeProvider.System, NullLogger<BookingCancellationRepository>.Instance);
    var later = DateTime.UtcNow.AddMinutes(5);

    (await outbox.Record(id)).IsSuccess().Should().BeTrue();
    (await outbox.Record(id)).IsSuccess().Should().BeTrue();
    (await w.Db.BookingCancellations.CountAsync(x => x.Id == id)).Should().Be(1);
    (await outbox.ListDue(later, 500)).SuccessOrDefault()!.Should().Contain(id);

    await outbox.Published(id);
    (await outbox.ListDue(later, 500)).SuccessOrDefault()!.Should().NotContain(id, "published: not again until its back-off is over");
    w.Db.ChangeTracker.Clear();
    (await w.Db.BookingCancellations.AsNoTracking().SingleAsync(x => x.Id == id)).Publishes.Should().Be(1);

    await outbox.Confirm(id);
    await w.Db.Database.ExecuteSqlRawAsync("UPDATE \"BookingCancellations\" SET \"NextPublishAt\" = NULL WHERE \"Id\" = {0}", id);
    (await outbox.ListDue(later, 500)).SuccessOrDefault()!.Should().NotContain(id, "confirmed by tin: finished");
  }

  private static async Task DashboardRefund(string intentId, decimal amount, bool settled = false)
  {
    var client = new AirWallexClient(new OneClient(), new FakeLogin(), NullLogger<AirWallexClient>.Instance);
    // a refund made by hand on the provider's dashboard: another request id, never in our table
    var made = await client.CreateRefund(new AirwallexCreateRefundReq { RequestId = "dashboard_" + Guid.NewGuid().ToString("N"), PaymentIntentId = intentId, Amount = amount, Reason = "by hand" });
    made.IsSuccess().Should().BeTrue();
    if (settled)
    {
      // the provider finishes it (the fake advances its stored refund, then posts its own webhook)
      using var http = new HttpClient();
      await http.PostAsJsonAsync(Fake + "/_fake/webhook", new { name = "refund.settled", objectId = made.SuccessOrDefault()!.Id });
    }
  }

  [Fact]
  public async Task A_dashboard_refund_on_the_same_payment_is_subtracted_before_the_first_create()
  {
    if (Off)
      return;
    var w = await NewWorld("4242");
    var svc = Refunds(w);
    var (id, r) = await Requested(w, svc); // owed 18 of 26.4 captured
    await DashboardRefund(r.IntentId!, 5m);

    await svc.Send(r);

    var row = await w.Db.CardRefunds.AsNoTracking().SingleAsync(x => x.BookingId == id);
    row.RequestedAmount.Should().Be(13m);
    row.Status.Should().Be((byte)CardRefundStatus.Accepted);
    var listed = await new AirWallexClient(new OneClient(), new FakeLogin(), NullLogger<AirWallexClient>.Instance).ListRefundsByPaymentIntent(r.IntentId!);
    listed.SuccessOrDefault()!.Where(x => x.Status != "FAILED").Sum(x => x.Amount).Should().Be(18m, "dashboard 5 + ours 13 = the 18 that was owed, once");
  }

  [Fact]
  public async Task A_dashboard_refund_that_covers_the_whole_entitlement_settles_it_without_a_create()
  {
    if (Off)
      return;
    var w = await NewWorld("4242");
    var svc = Refunds(w);
    var (id, r) = await Requested(w, svc);
    await DashboardRefund(r.IntentId!, 18m, settled: true);

    await svc.Send(r);

    var row = await w.Db.CardRefunds.AsNoTracking().SingleAsync(x => x.BookingId == id);
    row.Status.Should().Be((byte)CardRefundStatus.Settled);
    row.FailureReason.Should().Be("settled_externally");
    row.AirwallexRefundId.Should().BeNull();
    (await FakeLog()).Should().NotContain(r.RequestId, "no create was ever sent for our request id");
  }
}
