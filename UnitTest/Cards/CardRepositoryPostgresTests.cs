using App.Modules.Cards.Data;
using App.Modules.Users.Data;
using App.StartUp.Database;
using App.StartUp.Options;
using Domain.Card;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace UnitTest.Cards;

// The SQL half of CARD-V1 section 2.3, against a REAL Postgres: the migration
// applies, one-current-card-per-user is enforced by the partial unique index,
// and the guarded reactivate / activate statements hold under concurrency.
//
// Opt-in: set ZINC_TEST_PG="Host=127.0.0.1;Port=15439;Database=wp4;Username=wp4;Password=..."
// (a throwaway database; the tests migrate it and use unique user ids). Without
// it every test returns immediately, so plain `dotnet test` needs no database.
public class CardRepositoryPostgresTests
{
  private static readonly string? Conn = Environment.GetEnvironmentVariable("ZINC_TEST_PG");

  private sealed class Monitor(Dictionary<string, DatabaseOption> v)
    : IOptionsMonitor<Dictionary<string, DatabaseOption>>
  {
    public Dictionary<string, DatabaseOption> CurrentValue => v;

    public Dictionary<string, DatabaseOption> Get(string? name) => v;

    public IDisposable? OnChange(Action<Dictionary<string, DatabaseOption>, string?> listener) => null;
  }

  private static Dictionary<string, string> Parts() =>
    Conn!
      .Split(';', StringSplitOptions.RemoveEmptyEntries)
      .Select(p => p.Split('=', 2))
      .ToDictionary(p => p[0].Trim(), p => p[1].Trim(), StringComparer.OrdinalIgnoreCase);

  private static MainDbContext NewDb()
  {
    var p = Parts();
    var o = new Dictionary<string, DatabaseOption>
    {
      [MainDbContext.Key] = new()
      {
        Host = p["Host"],
        Port = int.Parse(p["Port"]),
        Database = p["Database"],
        User = p["Username"],
        Password = p["Password"],
      },
    };
    return new MainDbContext(new Monitor(o), NullLoggerFactory.Instance);
  }

  private static async Task<string> NewUser()
  {
    await using var db = NewDb();
    await PgMigrate.Once(db);
    var id = "u_" + Guid.NewGuid().ToString("N");
    db.Users.Add(new UserData { Id = id, Username = id });
    await db.SaveChangesAsync();
    return id;
  }

  private static (CardRepository repo, MainDbContext db) Repo(TimeProvider? clock = null)
  {
    var db = NewDb();
    return (new CardRepository(db, clock ?? TimeProvider.System, NullLogger<CardRepository>.Instance), db);
  }

  private static VerifiedCard Verified(string consent, string last4 = "4242") =>
    new()
    {
      ConsentId = consent,
      PaymentMethodId = "mtd_" + consent,
      Brand = "visa",
      Last4 = last4,
      ExpMonth = 12,
      ExpYear = 2030,
      ThreeDsResult = "AUTHENTICATED",
    };

  private static string Cst() => "cst_" + Guid.NewGuid().ToString("N");

  [Fact]
  public async Task MigrationsApplyAndTheCardTablesExist()
  {
    if (Conn == null)
      return;
    await using var db = NewDb();
    await PgMigrate.Once(db);
    (await db.Database.GetAppliedMigrationsAsync()).Should().Contain(m => m.EndsWith("AddCardOnFile"));
    (await db.SavedCards.CountAsync()).Should().BeGreaterThanOrEqualTo(0);
    (await db.PaymentCustomers.CountAsync()).Should().BeGreaterThanOrEqualTo(0);
  }

  [Fact]
  public async Task OnlyOneLiveSetupAndNewestWins()
  {
    if (Conn == null)
      return;
    var u = await NewUser();
    var (r, _) = Repo();
    var a = (await r.CreatePending(u)).SuccessOrDefault()!;
    var b = (await r.CreatePending(u)).SuccessOrDefault()!;
    (await r.GetById(a.Id)).SuccessOrDefault()!.Status.Should().Be(SavedCardStatus.Failed);
    (await r.GetLatestPending(u)).SuccessOrDefault()!.Id.Should().Be(b.Id);
    (await r.CountSetupsSince(u, DateTime.UtcNow.AddDays(-1))).SuccessOrDefault().Should().Be(2);
  }

