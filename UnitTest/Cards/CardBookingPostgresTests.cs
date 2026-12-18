using System.Transactions;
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
using Domain.Passenger;
using Domain.Timings;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace UnitTest.Cards;

// CARD-V1 section 2.5 against a REAL Postgres (opt-in, see CardRepositoryPostgresTests):
// the pickable rule in Reserve and Count, and the live-charge unique index.
public class CardBookingPostgresTests
{
  private static readonly string? Conn = Environment.GetEnvironmentVariable("ZINC_TEST_PG");

  private sealed class Monitor(Dictionary<string, DatabaseOption> v)
    : IOptionsMonitor<Dictionary<string, DatabaseOption>>
  {
    public Dictionary<string, DatabaseOption> CurrentValue => v;

    public Dictionary<string, DatabaseOption> Get(string? name) => v;

    public IDisposable? OnChange(Action<Dictionary<string, DatabaseOption>, string?> listener) => null;
  }

  private sealed class NoCdc : IBookingCdcRepository
  {
    public Task<Result<Unit>> Add(string action) => Task.FromResult(new Unit().ToResult());
  }

  private static MainDbContext NewDb()
  {
    var p = Conn!
      .Split(';', StringSplitOptions.RemoveEmptyEntries)
      .Select(x => x.Split('=', 2))
      .ToDictionary(x => x[0].Trim(), x => x[1].Trim(), StringComparer.OrdinalIgnoreCase);
    return new MainDbContext(
      new Monitor(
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

  private static BookingRepository Bookings(MainDbContext db) =>
    new(db, NullLogger<BookingRepository>.Instance, new NoCdc());

  private static CardChargeRepository Charges(MainDbContext db) =>
    new(db, TimeProvider.System, NullLogger<CardChargeRepository>.Instance);

  // each test gets its own date, so slots never collide across tests or runs
  private static readonly Random Rng = new();

  private static DateOnly UniqueDate() => new DateOnly(2100, 1, 1).AddDays(Rng.Next(0, 2_500_000));

  private sealed record Fixture(string UserId, Guid WalletId);

  private static async Task<Fixture> NewUser(MainDbContext db)
  {
    await PgMigrate.Once(db);
    var id = "u_" + Guid.NewGuid().ToString("N");
    db.Users.Add(new UserData { Id = id, Username = id });
    var w = new WalletData { Id = Guid.NewGuid(), UserId = id };
    db.Wallets.Add(w);
    await db.SaveChangesAsync();
    return new Fixture(id, w.Id);
  }

  private static async Task<Guid> NewBooking(
    MainDbContext db,
    Fixture f,
    DateOnly date,
    PaymentMethod method,
    DateTime? createdAt = null,
    BookStatus status = BookStatus.Pending,
    TrainDirection direction = TrainDirection.WToJ
  )
  {
    var tx = new TransactionData
    {
      Id = Guid.NewGuid(),
      CreatedAt = DateTime.UtcNow,
      Name = "t",
      Description = "t",
      TransactionType = (short)(method == PaymentMethod.Card ? 16 : 0),
      Amount = 10m,
      From = "a",
      To = "b",
      WalletId = f.WalletId,
    };
    db.Transactions.Add(tx);
    var b = new BookingData
    {
      Id = Guid.NewGuid(),
      CreatedAt = createdAt ?? DateTime.UtcNow,
      Status = (byte)status,
      PaymentMethod = (byte)method,
      Date = date,
      Time = new TimeOnly(8, 0),
      Direction = direction.ToData(),
      Passenger = new BookingPassengerData
      {
        FullName = "Pax",
        Gender = 0,
        PassportExpiry = new DateOnly(2050, 1, 1),
        PassportNumber = "P" + Guid.NewGuid().ToString("N")[..8],
      },
      UserId = f.UserId,
      TransactionId = tx.Id,
    };
    db.Bookings.Add(b);
    await db.SaveChangesAsync();
    return b.Id;
  }

  private static async Task<SavedCard> ActiveCard(MainDbContext db, Fixture f)
  {
    var r = new CardRepository(db, TimeProvider.System, NullLogger<CardRepository>.Instance);
    var c = (await r.CreatePending(f.UserId)).SuccessOrDefault()!;
    await r.Activate(
      c.Id,
      new VerifiedCard { ConsentId = "cst_" + Guid.NewGuid().ToString("N"), Last4 = "4242", ThreeDsResult = "Y" }
    );
    return (await r.GetById(c.Id)).SuccessOrDefault()!;
  }

  private static async Task<Guid?> Reserve(DateOnly date)
  {
    await using var db = NewDb();
    return (await Bookings(db).Reserve(TrainDirection.WToJ, date, new TimeOnly(8, 0))).SuccessOrDefault()?.Id;
  }

  private static async Task<int> Count(DateOnly date)
  {
    await using var db = NewDb();
    var r = await Bookings(db).Count(date, new TimeOnly(0, 0), date, TrainDirection.WToJ);
    return r.SuccessOrDefault()!.Sum(x => x.TicketsNeeded);
  }

  [Fact]
  public async Task MigrationAddsThePaymentMethodAndTheChargeTable()
  {
    // Arrange
    if (Conn == null)
      return;
    await using var db = NewDb();
    await PgMigrate.Once(db);
    // Act & Assert
    (await db.Database.GetAppliedMigrationsAsync()).Should().Contain(m => m.EndsWith("AddCardBookings"));
    (await db.CardCharges.CountAsync()).Should().BeGreaterThanOrEqualTo(0);
  }

  [Fact]
  public async Task CreateStoresThePaymentMethodAndDefaultsToWallet()
  {
    // Arrange
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var date = UniqueDate();
    var card = await NewBooking(db, f, date, PaymentMethod.Card);
    var wallet = await NewBooking(db, f, date, PaymentMethod.Wallet);

    // Act
    var repo = Bookings(db);
    db.ChangeTracker.Clear();
    // Assert
    (await repo.Get(null, card)).SuccessOrDefault()!.Principal.PaymentMethod.Should().Be(PaymentMethod.Card);
    (await repo.Get(null, wallet)).SuccessOrDefault()!.Principal.PaymentMethod.Should().Be(PaymentMethod.Wallet);

    // the default of the column keeps every pre-card row a wallet booking
    var raw = await db.Database.SqlQueryRaw<int>("SELECT \"PaymentMethod\"::int AS \"Value\" FROM \"Bookings\" WHERE \"Id\" = {0}", wallet).SingleAsync();
    raw.Should().Be(0);
  }

  [Fact]
  public async Task AWalletBookingIsAlwaysPickable()
  {
    // Arrange
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var date = UniqueDate();
    var id = await NewBooking(db, f, date, PaymentMethod.Wallet);

    // Act & Assert
    (await Reserve(date)).Should().Be(id);
    (await Count(date)).Should().Be(1);
  }

  [Fact]
  public async Task ACardBookingIsPickableOnlyWithAnActiveCard()
  {
    // Arrange
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var date = UniqueDate();
    var id = await NewBooking(db, f, date, PaymentMethod.Card);

    // Act & Assert
    // no card at all
    (await Reserve(date)).Should().BeNull();
    (await Count(date)).Should().Be(0, "paused card bookings must not make tin reserve seats");

    // Act & Assert
    // Active card
    var card = await ActiveCard(db, f);
    (await Reserve(date)).Should().Be(id);
    (await Count(date)).Should().Be(1);

    // Act & Assert
    // declined: Invalid
    var r = new CardRepository(db, TimeProvider.System, NullLogger<CardRepository>.Instance);
    await r.MarkInvalid(card.Id, "do_not_honor", DateTime.UtcNow);
    (await Reserve(date)).Should().BeNull();
    (await Count(date)).Should().Be(0);

    // Act & Assert
    // reactivated: back, and it kept its place
    await r.Reactivate(card.Id, (await r.GetById(card.Id)).SuccessOrDefault()!.InvalidAt, 1);
    (await Reserve(date)).Should().Be(id);

    // Act & Assert
    // removed
    await r.RemoveCurrent(f.UserId);
    (await Reserve(date)).Should().BeNull();
  }

  [Fact]
  public async Task ADeclinedBookingHandsTheSeatToTheNextBookingInTheQueueAndTakesItBackWhenFixed()
  {
    // Arrange
    if (Conn == null)
      return;
    await using var db = NewDb();
    var a = await NewUser(db); // first in the queue, card will be declined
    var b = await NewUser(db); // next in the queue, healthy card
    var date = UniqueDate();
    var t0 = DateTime.UtcNow.AddMinutes(-10);
    var first = await NewBooking(db, a, date, PaymentMethod.Card, t0);
    var second = await NewBooking(db, b, date, PaymentMethod.Card, t0.AddMinutes(1));
    var cardA = await ActiveCard(db, a);
    await ActiveCard(db, b);
    // Act & Assert
    (await Reserve(date)).Should().Be(first);

    // Arrange
    var cards = new CardRepository(db, TimeProvider.System, NullLogger<CardRepository>.Instance);
    await cards.MarkInvalid(cardA.Id, "do_not_honor", DateTime.UtcNow);

    // Act & Assert
    (await Reserve(date)).Should().Be(second, "the seat goes to the next booking in the queue");

    // Arrange
    await cards.Reactivate(cardA.Id, (await cards.GetById(cardA.Id)).SuccessOrDefault()!.InvalidAt, 1);
    // Act & Assert
    (await Reserve(date)).Should().Be(first, "the first booking kept its place");
  }

  [Fact]
  public async Task AllOfAUsersWaitingCardBookingsArePausedTogether()
  {
    // Arrange
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var d1 = UniqueDate();
    var d2 = d1.AddDays(1);
    await NewBooking(db, f, d1, PaymentMethod.Card);
    await NewBooking(db, f, d2, PaymentMethod.Card);
    var card = await ActiveCard(db, f);
    // Act & Assert
    (await Count(d1)).Should().Be(1);
    (await Count(d2)).Should().Be(1);

    // Act
    var cards = new CardRepository(db, TimeProvider.System, NullLogger<CardRepository>.Instance);
    await cards.MarkInvalid(card.Id, "x", DateTime.UtcNow);

    // Assert
    (await Reserve(d1)).Should().BeNull();
    (await Reserve(d2)).Should().BeNull();
  }

  public static TheoryData<CardChargeState, bool> AnOpenChargeMakesTheBookingUnpickableData =>
    new()
    {
      { CardChargeState.Authorizing, false },
      { CardChargeState.Unknown, false },
      { CardChargeState.Authorized, false },
      { CardChargeState.Declined, true },
      { CardChargeState.Voided, true },
    };

  [Theory]
  [MemberData(nameof(AnOpenChargeMakesTheBookingUnpickableData))]
  public async Task AnOpenChargeMakesTheBookingUnpickable(CardChargeState state, bool pickable)
  {
    // Arrange
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var date = UniqueDate();
    var id = await NewBooking(db, f, date, PaymentMethod.Card);
    var card = await ActiveCard(db, f);
    var charges = Charges(db);
    // Act
    var c = (await charges.OpenAuthorizing(id, card.Id, f.UserId, 10m)).SuccessOrDefault()!;
    if (state != CardChargeState.Authorizing)
      (await charges.Transition(c.Id, CardChargeState.Authorizing, state)).SuccessOrDefault().Should().BeTrue();

    // Act & Assert
    (await Reserve(date)).Should().Be(pickable ? id : null);
    (await Count(date)).Should().Be(pickable ? 1 : 0);
  }

  [Fact]
  public async Task AtMostOneLiveChargePerBookingEvenUnderConcurrency()
  {
    // Arrange
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var id = await NewBooking(db, f, UniqueDate(), PaymentMethod.Card);
    var card = await ActiveCard(db, f);

    // Act
    var opened = await Task.WhenAll(
      Enumerable
        .Range(0, 8)
        .Select(async _ =>
        {
          await using var d = NewDb();
          return (await Charges(d).OpenAuthorizing(id, card.Id, f.UserId, 10m)).SuccessOrDefault();
        })
    );

    // Assert
    opened.Count(x => x != null).Should().Be(1, "double buying makes one charge");
  }

  [Fact]
  public async Task ADeclinedChargeLetsTheBookingBeAuthorisedAgain()
  {
    // Arrange
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var id = await NewBooking(db, f, UniqueDate(), PaymentMethod.Card);
    var card = await ActiveCard(db, f);
    var charges = Charges(db);
    var first = (await charges.OpenAuthorizing(id, card.Id, f.UserId, 10m)).SuccessOrDefault()!;
    await charges.Transition(first.Id, CardChargeState.Authorizing, CardChargeState.Declined, null, "do_not_honor", "no");

    // Act
    var second = (await charges.OpenAuthorizing(id, card.Id, f.UserId, 10m)).SuccessOrDefault();

    // Assert
    second.Should().NotBeNull("a declined charge is not live");
    (await charges.Get(first.Id)).SuccessOrDefault()!.DeclineCode.Should().Be("do_not_honor");
  }

  [Fact]
  public async Task AFreeTextDeclineCodeIsStoredAsOther()
  {
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var id = await NewBooking(db, f, UniqueDate(), PaymentMethod.Card);
    var card = await ActiveCard(db, f);
    var charges = Charges(db);
    var c = (await charges.OpenAuthorizing(id, card.Id, f.UserId, 10m)).SuccessOrDefault()!;

    await charges.Transition(c.Id, CardChargeState.Authorizing, CardChargeState.Declined, null, "Declined for JANE DOE 4242", "no");

    (await charges.Get(c.Id)).SuccessOrDefault()!.DeclineCode.Should().Be("other");
  }

  [Fact]
  public async Task TransitionsAreGuardedSoOnlyOneConcurrentWriterWins()
  {
    // Arrange
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var id = await NewBooking(db, f, UniqueDate(), PaymentMethod.Card);
    var card = await ActiveCard(db, f);
    var c = (await Charges(db).OpenAuthorizing(id, card.Id, f.UserId, 10m)).SuccessOrDefault()!;

    // Act
    var wins = await Task.WhenAll(
      Enumerable
        .Range(0, 8)
        .Select(async i =>
        {
          await using var d = NewDb();
          return (await Charges(d).Transition(c.Id, CardChargeState.Authorizing, i % 2 == 0 ? CardChargeState.Authorized : CardChargeState.Declined, "int_" + c.Id.ToString("N")[..8])).SuccessOrDefault();
        })
    );

    // Assert
    wins.Count(x => x).Should().Be(1);
    // a stale `from` never changes anything
    (await Charges(db).Transition(c.Id, CardChargeState.Authorizing, CardChargeState.Voided)).SuccessOrDefault().Should().BeFalse();
  }

  [Fact]
  public async Task TheDeclineEmailIsClaimedOncePerUserPerWindowEvenUnderConcurrency()
  {
    // Arrange
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var card = await ActiveCard(db, f);
    var date = UniqueDate();
    var ids = new List<Guid>();
    for (var i = 0; i < 5; i++)
    {
      var b = await NewBooking(db, f, date.AddDays(i), PaymentMethod.Card);
      ids.Add((await Charges(db).OpenAuthorizing(b, card.Id, f.UserId, 10m)).SuccessOrDefault()!.Id);
    }

    // Act
    var since = DateTime.UtcNow.AddHours(-6);
    var claims = await Task.WhenAll(
      ids.Select(async id =>
      {
        await using var d = NewDb();
        return (await Charges(d).ClaimDeclineEmail(id, f.UserId, since)).SuccessOrDefault();
      })
    );

    // Assert
    claims.Count(x => x).Should().Be(1, "at most one declined email per user per window");
    // the same charge cannot be claimed twice, and a later window allows a new one
    var again = await Charges(db).ClaimDeclineEmail(ids[0], f.UserId, DateTime.UtcNow.AddHours(1));
    again.SuccessOrDefault().Should().BeFalse("the charge already carries its own send stamp or lost the claim");
  }

  [Fact]
  public async Task AuthorizingStartsBuyingInOneGuardedTransaction()
  {
    // Arrange
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var id = await NewBooking(db, f, UniqueDate(), PaymentMethod.Card);
    var card = await ActiveCard(db, f);
    var c = (await Charges(db).OpenAuthorizing(id, card.Id, f.UserId, 10m)).SuccessOrDefault()!;

    // Act
    var intent = "int_" + Guid.NewGuid().ToString("N");
    var res = await Charges(db).AuthorizeAndStartBuying(c.Id, id, intent);
    // Assert
    res.IsSuccess().Should().BeTrue(res.FailureOrDefault()?.ToString());
    res.SuccessOrDefault().Should().BeTrue();

    await using var check = NewDb();
    var b = await check.Bookings.AsNoTracking().SingleAsync(x => x.Id == id);
    b.Status.Should().Be((byte)BookStatus.Buying);
    b.LastBuyingAt.Should().NotBeNull();
    var ch = await check.CardCharges.AsNoTracking().SingleAsync(x => x.Id == c.Id);
    ch.State.Should().Be((byte)CardChargeState.Authorized);
    ch.IntentId.Should().Be(intent);
  }

  [Fact]
  public async Task ACancelCommittedByAnotherContextIsNeverOverwritten()
  {
    // Arrange
    if (Conn == null)
      return;
    await using var a = NewDb();
    var f = await NewUser(a);
    var id = await NewBooking(a, f, UniqueDate(), PaymentMethod.Card);
    var card = await ActiveCard(a, f);
    var c = (await Charges(a).OpenAuthorizing(id, card.Id, f.UserId, 10m)).SuccessOrDefault()!;
    // context A has the Pending booking TRACKED, like the buyer's first read
    (await Bookings(a).Get(null, id)).SuccessOrDefault()!.Principal.Status.Status.Should().Be(BookStatus.Pending);

    // context B cancels and commits while the gateway is working
    await using (var b = NewDb())
      await b.Bookings.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, (byte)BookStatus.Cancelled));

    // Act & Assert
    (await Charges(a).AuthorizeAndStartBuying(c.Id, id, "int_late")).SuccessOrDefault().Should().BeFalse();

    // Assert
    await using var check = NewDb();
    (await check.Bookings.AsNoTracking().SingleAsync(x => x.Id == id)).Status.Should().Be((byte)BookStatus.Cancelled);
    (await check.CardCharges.AsNoTracking().SingleAsync(x => x.Id == c.Id)).State
      .Should().Be((byte)CardChargeState.Authorizing, "nothing was written: the caller voids the hold");
  }

  [Fact]
  public async Task AChargeThatChangedMeanwhileRollsTheBookingBackToo()
  {
    // Arrange
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var id = await NewBooking(db, f, UniqueDate(), PaymentMethod.Card);
    var card = await ActiveCard(db, f);
    var c = (await Charges(db).OpenAuthorizing(id, card.Id, f.UserId, 10m)).SuccessOrDefault()!;
    await Charges(db).Transition(c.Id, CardChargeState.Authorizing, CardChargeState.Unknown);

    // Act & Assert
    (await Charges(db).AuthorizeAndStartBuying(c.Id, id, "int_x")).SuccessOrDefault().Should().BeFalse();

    // Assert
    await using var check = NewDb();
    (await check.Bookings.AsNoTracking().SingleAsync(x => x.Id == id)).Status.Should().Be((byte)BookStatus.Pending);
  }

  [Fact]
  public async Task StaleAuthorizingChargesBecomeUnknownAndKeepTheBookingOutOfTheQueue()
  {
    // Arrange
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var date = UniqueDate();
    var id = await NewBooking(db, f, date, PaymentMethod.Card);
    var card = await ActiveCard(db, f);
    var c = (await Charges(db).OpenAuthorizing(id, card.Id, f.UserId, 10m)).SuccessOrDefault()!;

    // the shared database also holds other tests' FRESH charges: age only this one, cut off in the past
    // Act
    var cutoff = DateTime.UtcNow.AddMinutes(-30);
    (await Charges(db).PromoteStaleAuthorizing(cutoff)).IsSuccess().Should().BeTrue();
    (await Charges(db).Get(c.Id)).SuccessOrDefault()!.State.Should().Be(CardChargeState.Authorizing, "too fresh");
    await db.Database.ExecuteSqlRawAsync("UPDATE \"CardCharges\" SET \"UpdatedAt\" = NOW() - interval '1 hour' WHERE \"Id\" = {0}", c.Id);
    (await Charges(db).PromoteStaleAuthorizing(cutoff)).SuccessOrDefault().Should().BeGreaterThanOrEqualTo(1);

    // Assert
    (await Charges(db).Get(c.Id)).SuccessOrDefault()!.State.Should().Be(CardChargeState.Unknown);
    (await Reserve(date)).Should().BeNull();
  }

  [Fact]
  public async Task WipeIsRefusedWhileACardChargeIsUnsettled()
  {
    // Arrange
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var id = await NewBooking(db, f, UniqueDate(), PaymentMethod.Card);
    var card = await ActiveCard(db, f);
    await Charges(db).OpenAuthorizing(id, card.Id, f.UserId, 10m);
    Result<Unit> r;
    // Act
    using (var scope = Wipe())
    {
      await using var wdb = NewDb();
      r = await new CardWipeGuard(wdb, TimeProvider.System, NullLogger<CardWipeGuard>.Instance).SettleForWipe(f.UserId);
      // a refused wipe never completes its transaction
    }

    // Assert
    r.FailureOrDefault().Should().BeOfType<Domain.Exceptions.InvalidUserWipeOperationException>()
      .Which.Reason.Should().Be("card_activity_unsettled");
    await using var check = NewDb();
    (await check.Bookings.AsNoTracking().SingleAsync(x => x.Id == id)).Status.Should().Be((byte)BookStatus.Pending, "refusal changes nothing");
    (await check.SavedCards.AsNoTracking().SingleAsync(x => x.Id == card.Id)).Status.Should().Be((byte)SavedCardStatus.Active, "the card removal rolled back with the refusal");
  }

  // the real erasure runs in a RepeatableRead TransactionScope (TransactionManager)
  private static TransactionScope Wipe() =>
    new(
      TransactionScopeOption.RequiresNew, // the test tasks inherit the ambient transaction: each side needs its own
      new TransactionOptions { IsolationLevel = IsolationLevel.RepeatableRead, Timeout = TimeSpan.FromSeconds(30) },
      TransactionScopeAsyncFlowOption.Enabled
    );

  [Fact]
  public async Task AFailedWipeChangesNothing()
  {
    // Arrange
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var date = UniqueDate();
    var queued = await NewBooking(db, f, date, PaymentMethod.Card);
    var card = await ActiveCard(db, f);

    // Act
    using (var scope = Wipe())
    {
      await using var wdb = NewDb();
      (await new CardWipeGuard(wdb, TimeProvider.System, NullLogger<CardWipeGuard>.Instance).SettleForWipe(f.UserId)).IsSuccess().Should().BeTrue();
      // the rest of the erasure fails: the scope is disposed without Complete()
    }

    // Assert
    await using var check = NewDb();
    (await check.Bookings.AsNoTracking().SingleAsync(x => x.Id == queued)).Status.Should().Be((byte)BookStatus.Pending);
    (await check.SavedCards.AsNoTracking().SingleAsync(x => x.Id == card.Id)).Status.Should().Be((byte)SavedCardStatus.Active);
    (await check.ConsentDisableJobs.CountAsync(j => j.ConsentId == card.ConsentId)).Should().Be(0);
    (await Reserve(date)).Should().Be(queued, "still pickable: nothing was retired");
  }

  [Fact]
  public async Task AChargeOpenedWhileAWipeIsInFlightCannotSurviveTheWipe()
  {
    // Arrange
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var id = await NewBooking(db, f, UniqueDate(), PaymentMethod.Card);
    var card = await ActiveCard(db, f);

    Task<Result<CardCharge?>> opener;
    // Act
    using (var scope = Wipe())
    {
      await using var wdb = NewDb();
      (await new CardWipeGuard(wdb, TimeProvider.System, NullLogger<CardWipeGuard>.Instance).SettleForWipe(f.UserId)).IsSuccess().Should().BeTrue();
      // a charge opens concurrently, in the buyer's own RepeatableRead scope
      opener = Task.Run(async () =>
      {
        using var s2 = Wipe();
        await using var odb = NewDb();
        var r = await Charges(odb).OpenAuthorizing(id, card.Id, f.UserId, 10m);
        if (r.IsSuccess())
          s2.Complete();
        return r;
      });
      await Task.Delay(700); // the opener is now waiting on the wipe's row lock
      scope.Complete();
    }

    // Assert
    var opened = await opener;
    opened.IsFailure().Should().BeTrue("the wipe won: the charge must not exist");
    await using var check = NewDb();
    (await check.CardCharges.CountAsync(x => x.BookingId == id)).Should().Be(0);
    (await check.SavedCards.AsNoTracking().SingleAsync(x => x.Id == card.Id)).Status.Should().Be((byte)SavedCardStatus.Removed);
  }

  [Fact]
  public async Task AWipeThatRacesAChargeBeingOpenedIsRefusedAndRolledBack()
  {
    // Arrange
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var date = UniqueDate();
    var id = await NewBooking(db, f, date, PaymentMethod.Card);
    var card = await ActiveCard(db, f);

    Task<Result<Unit>> wipe;
    // Act
    using (var scope = Wipe())
    {
      await using var odb = NewDb();
      (await Charges(odb).OpenAuthorizing(id, card.Id, f.UserId, 10m)).IsSuccess().Should().BeTrue();
      // the buyer's transaction is still open when the erasure starts
      wipe = Task.Run(async () =>
      {
        using var s2 = Wipe();
        await using var wdb = NewDb();
        var r = await new CardWipeGuard(wdb, TimeProvider.System, NullLogger<CardWipeGuard>.Instance).SettleForWipe(f.UserId);
        if (r.IsSuccess())
          s2.Complete();
        return r;
      });
      await Task.Delay(700);
      scope.Complete();
    }

    // Assert
    (await wipe).IsFailure().Should().BeTrue("the wipe lost to a charge that committed first");
    await using var check = NewDb();
    (await check.SavedCards.AsNoTracking().SingleAsync(x => x.Id == card.Id)).Status.Should().Be((byte)SavedCardStatus.Active);
    (await check.Bookings.AsNoTracking().SingleAsync(x => x.Id == id)).Status.Should().Be((byte)BookStatus.Pending);
    (await check.CardCharges.CountAsync(x => x.BookingId == id)).Should().Be(1);
  }

  [Fact]
  public async Task ACardThatIsNoLongerActiveCannotBeCharged()
  {
    // Arrange
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var id = await NewBooking(db, f, UniqueDate(), PaymentMethod.Card);
    var card = await ActiveCard(db, f);
    await new CardRepository(db, TimeProvider.System, NullLogger<CardRepository>.Instance).RemoveCurrent(f.UserId);

    // Act & Assert
    (await Charges(db).OpenAuthorizing(id, card.Id, f.UserId, 10m)).IsFailure().Should().BeTrue();
  }

  // ---- the guarded Pending -> Buying write also pins price, priority fee and the card ----

  public static TheoryData<string> Drifts =>
    new()
    {
      { "price" },
      { "priorityFee" },
      { "card" },
    };

  [Theory]
  [MemberData(nameof(Drifts))]
  public async Task BuyingIsRefusedWhenWhatWeAuthorisedIsNoLongerWhatTheBookingCosts(string drift)
  {
    // Arrange
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var id = await NewBooking(db, f, UniqueDate(), PaymentMethod.Card); // transaction amount 10
    var card = await ActiveCard(db, f);
    var c = (await Charges(db).OpenAuthorizing(id, card.Id, f.UserId, 10m)).SuccessOrDefault()!;

    await using (var other = NewDb())
      switch (drift)
      {
        case "price":
          await other.Database.ExecuteSqlRawAsync("UPDATE \"Transactions\" SET \"Amount\" = 12 WHERE \"Id\" = (SELECT \"TransactionId\" FROM \"Bookings\" WHERE \"Id\" = {0})", id);
          break;
        case "priorityFee":
          await other.Database.ExecuteSqlRawAsync("UPDATE \"Bookings\" SET \"PriorityFee\" = 3 WHERE \"Id\" = {0}", id);
          break;
        default:
          await new CardRepository(other, TimeProvider.System, NullLogger<CardRepository>.Instance).RemoveCurrent(f.UserId);
          break;
      }

    // Act
    var r = await Charges(db).AuthorizeAndStartBuying(c.Id, id, "int_" + Guid.NewGuid().ToString("N"));

    // Assert
    r.SuccessOrDefault().Should().BeFalse();
    await using var check = NewDb();
    (await check.Bookings.AsNoTracking().SingleAsync(x => x.Id == id)).Status.Should().Be((byte)BookStatus.Pending);
    (await check.CardCharges.AsNoTracking().SingleAsync(x => x.Id == c.Id)).State.Should().Be((byte)CardChargeState.Authorizing);
  }

  [Fact]
  public async Task WipeRetiresQueuedCardBookingsAndRemovesTheCardWithItsRevocation()
  {
    // Arrange
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var date = UniqueDate();
    var queued = await NewBooking(db, f, date, PaymentMethod.Card);
    var walletBooking = await NewBooking(db, f, date.AddDays(1), PaymentMethod.Wallet);
    var card = await ActiveCard(db, f);
    // Act & Assert
    (await Reserve(date)).Should().Be(queued);
    var guard = new CardWipeGuard(db, TimeProvider.System, NullLogger<CardWipeGuard>.Instance);

    // Act
    (await guard.SettleForWipe(f.UserId)).IsSuccess().Should().BeTrue();

    // Assert
    await using var check = NewDb();
    (await check.Bookings.AsNoTracking().SingleAsync(x => x.Id == queued)).Status.Should().Be((byte)BookStatus.Cancelled);
    (await check.Bookings.AsNoTracking().SingleAsync(x => x.Id == walletBooking)).Status.Should().Be((byte)BookStatus.Pending, "the wallet path is not this guard's business");
    (await check.SavedCards.AsNoTracking().SingleAsync(x => x.Id == card.Id)).Status.Should().Be((byte)SavedCardStatus.Removed);
    (await check.ConsentDisableJobs.AsNoTracking().CountAsync(j => j.ConsentId == card.ConsentId)).Should().Be(1);
    (await Reserve(date)).Should().BeNull("no pickable card booking is left behind");
  }

  [Fact]
  public async Task UnresolvedChargesAreListedWithTheirBookingStatusAndSettleToFinalStates()
  {
    // Arrange
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var id = await NewBooking(db, f, UniqueDate(), PaymentMethod.Card);
    var card = await ActiveCard(db, f);
    var c = (await Charges(db).OpenAuthorizing(id, card.Id, f.UserId, 10m)).SuccessOrDefault()!;
    await Charges(db).Transition(c.Id, CardChargeState.Authorizing, CardChargeState.Unknown, "int_" + Guid.NewGuid().ToString("N"));

    // Act
    var listed = (await Charges(db).ListUnresolved(DateTime.UtcNow.AddMinutes(5), 10000)).SuccessOrDefault()!;

    // Assert
    listed.Should().Contain(x => x.Charge.Id == c.Id && x.BookingStatus == BookStatus.Pending);
    (await Charges(db).ListUnresolved(DateTime.UtcNow.AddHours(-1), 10000)).SuccessOrDefault()!.Should().NotContain(x => x.Charge.Id == c.Id);
    (await Charges(db).Transition(c.Id, CardChargeState.Unknown, CardChargeState.Voided)).SuccessOrDefault().Should().BeTrue();
    (await Charges(db).ListUnresolved(DateTime.UtcNow.AddMinutes(5), 10000)).SuccessOrDefault()!.Should().NotContain(x => x.Charge.Id == c.Id);
  }

  [Fact]
  public async Task CaptureOwnedHoldsNeverStarveTheReconcilerPage()
  {
    // Arrange
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    // an old Authorized hold of a booking that is Buying (the capture path owns it)...
    var owned = await NewBooking(db, f, UniqueDate(), PaymentMethod.Card, status: BookStatus.Buying);
    var card = await ActiveCard(db, f);
    var oc = (await Charges(db).OpenAuthorizing(owned, card.Id, f.UserId, 10m)).SuccessOrDefault()!;
    await Charges(db).Transition(oc.Id, CardChargeState.Authorizing, CardChargeState.Authorized, "int_" + Guid.NewGuid().ToString("N"));
    // ...must not hide a LATER unresolved one when the page is tiny
    var f2 = await NewUser(db);
    var stuck = await NewBooking(db, f2, UniqueDate(), PaymentMethod.Card);
    var card2 = await ActiveCard(db, f2);
    var sc = (await Charges(db).OpenAuthorizing(stuck, card2.Id, f2.UserId, 10m)).SuccessOrDefault()!;
    await Charges(db).Transition(sc.Id, CardChargeState.Authorizing, CardChargeState.Unknown, "int_" + Guid.NewGuid().ToString("N"));
    await db.Database.ExecuteSqlRawAsync("UPDATE \"CardCharges\" SET \"UpdatedAt\" = NOW() - interval '2 hours' WHERE \"Id\" IN ({0}, {1})", oc.Id, sc.Id);

    // Act
    var all = (await Charges(db).ListUnresolved(DateTime.UtcNow.AddHours(-1), 100000)).SuccessOrDefault()!;

    // Assert
    all.Should().NotContain(x => x.Charge.Id == oc.Id, "capture-owned holds are filtered before the limit");
    all.Should().Contain(x => x.Charge.Id == sc.Id);
  }

  [Fact]
  public async Task AChargeThatBacksOffIsNotListedAgainUntilItsTimeComes()
  {
    // Arrange
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var id = await NewBooking(db, f, UniqueDate(), PaymentMethod.Card);
    var card = await ActiveCard(db, f);
    var c = (await Charges(db).OpenAuthorizing(id, card.Id, f.UserId, 10m)).SuccessOrDefault()!;
    await Charges(db).Transition(c.Id, CardChargeState.Authorizing, CardChargeState.Unknown, "int_" + Guid.NewGuid().ToString("N"));
    await db.Database.ExecuteSqlRawAsync("UPDATE \"CardCharges\" SET \"UpdatedAt\" = NOW() - interval '2 hours' WHERE \"Id\" = {0}", c.Id);
    var cutoff = DateTime.UtcNow.AddHours(-1);
    (await Charges(db).ListUnresolved(cutoff, 100000)).SuccessOrDefault()!.Should().Contain(x => x.Charge.Id == c.Id);

    // Act
    await Charges(db).Backoff(c.Id);

    // Assert
    (await Charges(db).ListUnresolved(cutoff, 100000)).SuccessOrDefault()!.Should().NotContain(x => x.Charge.Id == c.Id);
    await db.Database.ExecuteSqlRawAsync("UPDATE \"CardCharges\" SET \"NextAttemptAt\" = NOW() - interval '1 minute' WHERE \"Id\" = {0}", c.Id);
    (await Charges(db).ListUnresolved(cutoff, 100000)).SuccessOrDefault()!.Should().Contain(x => x.Charge.Id == c.Id);
  }

  [Fact]
  public async Task ASetupStartedWhileAWipeIsInFlightCannotSurviveIt()
  {
    // Arrange
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var card = await ActiveCard(db, f);

    Task<Result<SavedCard?>> setup;
    using (var scope = Wipe())
    {
      await using var wdb = NewDb();
      (await new CardWipeGuard(wdb, TimeProvider.System, NullLogger<CardWipeGuard>.Instance).SettleForWipe(f.UserId)).IsSuccess().Should().BeTrue();
      await wdb.Database.ExecuteSqlRawAsync("UPDATE \"Users\" SET \"WipedAt\" = NOW() WHERE \"Id\" = {0}", f.UserId);
      // Act
      setup = Task.Run(async () =>
      {
        await using var sdb = NewDb();
        return await new CardRepository(sdb, TimeProvider.System, NullLogger<CardRepository>.Instance)
          .TryCreatePending(f.UserId, DateTime.UtcNow.AddDays(-1), 100, "ref_" + Guid.NewGuid().ToString("N"), "int_" + Guid.NewGuid().ToString("N"));
      });
      await Task.Delay(700); // the setup is waiting on the erasure's user-row lock
      scope.Complete();
    }

    // Assert
    (await setup).IsFailure().Should().BeTrue("a wiped account cannot start a card setup");
    await using var check = NewDb();
    (await check.SavedCards.CountAsync(x => x.UserId == f.UserId && x.Status == 0)).Should().Be(0);
  }

  [Fact]
  public async Task AWipeRacingASetupThatCommittedFirstFailsAndRollsBack()
  {
    // Arrange
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var card = await ActiveCard(db, f);

    Task<Result<Unit>> wipe;
    var setupRepoDb = NewDb();
    // the setup's transaction commits while the erasure already holds its snapshot
    using (var scope = Wipe())
    {
      await using var wdb = NewDb();
      await wdb.Database.ExecuteSqlRawAsync("SELECT 1");
      using (new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled))
        (await new CardRepository(setupRepoDb, TimeProvider.System, NullLogger<CardRepository>.Instance)
          .TryCreatePending(f.UserId, DateTime.UtcNow.AddDays(-1), 100, "ref_" + Guid.NewGuid().ToString("N"), "int_" + Guid.NewGuid().ToString("N"))).IsSuccess().Should().BeTrue();
      // Act
      wipe = Task.FromResult(await new CardWipeGuard(wdb, TimeProvider.System, NullLogger<CardWipeGuard>.Instance).SettleForWipe(f.UserId));
    }

    // Assert
    (await wipe).IsFailure().Should().BeTrue("the erasure's snapshot predates the setup: it must fail, not miss it");
    await using var check = NewDb();
    (await check.SavedCards.AsNoTracking().SingleAsync(x => x.Id == card.Id)).Status.Should().Be((byte)SavedCardStatus.Active);
    await setupRepoDb.DisposeAsync();
  }