  [Fact]
  public async Task ActivatingANewCardRemovesTheOldOne()
  {
    if (Conn == null)
      return;
    var u = await NewUser();
    var (r, _) = Repo();
    var c1 = (await r.CreatePending(u)).SuccessOrDefault()!;
    var a1 = (await r.Activate(c1.Id, Verified(Cst()))).SuccessOrDefault()!;
    a1.Changed.Should().BeTrue();
    a1.Replaced.Should().BeNull();

    var c2 = (await r.CreatePending(u)).SuccessOrDefault()!;
    var a2 = (await r.Activate(c2.Id, Verified(Cst(), "0002"))).SuccessOrDefault()!;

    a2.Replaced!.Id.Should().Be(c1.Id);
    (await r.GetById(c1.Id)).SuccessOrDefault()!.Status.Should().Be(SavedCardStatus.Removed);
    (await r.GetCurrent(u)).SuccessOrDefault()!.Last4.Should().Be("0002");
  }

  [Fact]
  public async Task TheDatabaseItselfRefusesTwoCurrentCardsForOneUser()
  {
    if (Conn == null)
      return;
    var u = await NewUser();
    await using var db = NewDb();
    var now = DateTime.UtcNow;
    SavedCardData Row(byte status) =>
      new()
      {
        Id = Guid.NewGuid(),
        UserId = u,
        Status = status,
        CreatedAt = now,
        UpdatedAt = now,
      };
    db.SavedCards.AddRange(Row(1), Row(3), Row(3), Row(4));
    await db.SaveChangesAsync(); // Active + any number of Removed/Failed is fine

    db.SavedCards.Add(Row(2)); // Invalid is also "current": a second current card
    var act = async () => await db.SaveChangesAsync();
    await act.Should().ThrowAsync<Exception>();
  }

  [Fact]
  public async Task ConcurrentActivationOfOneConsentActivatesOnce()
  {
    if (Conn == null)
      return;
    var u = await NewUser();
    var (seed, _) = Repo();
    var card = (await seed.CreatePending(u)).SuccessOrDefault()!;
    var consent = Cst();

    var results = await Task.WhenAll(
      Enumerable
        .Range(0, 6)
        .Select(async _ =>
        {
          var (r, db) = Repo();
          await using var _db = db;
          return await r.Activate(card.Id, Verified(consent));
        })
    );

    results.Should().OnlyContain(x => x.IsSuccess());
    results.Count(x => x.SuccessOrDefault()!.Changed).Should().Be(1, "exactly one caller activates");
    (await seed.GetCurrent(u)).SuccessOrDefault()!.ConsentId.Should().Be(consent);
  }

  [Fact]
  public async Task ConcurrentReactivationsOfOneInvalidCardOnlyOneWins()
  {
    if (Conn == null)
      return;
    var u = await NewUser();
    var (seed, _) = Repo();
    var card = (await seed.CreatePending(u)).SuccessOrDefault()!;
    await seed.Activate(card.Id, Verified(Cst()));
    var invalid = (await seed.MarkInvalid(card.Id, "do_not_honor", DateTime.UtcNow)).SuccessOrDefault()!;

    var results = await Task.WhenAll(
      Enumerable
        .Range(0, 8)
        .Select(async _ =>
        {
          var (r, db) = Repo();
          await using var _db = db;
          return await r.Reactivate(card.Id, invalid.InvalidAt, 1);
        })
    );

    results.Count(x => x.SuccessOrDefault() != null).Should().Be(1);
    var now = (await seed.GetById(card.Id)).SuccessOrDefault()!;
    now.Status.Should().Be(SavedCardStatus.Active);
    now.Reactivations.Should().Be(1);
    now.InvalidAt.Should().BeNull();
  }

  [Fact]
  public async Task ReactivateIsRefusedAtTheLimitAndForAStaleInvalidAt()
  {
    if (Conn == null)
      return;
    var u = await NewUser();
    var (r, _) = Repo();
    var card = (await r.CreatePending(u)).SuccessOrDefault()!;
    await r.Activate(card.Id, Verified(Cst()));
    var first = (await r.MarkInvalid(card.Id, "x", DateTime.UtcNow)).SuccessOrDefault()!;

    // wrong timestamp = a stale link
    (await r.Reactivate(card.Id, first.InvalidAt!.Value.AddSeconds(-1), 1)).SuccessOrDefault().Should().BeNull();
    (await r.Reactivate(card.Id, first.InvalidAt, 1)).SuccessOrDefault().Should().NotBeNull();

    // declined again: the counter now blocks a second revival (D2)
    var second = (await r.MarkInvalid(card.Id, "x", DateTime.UtcNow.AddSeconds(1))).SuccessOrDefault()!;
    (await r.Reactivate(card.Id, second.InvalidAt, 1)).SuccessOrDefault().Should().BeNull();
    (await r.Reactivate(card.Id, second.InvalidAt, 2)).SuccessOrDefault().Should().NotBeNull();
  }

  [Fact]
  public async Task AnInvalidTimestampSurvivesTheDatabaseSoTheEmailTokenStillMatches()
  {
    if (Conn == null)
      return;
    var u = await NewUser();
    var (r, db) = Repo();
    await using var _ = db;
    var settings = new CardSettings { EmailTokenKey = "pg-test-email-token-key-123456" };
    var signer = new CardTokenSigner(settings, TimeProvider.System);
    var svc = new CardService(
      r,
      new FakeCardGateway(),
      signer,
      settings,
      TimeProvider.System,
      NullLogger<CardService>.Instance
    );

    var card = (await r.CreatePending(u)).SuccessOrDefault()!;
    await r.Activate(card.Id, Verified(Cst()));
    // a timestamp with sub-millisecond ticks, as DateTime.UtcNow has
    var marked = (await r.MarkInvalid(card.Id, "do_not_honor", DateTime.UtcNow)).SuccessOrDefault()!;
    var token = svc.CreateReactivationToken(marked);

    var peek = await svc.PeekToken(token);
    peek.IsSuccess().Should().BeTrue();
    var back = await svc.Reactivate(null, token);
    back.SuccessOrDefault()!.Status.Should().Be(SavedCardStatus.Active);
    // single use
    CardHarness.Err(await svc.Reactivate(null, token)).Code.Should().Be(CardCodes.TokenUsed);
  }

  [Fact]
  public async Task RemoveCurrentAndMarkInvalidBehave()
  {
    if (Conn == null)
      return;
    var u = await NewUser();
    var (r, _) = Repo();
    (await r.RemoveCurrent(u)).SuccessOrDefault().Should().BeNull();
    var card = (await r.CreatePending(u)).SuccessOrDefault()!;
    // a Pending card cannot be declined
    (await r.MarkInvalid(card.Id, "x", DateTime.UtcNow)).SuccessOrDefault().Should().BeNull();
    await r.Activate(card.Id, Verified(Cst()));
    (await r.MarkInvalid(card.Id, new string('x', 400), DateTime.UtcNow)).SuccessOrDefault()!.InvalidReason!.Length.Should().Be(256);
    (await r.RemoveCurrent(u)).SuccessOrDefault()!.Id.Should().Be(card.Id);
    (await r.GetCurrent(u)).SuccessOrDefault().Should().BeNull();
  }

  [Fact]
  public async Task TheCustomerIsStoredOnceAndConcurrentSavesAgree()
  {
    if (Conn == null)
      return;
    var u = await NewUser();
    var ids = await Task.WhenAll(
      Enumerable
        .Range(0, 5)
        .Select(async i =>
        {
          var (r, db) = Repo();
          await using var _ = db;
          return (await r.SaveCustomer(u, $"cus_{u}_{i}")).SuccessOrDefault()!;
        })
    );
    ids.Distinct().Should().HaveCount(1, "the first stored customer wins for everyone");
    var (rr, _) = Repo();
    (await rr.GetCustomerId(u)).SuccessOrDefault().Should().Be(ids[0]);
    (await rr.GetUserIdByCustomer(ids[0])).SuccessOrDefault().Should().Be(u);
    (await rr.GetUserIdByCustomer("cus_nobody")).SuccessOrDefault().Should().BeNull();
  }

  [Fact]
  public async Task ACardConsentCanBelongToOnlyOneCardRow()
  {
    if (Conn == null)
      return;
    var u1 = await NewUser();
    var u2 = await NewUser();
    var (r, _) = Repo();
    var consent = Cst();
    var c1 = (await r.CreatePending(u1)).SuccessOrDefault()!;
    var c2 = (await r.CreatePending(u2)).SuccessOrDefault()!;
    (await r.Activate(c1.Id, Verified(consent))).IsSuccess().Should().BeTrue();

    var second = await r.Activate(c2.Id, Verified(consent));

    // a consent belongs to one user: the other user's claim is refused and the first card is untouched
    second.FailureOrDefault().Should().BeOfType<Domain.Card.CardOperationException>().Which.Code.Should().Be(Domain.Card.CardCodes.ConsentMismatch);
    (await r.GetById(c1.Id)).SuccessOrDefault()!.Status.Should().Be(Domain.Card.SavedCardStatus.Active);
  }