  [Fact]
  public async Task TicketDeletionJobsAreQueuedWithTheCommitAndRetriedUntilTheStorageConfirms()
  {
    // Arrange
    if (Conn == null)
      return;
    var storage = new FlakyStorage();
    await using var db = NewDb();
    await PgMigrate.Once(db);
    var jobs = new App.Modules.Bookings.Data.TicketDeletionJobs(db, storage, TimeProvider.System, NullLogger<App.Modules.Bookings.Data.TicketDeletionJobs>.Instance);
    var key = "bookings/" + Guid.NewGuid().ToString("N") + ".pdf";

    // rolled back with the erasure: nothing queued, nothing removed
    // Act
    using (var scope = Wipe())
    {
      await using var jdb = NewDb();
      var inTx = new App.Modules.Bookings.Data.TicketDeletionJobs(jdb, storage, TimeProvider.System, NullLogger<App.Modules.Bookings.Data.TicketDeletionJobs>.Instance);
      (await inTx.Enqueue([key])).IsSuccess().Should().BeTrue();
    }
    await using var check = NewDb();
    // Assert
    (await check.TicketDeletionJobs.CountAsync(j => j.ObjectKey == key)).Should().Be(0);

    // committed: queued; a storage outage keeps it, the next drain removes it
    // Act
    (await jobs.Enqueue([key, key])).IsSuccess().Should().BeTrue();
    // Assert
    (await check.TicketDeletionJobs.CountAsync(j => j.ObjectKey == key)).Should().Be(1, "idempotent per key");
    storage.Down = true;
    await jobs.Drain(100000);
    storage.Removed.Should().NotContain(key);
    (await check.TicketDeletionJobs.AsNoTracking().SingleAsync(j => j.ObjectKey == key)).DoneAt.Should().BeNull();
    storage.Down = false;
    // the back-off elapses
    await db.Database.ExecuteSqlRawAsync("UPDATE \"TicketDeletionJobs\" SET \"NextAttemptAt\" = NOW() - interval '1 minute' WHERE \"ObjectKey\" = {0}", key);
    await jobs.Drain(100000);
    storage.Removed.Should().Contain(key);
    (await check.TicketDeletionJobs.AsNoTracking().SingleAsync(j => j.ObjectKey == key)).DoneAt.Should().NotBeNull();
  }

  [Fact]
  public async Task PersistentlyFailingTicketDeletionsBackOffAndNeverBlockNewerJobs()
  {
    // Arrange
    if (Conn == null)
      return;
    var storage = new FlakyStorage();
    await using var db = NewDb();
    await PgMigrate.Once(db);
    var jobs = new App.Modules.Bookings.Data.TicketDeletionJobs(db, storage, TimeProvider.System, NullLogger<App.Modules.Bookings.Data.TicketDeletionJobs>.Instance);
    var bad = Enumerable.Range(0, 3).Select(_ => "bookings/bad-" + Guid.NewGuid().ToString("N") + ".pdf").ToArray();
    foreach (var b in bad)
      storage.FailKeys.Add(b);
    await jobs.Enqueue(bad);
    // the failing ones are the OLDEST
    await db.Database.ExecuteSqlRawAsync("UPDATE \"TicketDeletionJobs\" SET \"CreatedAt\" = NOW() - interval '1 day' WHERE \"ObjectKey\" LIKE 'bookings/bad-%' AND \"DoneAt\" IS NULL");
    var fresh = "bookings/fresh-" + Guid.NewGuid().ToString("N") + ".pdf";
    await jobs.Enqueue([fresh]);

    // a page as big as the failing set: they fail, back off ...
    // Act
    await jobs.Drain(3);
    // Assert
    storage.Removed.Should().NotContain(fresh, "the failing jobs filled the first page");
    // ... so the NEXT pass reaches the newer job instead of retrying the same failures
    // Act
    for (var pass = 0; pass < 20 && !storage.Removed.Contains(fresh); pass++)
      await jobs.Drain(3);
    // Assert
    storage.Removed.Should().Contain(fresh);
    await using var check = NewDb();
    (await check.TicketDeletionJobs.AsNoTracking().Where(j => bad.Contains(j.ObjectKey)).AllAsync(j => j.DoneAt == null && j.NextAttemptAt > DateTime.UtcNow)).Should().BeTrue();
  }