  [Fact]
  public async Task ThePartialUniqueIndexesThatEnforceOnePendingAndOneCurrentCardReallyExist()
  {
    if (Conn == null)
      return;
    await using var db = NewDb();
    await PgMigrate.Once(db);

    var defs = await db
      .Database.SqlQueryRaw<string>("SELECT indexdef AS \"Value\" FROM pg_indexes WHERE tablename = 'SavedCards'")
      .ToListAsync();

    defs.Should().Contain(d => d.Contains("IX_SavedCards_UserId_Pending") && d.Contains("UNIQUE") && d.Contains("\"Status\" = 0"));
    defs.Should().Contain(d => d.Contains("IX_SavedCards_UserId_Current") && d.Contains("UNIQUE"));
    defs.Should().Contain(d => d.Contains("IX_SavedCards_SetupRef") && d.Contains("UNIQUE"));
  }

  [Fact]
  public async Task TwoPendingRowsForOneUserAreRefusedByTheDatabaseItself()
  {
    if (Conn == null)
      return;
    var user = await NewUser();
    await using var db = NewDb();
    var now = DateTime.UtcNow;
    db.SavedCards.Add(new SavedCardData { Id = Guid.NewGuid(), UserId = user, Status = 0, SetupRef = Guid.NewGuid().ToString("N"), CreatedAt = now, UpdatedAt = now });
    await db.SaveChangesAsync();
    db.SavedCards.Add(new SavedCardData { Id = Guid.NewGuid(), UserId = user, Status = 0, SetupRef = Guid.NewGuid().ToString("N"), CreatedAt = now, UpdatedAt = now });

    var act = async () => await db.SaveChangesAsync();

    await act.Should().ThrowAsync<Exception>("the raw second Pending row must hit the partial unique index");
  }

  [Fact]
  public async Task APendingSetupIsFoundByItsSetupRefAndOnlyWhileItIsPending()
  {
    if (Conn == null)
      return;
    var user = await NewUser();
    var (repo, db) = Repo();
    await using var _d = db;
    var reference = "ref_" + Guid.NewGuid().ToString("N");
    var made = (await repo.TryCreatePending(user, DateTime.UtcNow.AddDays(-1), 100, reference)).SuccessOrDefault()!;

    (await repo.GetPendingBySetupRef(reference)).SuccessOrDefault()!.Id.Should().Be(made.Id);
    (await repo.GetPendingBySetupRef("nope")).SuccessOrDefault().Should().BeNull();

    await repo.Activate(made.Id, Verified(Cst()));
    (await repo.GetPendingBySetupRef(reference)).SuccessOrDefault().Should().BeNull("used up");
  }

  [Fact]
  public async Task NothingCanBeSetUpOrActivatedForAWipedUser()
  {
    if (Conn == null)
      return;
    var user = await NewUser();
    var (repo, db) = Repo();
    await using var _d = db;
    var made = (await repo.TryCreatePending(user, DateTime.UtcNow.AddDays(-1), 100, "ref_" + Guid.NewGuid().ToString("N"))).SuccessOrDefault()!;

    await db.Database.ExecuteSqlRawAsync("UPDATE \"Users\" SET \"WipedAt\" = NOW() WHERE \"Id\" = {0}", user);

    var again = await repo.TryCreatePending(user, DateTime.UtcNow.AddDays(-1), 100, "ref_" + Guid.NewGuid().ToString("N"));
    again.FailureOrDefault().Should().BeOfType<Domain.Card.CardOperationException>().Which.Code.Should().Be(Domain.Card.CardCodes.UserUnavailable);
    var act = await repo.Activate(made.Id, Verified(Cst()));
    act.FailureOrDefault().Should().BeOfType<Domain.Card.CardOperationException>().Which.Code.Should().Be(Domain.Card.CardCodes.UserUnavailable);
    (await repo.GetById(made.Id)).SuccessOrDefault()!.Status.Should().Be(Domain.Card.SavedCardStatus.Pending, "no consent survives on the erased account");
  }