  [Fact]
  public async Task ABookingCannotBeCreatedForAWipedUserNorCommitAlongsideAWipe()
  {
    // Arrange
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var card = await ActiveCard(db, f);
    var seed = await NewBooking(db, f, UniqueDate(), PaymentMethod.Card);
    var record = (await Bookings(db).Get(null, seed)).SuccessOrDefault()!;
    var tx = new TransactionData { Id = Guid.NewGuid(), CreatedAt = DateTime.UtcNow, Name = "t", Description = "t", TransactionType = 16, Amount = 10m, From = "a", To = "b", WalletId = f.WalletId };
    db.Transactions.Add(tx);
    await db.SaveChangesAsync();

    Task<Result<Domain.Booking.BookingPrincipal>> create;
    using (var scope = Wipe())
    {
      await using var wdb = NewDb();
      // Act
      (await new CardWipeGuard(wdb, TimeProvider.System, NullLogger<CardWipeGuard>.Instance).SettleForWipe(f.UserId)).IsSuccess().Should().BeTrue();
      await wdb.Database.ExecuteSqlRawAsync("UPDATE \"Users\" SET \"WipedAt\" = NOW() WHERE \"Id\" = {0}", f.UserId);
      create = Task.Run(async () =>
      {
        await using var cdb = NewDb();
        return await Bookings(cdb).Create(f.UserId, tx.Id, record.Principal.Record, null, PaymentMethod.Card);
      });
      await Task.Delay(700); // the purchase is waiting on the erasure's user-row lock
      scope.Complete();
    }

    // Assert
    (await create).IsFailure().Should().BeTrue("no booking with passenger data may be created after a wipe");
    await using var check = NewDb();
    (await check.Bookings.CountAsync(x => x.TransactionId == tx.Id)).Should().Be(0);
  }

  [Fact]
  public async Task WipeRevokesEveryConsentTheUserEverPutOnASetupIncludingOnesStillPending()
  {
    // Arrange
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var card = await ActiveCard(db, f); // consent 1: activated
    // a second setup whose consent Airwallex verified but zinc never activated: only its id was remembered
    var repo = new CardRepository(db, TimeProvider.System, NullLogger<CardRepository>.Instance);
    var pending = (await repo.TryCreatePending(f.UserId, DateTime.UtcNow.AddDays(-1), 100, "ref_" + Guid.NewGuid().ToString("N"), "int_" + Guid.NewGuid().ToString("N"))).SuccessOrDefault()!;
    var strayConsent = "cst_" + Guid.NewGuid().ToString("N");
    await repo.ResolveConsent(new ConsentClaim { UserId = f.UserId, ConsentId = strayConsent, SetupId = pending.Id, Verdict = ConsentVerdict.Pending });

    // Act
    using (var scope = Wipe())
    {
      await using var wdb = NewDb();
      (await new CardWipeGuard(wdb, TimeProvider.System, NullLogger<CardWipeGuard>.Instance).SettleForWipe(f.UserId)).IsSuccess().Should().BeTrue();
      scope.Complete();
    }

    // Assert
    await using var check = NewDb();
    var queued = await check.ConsentDisableJobs.AsNoTracking().Select(j => j.ConsentId).ToListAsync();
    queued.Should().Contain(card.ConsentId!).And.Contain(strayConsent);
    (await check.SavedCards.AsNoTracking().SingleAsync(x => x.Id == pending.Id)).Status.Should().Be((byte)SavedCardStatus.Failed);
  }