  [Fact]
  public async Task PersistentlyFailingRevocationsBackOffAndNeverBlockNewerOnes()
  {
    if (Conn == null)
      return;
    var (repo, db) = Repo();
    await using var _d = db;
    var bad = Enumerable.Range(0, 3).Select(_ => Cst()).ToArray();
    foreach (var b in bad)
      await repo.QueueRevocation(b);
    foreach (var b in bad)
      await db.Database.ExecuteSqlRawAsync("UPDATE \"ConsentDisableJobs\" SET \"CreatedAt\" = NOW() - interval '1 day' WHERE \"ConsentId\" = {0}", b);
    var fresh = Cst();
    await repo.QueueRevocation(fresh);

    // a page as big as the failing set; the whole database may hold other old jobs, so read them all
    var all = (await repo.ListDisableJobs(100000)).SuccessOrDefault()!;
    foreach (var j in all.Where(j => bad.Contains(j.ConsentId)))
      await repo.FailDisableJob(j.Id, "gateway says no");

    var next = (await repo.ListDisableJobs(100000)).SuccessOrDefault()!;
    next.Should().NotContain(j => bad.Contains(j.ConsentId), "backed off");
    next.Should().Contain(j => j.ConsentId == fresh, "newer revocations still get their turn");
  }

  [Fact]
  public async Task AStrayConsentIsQueuedOnceWithoutACard()
  {
    if (Conn == null)
      return;
    var (repo, db) = Repo();
    await using var _d = db;
    var c = Cst();

    await repo.QueueRevocation(c);
    await repo.QueueRevocation(c);

    (await repo.ListDisableJobs(100000)).SuccessOrDefault()!.Count(j => j.ConsentId == c && j.CardId == null).Should().Be(1);
  }

  // an open transaction that already holds the per-user guard: the stand-in for a concurrent wipe /
  // another consent handler. Whatever runs meanwhile BLOCKS on the user row until Commit().
  private sealed class UserLock : IAsyncDisposable
  {
    private readonly Npgsql.NpgsqlConnection conn = new(Conn);
    private Npgsql.NpgsqlTransaction? tx;

    public static async Task<UserLock> Take(string userId)
    {
      var l = new UserLock();
      await l.conn.OpenAsync();
      l.tx = await l.conn.BeginTransactionAsync();
      await l.Run("UPDATE \"Users\" SET \"Id\" = \"Id\" WHERE \"Id\" = @u", userId);
      return l;
    }

    public async Task Run(string sql, string userId)
    {
      await using var cmd = new Npgsql.NpgsqlCommand(sql, this.conn, this.tx);
      cmd.Parameters.AddWithValue("u", userId);
      await cmd.ExecuteNonQueryAsync();
    }

    public async Task Commit() => await this.tx!.CommitAsync();

    public async ValueTask DisposeAsync() => await this.conn.DisposeAsync();
  }

  private static async Task<ConsentResolution> Resolve(ConsentClaim c)
  {
    var (repo, db) = Repo();
    await using var _d = db;
    return (await repo.ResolveConsent(c)).SuccessOrDefault()!;
  }

  private static ConsentClaim Claim(string user, string consent, string setupRef, Guid? setupId = null) =>
    new()
    {
      UserId = user,
      ConsentId = consent,
      SetupRef = setupId == null ? setupRef : null,
      SetupId = setupId,
      Verdict = ConsentVerdict.Verified,
      Card = Verified(consent),
      FailSetupOnReject = setupId != null,
    };

  private static async Task<SavedCard> Setup(string user)
  {
    var (repo, db) = Repo();
    await using var _d = db;
    return (await repo.TryCreatePending(user, DateTime.UtcNow.AddDays(-1), 100, "ref_" + Guid.NewGuid().ToString("N"))).SuccessOrDefault()!;
  }

  [Fact]
  public async Task AWebhookRacingAWipeIsRevokedNotLost()
  {
    if (Conn == null)
      return;
    var user = await NewUser();
    var setup = await Setup(user);
    var consent = Cst();
    ConsentResolution res;
    await using (var erasure = await UserLock.Take(user))
    {
      // the erasure is mid-flight: it has stamped the user and failed the setup, not committed yet
      await erasure.Run("UPDATE \"Users\" SET \"WipedAt\" = NOW() WHERE \"Id\" = @u", user);
      await erasure.Run("UPDATE \"SavedCards\" SET \"Status\" = 4 WHERE \"UserId\" = @u AND \"Status\" = 0", user);
      // the webhook read the setup as Pending BEFORE the erasure committed, and now resolves it
      var webhook = Task.Run(() => Resolve(Claim(user, consent, setup.SetupRef!)));
      await Task.Delay(700);
      webhook.IsCompleted.Should().BeFalse("it waits for the erasure's lock");
      await erasure.Commit();
      res = await webhook;
    }

    res.Outcome.Should().Be(ConsentOutcome.UserGone);
    await using var check = NewDb();
    (await check.ConsentDisableJobs.CountAsync(j => j.ConsentId == consent)).Should().Be(1, "the consent is queued for revocation");
    (await check.SavedCards.CountAsync(x => x.UserId == user && x.Status == 1)).Should().Be(0);
  }