  [Fact]
  public async Task WipeScrubsTheLedgerByWhatTheRowsAreNotByMatchingNames()
  {
    // Arrange
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var id = await NewBooking(db, f, UniqueDate(), PaymentMethod.Wallet);
    // a ONE-character name, and a booking snapshot that no longer matches the ledger text
    await db.Database.ExecuteSqlRawAsync("UPDATE \"Bookings\" SET \"Passenger_FullName\" = 'X' WHERE \"Id\" = {0}", id);
    await db.Database.ExecuteSqlRawAsync("UPDATE \"Transactions\" SET \"Description\" = 'Purchased for ''Somebody Else'' ok' WHERE \"WalletId\" = {0}", f.WalletId);
    foreach (var t in new[] { 15, 16 })
      await db.Database.ExecuteSqlRawAsync(
        "INSERT INTO \"Transactions\" (\"Id\",\"CreatedAt\",\"Name\",\"Description\",\"TransactionType\",\"Amount\",\"From\",\"To\",\"WalletId\") VALUES ({0}, NOW(), 'n', 'fee for ''Somebody Else''', {1}, 1, 'a', 'b', {2})",
        Guid.NewGuid(), t, f.WalletId);
    var deposit = Guid.NewGuid();
    await db.Database.ExecuteSqlRawAsync(
      "INSERT INTO \"Transactions\" (\"Id\",\"CreatedAt\",\"Name\",\"Description\",\"TransactionType\",\"Amount\",\"From\",\"To\",\"WalletId\") VALUES ({0}, NOW(), 'n', 'top up', 5, 1, 'a', 'b', {1})",
      deposit, f.WalletId);
    var other = await NewUser(db);
    await NewBooking(db, other, UniqueDate(), PaymentMethod.Wallet);
    await db.Database.ExecuteSqlRawAsync("UPDATE \"Transactions\" SET \"Description\" = 'Purchased for ''Keep Me'' ok' WHERE \"WalletId\" = {0}", other.WalletId);

    // Act
    await Bookings(db).WipePersonalData(f.UserId);

    // Assert
    await using var check = NewDb();
    var mine = await check.Transactions.AsNoTracking().Where(t => t.WalletId == f.WalletId && t.Id != deposit).Select(t => t.Description).ToListAsync();
    mine.Should().OnlyContain(d => !d.Contains("Somebody") && d.Contains("erased"));
    (await check.Transactions.AsNoTracking().SingleAsync(t => t.Id == deposit)).Description.Should().Be("top up");
    (await check.Transactions.AsNoTracking().Where(t => t.WalletId == other.WalletId).Select(t => t.Description).SingleAsync()).Should().Contain("Keep Me");
  }

  [Fact]
  public async Task AWebhookRacingTheRealWipeIsRevokedAndNoCardSurvives()
  {
    // Arrange
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var repo = new CardRepository(db, TimeProvider.System, NullLogger<CardRepository>.Instance);
    var setup = (await repo.TryCreatePending(f.UserId, DateTime.UtcNow.AddDays(-1), 100, "ref_" + Guid.NewGuid().ToString("N"), "int_" + Guid.NewGuid().ToString("N"))).SuccessOrDefault()!;
    var consent = "cst_" + Guid.NewGuid().ToString("N");

    Task<Result<ConsentResolution>> hook;
    // Act
    using (var scope = Wipe())
    {
      await using var wdb = NewDb();
      (await new CardWipeGuard(wdb, TimeProvider.System, NullLogger<CardWipeGuard>.Instance).SettleForWipe(f.UserId)).IsSuccess().Should().BeTrue();
      await wdb.Database.ExecuteSqlRawAsync("UPDATE \"Users\" SET \"WipedAt\" = NOW() WHERE \"Id\" = {0}", f.UserId);
      hook = Task.Run(async () =>
      {
        using var _own = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
        await using var hdb = NewDb();
        return await new CardRepository(hdb, TimeProvider.System, NullLogger<CardRepository>.Instance)
          .ResolveConsent(new ConsentClaim { UserId = f.UserId, ConsentId = consent, SetupRef = setup.SetupRef, Verdict = ConsentVerdict.Verified, Card = new VerifiedCard { ConsentId = consent } });
      });
      await Task.Delay(700);
      hook.IsCompleted.Should().BeFalse();
      scope.Complete();
    }

    // Assert
    (await hook).SuccessOrDefault()!.Outcome.Should().Be(ConsentOutcome.UserGone);
    await using var check = NewDb();
    (await check.ConsentDisableJobs.CountAsync(j => j.ConsentId == consent)).Should().Be(1);
    (await check.SavedCards.CountAsync(x => x.UserId == f.UserId && (x.Status == 1 || x.Status == 2))).Should().Be(0);
  }

  [Fact]
  public async Task WipeRevokesEveryConsentSeenOnTheSetupNotJustTheLastOne()
  {
    // Arrange
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var repo = new CardRepository(db, TimeProvider.System, NullLogger<CardRepository>.Instance);
    var setup = (await repo.TryCreatePending(f.UserId, DateTime.UtcNow.AddDays(-1), 100, "ref_" + Guid.NewGuid().ToString("N"), "int_" + Guid.NewGuid().ToString("N"))).SuccessOrDefault()!;
    var ids = new[] { "cst_" + Guid.NewGuid().ToString("N"), "cst_" + Guid.NewGuid().ToString("N") };
    foreach (var id in ids)
      await repo.ResolveConsent(new ConsentClaim { UserId = f.UserId, ConsentId = id, SetupRef = setup.SetupRef, Verdict = ConsentVerdict.Pending, ReadAt = DateTime.UtcNow });

    // Act
    using (var scope = Wipe())
    {
      await using var wdb = NewDb();
      (await new CardWipeGuard(wdb, TimeProvider.System, NullLogger<CardWipeGuard>.Instance).SettleForWipe(f.UserId)).IsSuccess().Should().BeTrue();
      scope.Complete();
    }

    // Assert
    await using var check = NewDb();
    (await check.ConsentDisableJobs.Where(j => ids.Contains(j.ConsentId)).CountAsync()).Should().Be(2);
  }

  [Fact]
  public async Task ADisabledConsentMakesTheCardInvalidAndPausesItsBookings()
  {
    // Arrange
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var date = UniqueDate();
    var id = await NewBooking(db, f, date, PaymentMethod.Card);
    var card = await ActiveCard(db, f);
    (await Reserve(date)).Should().Be(id);
    var repo = new CardRepository(db, TimeProvider.System, NullLogger<CardRepository>.Instance);

    // Act
    var res = await repo.ResolveConsent(new ConsentClaim { UserId = f.UserId, ConsentId = card.ConsentId!, Verdict = ConsentVerdict.Rejected, Disabled = true, ReadAt = DateTime.UtcNow });

    // Assert
    res.SuccessOrDefault()!.Outcome.Should().Be(ConsentOutcome.Disabled);
    (await Reserve(date)).Should().BeNull("the card is Invalid: its bookings are paused");
  }

  [Fact]
  public async Task AHoldCannotBeAdoptedWhileTheCardIsBeingInvalidatedUnderTheUserLock()
  {
    // Arrange
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var id = await NewBooking(db, f, UniqueDate(), PaymentMethod.Card);
    var card = await ActiveCard(db, f);
    var c = (await Charges(db).OpenAuthorizing(id, card.Id, f.UserId, 10m)).SuccessOrDefault()!;

    Task<Result<bool>> adopt;
    await using (var conn = new Npgsql.NpgsqlConnection(Conn))
    {
      await conn.OpenAsync();
      await using var tx = await conn.BeginTransactionAsync();
      // the disabled-consent handler holds the user lock and has made the card Invalid, uncommitted
      await using (var cmd = new Npgsql.NpgsqlCommand("UPDATE \"Users\" SET \"Id\" = \"Id\" WHERE \"Id\" = @u; UPDATE \"SavedCards\" SET \"Status\" = 2 WHERE \"Id\" = @c", conn, tx))
      {
        cmd.Parameters.AddWithValue("u", f.UserId);
        cmd.Parameters.AddWithValue("c", card.Id);
        await cmd.ExecuteNonQueryAsync();
      }
      // Act
      adopt = Task.Run(async () =>
      {
        await using var adb = NewDb();
        return await Charges(adb).AuthorizeAndStartBuying(c.Id, id, "int_" + Guid.NewGuid().ToString("N"));
      });
      await Task.Delay(700);
      adopt.IsCompleted.Should().BeFalse("adoption waits for the user lock");
      await tx.CommitAsync();
    }

    // Assert
    (await adopt).SuccessOrDefault().Should().BeFalse("the card is no longer Active once the lock is released");
    await using var check = NewDb();
    (await check.Bookings.AsNoTracking().SingleAsync(x => x.Id == id)).Status.Should().Be((byte)BookStatus.Pending);
  }

  [Fact]
  public async Task ANewTicketReferenceCannotBeWrittenForAWipedUserNorCommitAlongsideAWipe()
  {
    // Arrange
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var id = await NewBooking(db, f, UniqueDate(), PaymentMethod.Card);
    var principal = (await Bookings(db).Get(null, id)).SuccessOrDefault()!.Principal;

    // Act
    // a live user: the reference is written
    // Assert
    (await Bookings(db).Update(null, id, null, null, principal.Complete with { Ticket = "bookings/ok.pdf" })).IsSuccess().Should().BeTrue();

    // Arrange
    // the erasure holds the user row; the repair waits, then is refused
    Task<Result<BookingPrincipal?>> attach;
    using (var scope = Wipe())
    {
      await using var wdb = NewDb();
      (await new CardWipeGuard(wdb, TimeProvider.System, NullLogger<CardWipeGuard>.Instance).SettleForWipe(f.UserId)).IsSuccess().Should().BeTrue();
      await wdb.Database.ExecuteSqlRawAsync("UPDATE \"Users\" SET \"WipedAt\" = NOW() WHERE \"Id\" = {0}", f.UserId);
      // Act
      attach = Task.Run(async () =>
      {
        using var _own = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
        await using var adb = NewDb();
        return await Bookings(adb).Update(null, id, null, null, principal.Complete with { Ticket = "bookings/late.pdf" });
      });
      await Task.Delay(700);
      attach.IsCompleted.Should().BeFalse("it waits for the erasure's lock");
      scope.Complete();
    }

    // Assert
    (await attach).IsFailure().Should().BeTrue("no PDF reference may appear after a wipe");
    await using var check = NewDb();
    (await check.Bookings.AsNoTracking().SingleAsync(x => x.Id == id)).Ticket.Should().NotBe("bookings/late.pdf");
  }

  [Fact]
  public async Task ReplacingATicketQueuesTheOldObjectInTheSameTransaction()
  {
    // Arrange
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var id = await NewBooking(db, f, UniqueDate(), PaymentMethod.Card);
    var p = (await Bookings(db).Get(null, id)).SuccessOrDefault()!.Principal;
    var first = "bookings/old-" + Guid.NewGuid().ToString("N") + ".pdf";
    var second = "bookings/new-" + Guid.NewGuid().ToString("N") + ".pdf";
    // Act
    await Bookings(db).Update(null, id, null, null, p.Complete with { Ticket = first });
    await using var check = NewDb();
    // Assert
    (await check.TicketDeletionJobs.CountAsync(j => j.ObjectKey == first)).Should().Be(0, "nothing replaced yet");

    // Arrange
    // rolled back: neither the reference nor the job changes
    using (var scope = Wipe())
    {
      await using var rdb = NewDb();
      // Act
      await Bookings(rdb).Update(null, id, null, null, p.Complete with { Ticket = second });
    }
    // Assert
    (await check.TicketDeletionJobs.CountAsync(j => j.ObjectKey == first)).Should().Be(0);

    // Arrange
    // committed: the old object is queued with the change
    // Act
    await Bookings(db).Update(null, id, null, null, p.Complete with { Ticket = second });
    // Assert
    (await check.TicketDeletionJobs.CountAsync(j => j.ObjectKey == first)).Should().Be(1);
    (await check.Bookings.AsNoTracking().SingleAsync(x => x.Id == id)).Ticket.Should().Be(second);
  }

  [Fact]
  public async Task AnUploadWhoseWriteWasRefusedIsDeletedAfterTheGraceButAReferencedOneNever()
  {
    // Arrange
    if (Conn == null)
      return;
    var storage = new FlakyStorage();
    await using var db = NewDb();
    await PgMigrate.Once(db);
    var f = await NewUser(db);
    var id = await NewBooking(db, f, UniqueDate(), PaymentMethod.Card);
    var p = (await Bookings(db).Get(null, id)).SuccessOrDefault()!.Principal;
    var jobs = new App.Modules.Bookings.Data.TicketDeletionJobs(db, storage, TimeProvider.System, NullLogger<App.Modules.Bookings.Data.TicketDeletionJobs>.Instance);
    var orphan = "bookings/orphan-" + Guid.NewGuid().ToString("N") + ".pdf";
    var kept = "bookings/kept-" + Guid.NewGuid().ToString("N") + ".pdf";
    await jobs.EnqueueOrphanCandidate(orphan, TimeSpan.FromMinutes(15));
    await jobs.EnqueueOrphanCandidate(kept, TimeSpan.FromMinutes(15));
    await Bookings(db).Update(null, id, null, null, p.Complete with { Ticket = kept });

    // Act
    for (var i = 0; i < 5; i++)
      await jobs.Drain(100000);
    // Assert
    storage.Removed.Should().NotContain([orphan, kept], "inside the grace period nothing is touched");

    // Act
    await db.Database.ExecuteSqlRawAsync("UPDATE \"TicketDeletionJobs\" SET \"NextAttemptAt\" = NOW() - interval '1 minute' WHERE \"ObjectKey\" IN ({0}, {1})", orphan, kept);
    for (var i = 0; i < 5; i++)
      await jobs.Drain(100000);

    // Assert
    storage.Removed.Should().Contain(orphan);
    storage.Removed.Should().NotContain(kept, "a booking points at it");
  }

  [Fact]
  public async Task AnErasedAccountsBookingsAreNotOnTheTicketRepairWorklist()
  {
    // Arrange
    if (Conn == null)
      return;
    await using var db = NewDb();
    var live = await NewUser(db);
    var gone = await NewUser(db);
    var liveId = await NewBooking(db, live, UniqueDate(), PaymentMethod.Card);
    var goneId = await NewBooking(db, gone, UniqueDate(), PaymentMethod.Card);
    await db.Database.ExecuteSqlRawAsync("UPDATE \"Bookings\" SET \"Status\" = {0}, \"Ticket\" = NULL WHERE \"Id\" IN ({1}, {2})", (byte)BookStatus.Completed, liveId, goneId);
    await db.Database.ExecuteSqlRawAsync("UPDATE \"Users\" SET \"WipedAt\" = NOW() WHERE \"Id\" = {0}", gone.UserId);

    // Act
    var found = (await Bookings(db).Search(new BookingSearch { MissingTicket = true, Limit = 100000 })).SuccessOrDefault()!.Select(b => b.Id).ToList();

    // Assert
    found.Should().Contain(liveId);
    found.Should().NotContain(goneId);
  }