  [Theory]
  [MemberData(nameof(Pairs))]
  public async Task TwoHandlersOfTheSameConsentActivateOnceAndNeverRevokeAnActiveCard(bool firstIsBrowser, bool secondIsBrowser)
  {
    if (Conn == null)
      return;
    var user = await NewUser();
    var setup = await Setup(user);
    var consent = Cst();
    ConsentClaim Make(bool browser) => Claim(user, consent, setup.SetupRef!, browser ? setup.Id : null);
    ConsentResolution a,
      b;
    await using (var gate = await UserLock.Take(user))
    {
      var t1 = Task.Run(() => Resolve(Make(firstIsBrowser)));
      var t2 = Task.Run(() => Resolve(Make(secondIsBrowser)));
      await Task.Delay(700);
      t1.IsCompleted.Should().BeFalse();
      t2.IsCompleted.Should().BeFalse();
      await gate.Commit();
      (a, b) = (await t1, await t2);
    }

    new[] { a.Outcome, b.Outcome }.Should().BeEquivalentTo([ConsentOutcome.Activated, ConsentOutcome.AlreadyActive]);
    await using var check = NewDb();
    (await check.ConsentDisableJobs.CountAsync(j => j.ConsentId == consent)).Should().Be(0, "an active card is never revoked");
    (await check.SavedCards.CountAsync(x => x.UserId == user && x.Status == 1 && x.ConsentId == consent)).Should().Be(1);
  }

  public static TheoryData<bool, bool> Pairs =>
    new() { { false, true }, { true, false }, { false, false } };

  [Fact]
  public async Task AConsentNoLiveSetupWantsIsRevokedOnlyAfterTheLockAndOnlyIfNotActive()
  {
    if (Conn == null)
      return;
    var user = await NewUser();
    var setup = await Setup(user);
    var consent = Cst();
    // the setup is superseded while a (stale) webhook is in flight
    await Setup(user);

    var res = await Resolve(Claim(user, consent, setup.SetupRef!));

    res.Outcome.Should().Be(ConsentOutcome.Revoked);
    await using var check = NewDb();
    (await check.ConsentDisableJobs.CountAsync(j => j.ConsentId == consent)).Should().Be(1);
  }

  [Fact]
  public async Task ThePendingConsentIsRememberedOnTheSetupUnderTheLock()
  {
    if (Conn == null)
      return;
    var user = await NewUser();
    var setup = await Setup(user);
    var c = Cst();
    var pendingClaim = Claim(user, c, setup.SetupRef!) with { Verdict = ConsentVerdict.Pending, Card = null };

    (await Resolve(pendingClaim)).Outcome.Should().Be(ConsentOutcome.Recorded);

    await using var check = NewDb();
    (await check.CardConsents.AsNoTracking().SingleAsync(x => x.ConsentId == c)).UserId.Should().Be(user);
    (await check.SavedCards.AsNoTracking().SingleAsync(x => x.Id == setup.Id)).Status.Should().Be((byte)SavedCardStatus.Pending);
  }

  [Fact]
  public async Task EveryConsentSeenOnASetupIsKeptNotJustTheLastOne()
  {
    if (Conn == null)
      return;
    var user = await NewUser();
    var setup = await Setup(user);
    var first = Cst();
    var second = Cst();

    foreach (var c in new[] { first, second })
      await Resolve(Claim(user, c, setup.SetupRef!) with { Verdict = ConsentVerdict.Pending, Card = null });

    await using var check = NewDb();
    (await check.CardConsents.Where(x => x.UserId == user).Select(x => x.ConsentId).ToListAsync()).Should().BeEquivalentTo([first, second]);
  }