  [Fact]
  public async Task ATicketObjectIsDeletedAfterItsReferenceIsRemovedWhateverItsJobHistory()
  {
    // Arrange
    if (Conn == null)
      return;
    var storage = new FlakyStorage();
    await using var db = NewDb();
    await PgMigrate.Once(db);
    var f = await NewUser(db);
    var id = await NewBooking(db, f, UniqueDate(), PaymentMethod.Card);
    var p = (await Bookings(db).Get(null, id)).SuccessOrDefault()!.Principal;
    var jobs = new App.Modules.Bookings.Data.TicketDeletionJobs(db, storage, TimeProvider.System, NullLogger<App.Modules.Bookings.Data.TicketDeletionJobs>.Instance);
    await using var check = NewDb();
    var a = "bookings/a-" + Guid.NewGuid().ToString("N") + ".pdf";
    var b = "bookings/b-" + Guid.NewGuid().ToString("N") + ".pdf";
    async Task Due(string key) =>
      await db.Database.ExecuteSqlRawAsync("UPDATE \"TicketDeletionJobs\" SET \"NextAttemptAt\" = NOW() - interval '1 minute' WHERE \"ObjectKey\" = {0} AND \"DoneAt\" IS NULL", key);
    async Task DrainAll()
    {
      for (var i = 0; i < 5; i++)
        await jobs.Drain(100000);
    }

    // Act
    // 1. uploaded (candidate), the booking write committed: the grace passes, the object is kept
    await jobs.EnqueueOrphanCandidate(a, TimeSpan.FromMinutes(15));
    await Bookings(db).Update(null, id, null, null, p.Complete with { Ticket = a });
    await Due(a);
    await DrainAll();
    // Assert
    storage.Removed.Should().NotContain(a);
    (await check.TicketDeletionJobs.CountAsync(j => j.ObjectKey == a)).Should().Be(0, "a used candidate leaves no done row behind");

    // 2. replaced by b (also a candidate first): a is reopened and deleted, b is kept
    // Act
    await jobs.EnqueueOrphanCandidate(b, TimeSpan.FromMinutes(15));
    await Bookings(db).Update(null, id, null, null, p.Complete with { Ticket = b });
    await DrainAll();
    // Assert
    storage.Removed.Should().Contain(a);
    storage.Removed.Should().NotContain(b);
    await Due(b);
    await DrainAll();
    storage.Removed.Should().NotContain(b, "still referenced");

    // 3. a stale DONE job for b (e.g. from an earlier lifecycle) is reopened by the wipe
    // Act
    await db.Database.ExecuteSqlRawAsync("INSERT INTO \"TicketDeletionJobs\" (\"Id\",\"ObjectKey\",\"Attempts\",\"Generation\",\"CreatedAt\",\"DoneAt\") VALUES ({0}, {1}, 0, 0, NOW(), NOW())", Guid.NewGuid(), b);
    await Bookings(db).WipePersonalData(f.UserId);
    await jobs.Enqueue([b]);
    await DrainAll();
    // Assert
    storage.Removed.Should().Contain(b, "the wipe reopened the existing job");
  }

  [Fact]
  public async Task AReopenBetweenTheDrainsReadAndItsDecisionAlwaysWins()
  {
    // Arrange
    if (Conn == null)
      return;
    var storage = new FlakyStorage();
    await using var db = NewDb();
    await PgMigrate.Once(db);
    var f = await NewUser(db);
    var id = await NewBooking(db, f, UniqueDate(), PaymentMethod.Card);
    var p = (await Bookings(db).Get(null, id)).SuccessOrDefault()!.Principal;
    var a = "bookings/a-" + Guid.NewGuid().ToString("N") + ".pdf";
    var b = "bookings/b-" + Guid.NewGuid().ToString("N") + ".pdf";
    await using var drainDb = NewDb();
    var drainJobs = new App.Modules.Bookings.Data.TicketDeletionJobs(drainDb, storage, TimeProvider.System, NullLogger<App.Modules.Bookings.Data.TicketDeletionJobs>.Instance);
    await using var other = NewDb();
    var jobs = new App.Modules.Bookings.Data.TicketDeletionJobs(other, storage, TimeProvider.System, NullLogger<App.Modules.Bookings.Data.TicketDeletionJobs>.Instance);

    // a is a used candidate (referenced by the booking) and due
    // Act
    await jobs.EnqueueOrphanCandidate(a, TimeSpan.FromMinutes(15));
    await Bookings(db).Update(null, id, null, null, p.Complete with { Ticket = a });
    await db.Database.ExecuteSqlRawAsync("UPDATE \"TicketDeletionJobs\" SET \"NextAttemptAt\" = NOW() - interval '1 minute' WHERE \"ObjectKey\" = {0}", a);

    // the drain READS the job (generation 0, a is still referenced) and stops at the barrier ...
    var read = new TaskCompletionSource();
    var go = new TaskCompletionSource();
    drainJobs.AfterRead = async j =>
    {
      if (j.ObjectKey != a)
        return;
      read.TrySetResult();
      await go.Task;
    };
    var drain = Task.Run(() => drainJobs.Drain(100000));
    await read.Task.WaitAsync(TimeSpan.FromSeconds(20));

    // ... the replacement removes the reference and reopens the job meanwhile ...
    await Bookings(db).Update(null, id, null, null, p.Complete with { Ticket = b });
    go.SetResult();
    await drain;

    // ... so the stale decision changed nothing: the job is alive and the PDF is deleted
    await using var check = NewDb();
    // Assert
    var job = await check.TicketDeletionJobs.AsNoTracking().SingleOrDefaultAsync(j => j.ObjectKey == a);
    job.Should().NotBeNull("the drain's stale drop must not delete a reopened job");
    drainJobs.AfterRead = null;
    for (var i = 0; i < 3; i++)
      await drainJobs.Drain(100000);
    storage.Removed.Should().Contain(a);
    (await check.TicketDeletionJobs.AsNoTracking().SingleAsync(j => j.ObjectKey == a)).DoneAt.Should().NotBeNull();
  }

  [Fact]
  public async Task AReplacementRacingTheDrainsDropNeverLosesTheJobInEitherOrder()
  {
    // Arrange
    if (Conn == null)
      return;
    var storage = new FlakyStorage();
    await using var db = NewDb();
    await PgMigrate.Once(db);
    var f = await NewUser(db);
    var id = await NewBooking(db, f, UniqueDate(), PaymentMethod.Card);
    var p = (await Bookings(db).Get(null, id)).SuccessOrDefault()!.Principal;
    await using var check = NewDb();
    var current = "bookings/start-" + Guid.NewGuid().ToString("N") + ".pdf";
    await Bookings(db).Update(null, id, null, null, p.Complete with { Ticket = current });

    // Act
    for (var i = 0; i < 12; i++)
    {
      var next = "bookings/n" + i + "-" + Guid.NewGuid().ToString("N") + ".pdf";
      var seed = new App.Modules.Bookings.Data.TicketDeletionJobs(db, storage, TimeProvider.System, NullLogger<App.Modules.Bookings.Data.TicketDeletionJobs>.Instance);
      // the used candidate of the CURRENT object, due
      await seed.EnqueueOrphanCandidate(current, TimeSpan.FromMinutes(15));
      await db.Database.ExecuteSqlRawAsync("UPDATE \"TicketDeletionJobs\" SET \"NextAttemptAt\" = NOW() - interval '1 minute', \"DoneAt\" = NULL WHERE \"ObjectKey\" = {0}", current);
      var old = current;

      var drain = Task.Run(async () =>
      {
        await using var ddb = NewDb();
        await new App.Modules.Bookings.Data.TicketDeletionJobs(ddb, storage, TimeProvider.System, NullLogger<App.Modules.Bookings.Data.TicketDeletionJobs>.Instance).Drain(100000);
      });
      var replace = Task.Run(async () =>
      {
        await using var rdb = NewDb();
        await Bookings(rdb).Update(null, id, null, null, p.Complete with { Ticket = next });
      });
      await Task.WhenAll(drain, replace);

      // Assert
      // whichever statement ran first, the replaced object still has a job (pending, or done once deleted)
      var job = await check.TicketDeletionJobs.AsNoTracking().SingleOrDefaultAsync(j => j.ObjectKey == old);
      job.Should().NotBeNull($"iteration {i}: the job of the replaced object must exist");
      current = next;
    }

    // and every replaced object ends up deleted
    // Act
    var drainAll = new App.Modules.Bookings.Data.TicketDeletionJobs(db, storage, TimeProvider.System, NullLogger<App.Modules.Bookings.Data.TicketDeletionJobs>.Instance);
    for (var i = 0; i < 5; i++)
      await drainAll.Drain(100000);
    // Assert
    storage.Removed.Should().NotContain(current, "the live object is never deleted");
    storage.Removed.Count(k => k.StartsWith("bookings/n") || k.StartsWith("bookings/start")).Should().BeGreaterThanOrEqualTo(12);
  }

  private sealed class FlakyStorage : IBookingStorage
  {
    public bool Down;
    public readonly HashSet<string> FailKeys = [];
    public readonly List<string> Removed = [];

    public Task<Result<Unit>> Remove(string key)
    {
      if (this.Down || this.FailKeys.Contains(key))
        return Task.FromResult((Result<Unit>)new InvalidOperationException("storage down"));
      this.Removed.Add(key);
      return Task.FromResult(new Unit().ToResult());
    }

    public Task<Result<string>> Save(Stream stream) => throw new NotImplementedException();

    public Task<Result<string>> Get(string key) => throw new NotImplementedException();

    public Task<Result<bool>> Exists(string key) => throw new NotImplementedException();
  }
}