  [Fact]
  public async Task ADisabledVerdictIsStickyAndBlocksALaterActivationFromAnOlderVerifiedSnapshot()
  {
    if (Conn == null)
      return;
    var user = await NewUser();
    var setup = await Setup(user);
    var consent = Cst();
    var older = DateTime.UtcNow.AddSeconds(-5);
    // the browser read VERIFIED at t0 ... the DISABLED webhook (read at t1) is decided first
    (await Resolve(Claim(user, consent, setup.SetupRef!) with { Verdict = ConsentVerdict.Rejected, Disabled = true, Card = null, ReadAt = DateTime.UtcNow })).Outcome.Should().Be(ConsentOutcome.Recorded);

    var browser = await Resolve(Claim(user, consent, setup.SetupRef!, setup.Id) with { ReadAt = older });

    browser.Outcome.Should().Be(ConsentOutcome.Rejected);
    await using var check = NewDb();
    (await check.SavedCards.CountAsync(x => x.UserId == user && x.Status == 1)).Should().Be(0, "a disabled consent never becomes a card");
  }

  [Fact]
  public async Task ADisabledWebhookRacingTheBrowserWinsWhicheverRunsFirst()
  {
    if (Conn == null)
      return;
    var user = await NewUser();
    var setup = await Setup(user);
    var consent = Cst();
    ConsentResolution disabled,
      browser;
    await using (var gate = await UserLock.Take(user))
    {
      var t1 = Task.Run(() => Resolve(Claim(user, consent, setup.SetupRef!) with { Verdict = ConsentVerdict.Rejected, Disabled = true, Card = null, ReadAt = DateTime.UtcNow }));
      await Task.Delay(300);
      var t2 = Task.Run(() => Resolve(Claim(user, consent, setup.SetupRef!, setup.Id) with { ReadAt = DateTime.UtcNow.AddSeconds(-5) }));
      await Task.Delay(500);
      await gate.Commit();
      (disabled, browser) = (await t1, await t2);
    }

    disabled.Outcome.Should().Be(ConsentOutcome.Recorded);
    browser.Outcome.Should().Be(ConsentOutcome.Rejected);
    await using var check = NewDb();
    (await check.SavedCards.CountAsync(x => x.UserId == user && x.Status == 1)).Should().Be(0);
  }

  [Fact]
  public async Task ADisabledActiveConsentMakesTheCardInvalidAndUnrevivable()
  {
    if (Conn == null)
      return;
    var user = await NewUser();
    var setup = await Setup(user);
    var consent = Cst();
    (await Resolve(Claim(user, consent, setup.SetupRef!))).Outcome.Should().Be(ConsentOutcome.Activated);

    var res = await Resolve(Claim(user, consent, setup.SetupRef!) with { Verdict = ConsentVerdict.Rejected, Disabled = true, Card = null });

    res.Outcome.Should().Be(ConsentOutcome.Disabled);
    res.Card!.Status.Should().Be(SavedCardStatus.Invalid);
    res.Card.InvalidReason.Should().Be(CardCodes.ConsentDisabled);
    var (repo, db) = Repo();
    await using var _d = db;
    (await repo.Reactivate(res.Card.Id, res.Card.InvalidAt, 5)).SuccessOrDefault().Should().BeNull("a disabled consent cannot be revived");
  }

  [Fact]
  public async Task ADisabledVerdictForAnAlreadyDeclinedCardPersistsAndBlocksTheEmailLinkRevival()
  {
    if (Conn == null)
      return;
    var user = await NewUser();
    var setup = await Setup(user);
    var consent = Cst();
    (await Resolve(Claim(user, consent, setup.SetupRef!))).Outcome.Should().Be(ConsentOutcome.Activated);
    var (repo, db) = Repo();
    await using var _d = db;
    // a decline made it Invalid (its email link carries this InvalidAt)
    var declined = (await repo.MarkInvalid(setup.Id, "do_not_honor", DateTime.UtcNow)).SuccessOrDefault()!;

    var res = await Resolve(Claim(user, consent, setup.SetupRef!) with { Verdict = ConsentVerdict.Rejected, Disabled = true, Card = null });

    res.Outcome.Should().Be(ConsentOutcome.Disabled);
    await using var check = NewDb();
    var row = await check.SavedCards.AsNoTracking().SingleAsync(x => x.Id == setup.Id);
    row.Status.Should().Be((byte)SavedCardStatus.Invalid);
    row.InvalidReason.Should().Be(CardCodes.ConsentDisabled, "persisted, not rolled back");
    row.InvalidAt.Should().NotBeNull();
    (await check.CardConsents.AsNoTracking().SingleAsync(x => x.ConsentId == consent)).Terminal.Should().BeTrue("the ledger row persists too");
    (await repo.Reactivate(setup.Id, declined.InvalidAt, 5)).SuccessOrDefault().Should().BeNull("the email link cannot revive a disabled consent");
  }

  [Fact]
  public async Task AStrictConsentWithNoSetupIdIsRecordedAndRevokedIfTheUserIsWiped()
  {
    if (Conn == null)
      return;
    var live = await NewUser();
    var gone = await NewUser();
    var c1 = Cst();
    var c2 = Cst();

    static ConsentClaim strict(string u, string c) => new ConsentClaim { UserId = u, ConsentId = c, Verdict = ConsentVerdict.Verified, Card = Verified(c), RequireSetupRef = true, ReadAt = DateTime.UtcNow };
    var (repo, db) = Repo();
    await using var _d = db;
    await db.Database.ExecuteSqlRawAsync("UPDATE \"Users\" SET \"WipedAt\" = NOW() WHERE \"Id\" = {0}", gone);

    (await Resolve(strict(live, c1))).Outcome.Should().Be(ConsentOutcome.Recorded);
    (await Resolve(strict(gone, c2))).Outcome.Should().Be(ConsentOutcome.UserGone);

    await using var check = NewDb();
    (await check.CardConsents.CountAsync(x => x.ConsentId == c1)).Should().Be(1, "kept in the ledger so an erasure can revoke it");
    (await check.ConsentDisableJobs.CountAsync(j => j.ConsentId == c2)).Should().Be(1);
    (await check.ConsentDisableJobs.CountAsync(j => j.ConsentId == c1)).Should().Be(0);
  }

  [Fact]
  public async Task ParallelSetupsRespectTheDailyLimitAndLeaveOneLivePendingRow()
  {
    if (Conn == null)
      return;
    var user = await NewUser();
    var since = DateTime.UtcNow.AddDays(-1);

    var made = await Task.WhenAll(
      Enumerable
        .Range(0, 12)
        .Select(async _ =>
        {
          var (repo, db) = Repo();
          await using var _d = db;
          return (await repo.TryCreatePending(user, since, 5, "ref_" + Guid.NewGuid().ToString("N"))).SuccessOrDefault();
        })
    );

    made.Count(x => x != null).Should().Be(5, "the limit holds under concurrency");
    var (r, d2) = Repo();
    await using var _d2 = d2;
    (await d2.SavedCards.CountAsync(x => x.UserId == user && x.Status == 0)).Should().Be(1, "one live Pending row");
  }

  [Fact]
  public async Task RemovingAndReplacingACardPersistsTheRevocationInTheSameTransaction()
  {
    if (Conn == null)
      return;
    var user = await NewUser();
    var (repo, db) = Repo();
    await using var _d = db;
    var first = (await repo.CreatePending(user)).SuccessOrDefault()!;
    var c1 = Cst();
    await repo.Activate(first.Id, Verified(c1));
    var second = (await repo.CreatePending(user)).SuccessOrDefault()!;
    var c2 = Cst();
    await repo.Activate(second.Id, Verified(c2));

    (await repo.ListDisableJobs(1000)).SuccessOrDefault()!.Should().Contain(j => j.ConsentId == c1, "the replaced consent is queued");

    await repo.RemoveCurrent(user);
    var jobs = (await repo.ListDisableJobs(1000)).SuccessOrDefault()!;
    jobs.Should().Contain(j => j.ConsentId == c2);
    // a second remove does not queue it twice
    await repo.RemoveCurrent(user);
    (await repo.ListDisableJobs(1000)).SuccessOrDefault()!.Count(j => j.ConsentId == c2).Should().Be(1);

    var job = jobs.First(j => j.ConsentId == c2);
    await repo.FailDisableJob(job.Id, "gateway down");
    (await db.ConsentDisableJobs.AsNoTracking().SingleAsync(j => j.Id == job.Id)).Attempts.Should().Be(1);
    (await repo.ListDisableJobs(100000)).SuccessOrDefault()!.Should().NotContain(j => j.Id == job.Id, "backed off after the failure");
    await repo.CompleteDisableJob(job.Id);
    (await repo.ListDisableJobs(1000)).SuccessOrDefault()!.Should().NotContain(j => j.Id == job.Id);
  }
}

// the test classes run in parallel: the shared database is migrated exactly once
public static class PgMigrate
{
  private static readonly SemaphoreSlim Gate = new(1, 1);
  private static bool done;

  public static async Task Once(DbContext db)
  {
    await Gate.WaitAsync();
    try
    {
      if (done)
        return;
      await db.Database.MigrateAsync();
      done = true;
    }
    finally
    {
      Gate.Release();
    }
  }
}
