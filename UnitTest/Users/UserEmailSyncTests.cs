using App.Modules.Users.Data;
using App.StartUp.Database;
using App.StartUp.Options;
using Domain.User;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UnitTest.Cards;
using DataMapper = App.Modules.Users.Data.UserMapper;

namespace UnitTest.Users;

// Token sync (PUT /v1/users/{id}) vs the stored email. A sync WITHOUT an ID token (argon sends none
// when its ID token is stale) must not blank the address, or no booking/ticket email reaches the
// user (verified-only rule). A validated ID token WITHOUT email claims IS authoritative and clears
// the pair (the address was removed at the identity provider). An older still-valid token must not
// roll a newer snapshot back. The whole sync (username/roles + the email pair) is ONE transaction
// under a row lock on the live user (UserRepository.Update), so these run against a real Postgres.
public class UserEmailSyncMapperTests
{
  [Fact]
  public void The_mapper_never_touches_the_email_pair_the_repository_owns_it()
  {
    var stored = new UserData
    {
      Id = "user-1",
      Username = "old",
      Email = "seal@example.com",
      EmailVerified = true,
      EmailSnapshotAt = new DateTime(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc),
    };
    var rec = new UserRecord
    {
      Username = "seal",
      Email = "other@example.com",
      EmailVerified = false,
      EmailSnapshotAt = stored.EmailSnapshotAt!.Value.AddHours(1),
      Roles = ["r"],
    };

    var data = DataMapper.Update(stored, rec);

    data.Username.Should().Be("seal");
    data.Roles.Should().BeEquivalentTo("r");
    data.Email.Should().Be("seal@example.com");
    data.EmailVerified.Should().BeTrue();
    data.EmailSnapshotAt.Should().Be(new DateTime(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc));
  }
}

// Opt-in like the other *PostgresTests: set ZINC_TEST_PG; without it every test returns immediately.
public class UserEmailSnapshotPostgresTests
{
  private static readonly string? Conn = Environment.GetEnvironmentVariable("ZINC_TEST_PG");

  private static readonly DateTime T0 = new(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);
  private static readonly DateTime T1 = T0.AddSeconds(10);
  private static readonly DateTime T2 = T0.AddSeconds(20);

  private sealed class Monitor(Dictionary<string, DatabaseOption> v) : IOptionsMonitor<Dictionary<string, DatabaseOption>>
  {
    public Dictionary<string, DatabaseOption> CurrentValue => v;

    public Dictionary<string, DatabaseOption> Get(string? name) => v;

    public IDisposable? OnChange(Action<Dictionary<string, DatabaseOption>, string?> listener) => null;
  }

  private static MainDbContext NewDb()
  {
    var p = Conn!
      .Split(';', StringSplitOptions.RemoveEmptyEntries)
      .Select(x => x.Split('=', 2))
      .ToDictionary(x => x[0].Trim(), x => x[1].Trim(), StringComparer.OrdinalIgnoreCase);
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

  private static async Task<string> Seed(string? email, bool? verified, DateTime? at, DateTime? wipedAt = null)
  {
    await using var db = NewDb();
    await PgMigrate.Once(db);
    var id = "u_" + Guid.NewGuid().ToString("N");
    db.Users.Add(
      new UserData
      {
        Id = id,
        Username = id,
        Email = email,
        EmailVerified = verified,
        EmailSnapshotAt = at,
        WipedAt = wipedAt,
      }
    );
    await db.SaveChangesAsync();
    return id;
  }

  private static UserRecord Rec(string? email, bool? verified, DateTime? at, string username = "seal") =>
    new()
    {
      Username = username,
      Email = email,
      EmailVerified = verified,
      EmailSnapshotAt = at,
      Roles = ["r"],
    };

  // every call gets its own context + repository, like separate requests
  private static async Task Sync(string id, UserRecord r)
  {
    await using var db = NewDb();
    var res = await new UserRepository(db, NullLogger<UserRepository>.Instance).Update(id, r with { Username = r.Username == "seal" ? id : r.Username });
    res.IsSuccess().Should().BeTrue(res.FailureOrDefault()?.ToString());
  }

  private static async Task<UserData> Row(string id)
  {
    await using var db = NewDb();
    return await db.Users.AsNoTracking().SingleAsync(x => x.Id == id);
  }

  private static async Task Race(string id, params UserRecord[] syncs)
  {
    using var barrier = new Barrier(syncs.Length);
    await Task.WhenAll(
      syncs.Select(s =>
        Task.Run(async () =>
        {
          await using var db = NewDb();
          var repo = new UserRepository(db, NullLogger<UserRepository>.Instance);
          barrier.SignalAndWait();
          var res = await repo.Update(id, s with { Username = id });
          res.IsSuccess().Should().BeTrue(res.FailureOrDefault()?.ToString());
        })
      )
    );
  }

  [Fact]
  public async Task No_id_token_keeps_the_stored_address_and_verification()
  {
    if (Conn is null) return;
    var id = await Seed("seal@example.com", true, T1);
    await Sync(id, Rec(null, null, null));
    var r = await Row(id);
    r.Email.Should().Be("seal@example.com");
    r.EmailVerified.Should().BeTrue();
    r.EmailSnapshotAt.Should().Be(T1);
  }

  [Fact]
  public async Task Id_token_without_email_claims_clears_both_as_an_authoritative_snapshot()
  {
    if (Conn is null) return;
    var id = await Seed("seal@example.com", true, T1);
    await Sync(id, Rec(null, null, T2));
    var r = await Row(id);
    r.Email.Should().BeNull();
    r.EmailVerified.Should().BeNull();
    r.EmailSnapshotAt.Should().Be(T2);
  }

  [Fact]
  public async Task A_newer_snapshot_overwrites_all_three_columns_and_the_username_and_roles_still_sync()
  {
    if (Conn is null) return;
    var id = await Seed("seal@example.com", true, T1);
    await Sync(id, Rec("new@example.com", false, T2, "renamed_" + Guid.NewGuid().ToString("N")));
    var r = await Row(id);
    r.Email.Should().Be("new@example.com");
    r.EmailVerified.Should().BeFalse();
    r.EmailSnapshotAt.Should().Be(T2);
    r.Username.Should().StartWith("renamed_");
    r.Roles.Should().BeEquivalentTo("r");
  }

  [Fact]
  public async Task An_older_token_after_a_newer_one_does_not_roll_the_snapshot_back()
  {
    if (Conn is null) return;
    var id = await Seed("seal@example.com", true, T1);
    await Sync(id, Rec(null, null, T2)); // newer: address removed
    await Sync(id, Rec("seal@example.com", true, T1)); // older, still-valid token
    var r = await Row(id);
    r.Email.Should().BeNull();
    r.EmailVerified.Should().BeNull();
    r.EmailSnapshotAt.Should().Be(T2);
  }

  [Fact]
  public async Task First_email_added_later_in_logto_reaches_a_user_who_had_none_and_a_legacy_row_accepts_any_snapshot()
  {
    if (Conn is null) return;
    var none = await Seed(null, null, null);
    await Sync(none, Rec("old@example.com", true, T1));
    (await Row(none)).Email.Should().Be("old@example.com");

    var legacy = await Seed("x@example.com", true, null);
    await Sync(legacy, Rec(null, null, T1));
    var r = await Row(legacy);
    r.Email.Should().BeNull();
    r.EmailSnapshotAt.Should().Be(T1);
  }

  [Fact]
  public async Task A_wiped_row_is_never_repopulated_and_reads_as_not_found()
  {
    if (Conn is null) return;
    var id = await Seed(null, null, null, wipedAt: T0);
    await using var db = NewDb();
    var res = await new UserRepository(db, NullLogger<UserRepository>.Instance).Update(id, Rec("a@example.com", true, T2) with { Username = id });
    res.SuccessOrDefault().Should().BeNull();
    var r = await Row(id);
    r.Email.Should().BeNull();
    r.EmailSnapshotAt.Should().BeNull();
  }

  // Equal iat has second precision, so two same-sub tokens can share it.
  [Fact]
  public async Task Equal_iat_with_identical_claims_is_an_idempotent_no_op()
  {
    if (Conn is null) return;
    var id = await Seed("seal@example.com", true, T1);
    await Sync(id, Rec("seal@example.com", true, T1));
    var r = await Row(id);
    r.Email.Should().Be("seal@example.com");
    r.EmailVerified.Should().BeTrue();
    r.EmailSnapshotAt.Should().Be(T1);
  }

  [Fact]
  public async Task Equal_iat_with_conflicting_claims_fails_closed_until_a_strictly_newer_snapshot()
  {
    if (Conn is null) return;
    var id = await Seed("seal@example.com", true, T1);

    await Sync(id, Rec("other@example.com", true, T1)); // same second, different address
    var r = await Row(id);
    r.EmailVerified.Should().NotBe(true);
    r.EmailSnapshotAt.Should().Be(T1);

    // replaying the earlier verified token must not restore the verification
    await Sync(id, Rec("seal@example.com", true, T1));
    (await Row(id)).EmailVerified.Should().NotBe(true);

    // removal at the identity provider at the SAME second is conflicting too
    var removed = await Seed("seal@example.com", true, T1);
    await Sync(removed, Rec(null, null, T1));
    (await Row(removed)).EmailVerified.Should().NotBe(true);

    // a strictly newer snapshot is authoritative again
    await Sync(id, Rec("final@example.com", true, T2));
    var f = await Row(id);
    f.Email.Should().Be("final@example.com");
    f.EmailVerified.Should().BeTrue();
    f.EmailSnapshotAt.Should().Be(T2);
  }

  // The reviewed race: a stale verified snapshot and a newer address change both read (a, false, T0)
  [Fact]
  public async Task Concurrent_older_verified_and_newer_other_address_never_verify_the_new_address()
  {
    if (Conn is null) return;
    for (var i = 0; i < 25; i++)
    {
      var id = await Seed("a@example.com", false, T0);
      await Race(id, Rec("a@example.com", true, T1), Rec("b@example.com", false, T2));
      var r = await Row(id);
      r.Email.Should().Be("b@example.com", $"iteration {i}");
      r.EmailVerified.Should().BeFalse($"iteration {i}");
      r.EmailSnapshotAt.Should().Be(T2, $"iteration {i}");
    }
  }

  [Fact]
  public async Task Concurrent_newer_clear_and_older_verified_snapshot_end_cleared()
  {
    if (Conn is null) return;
    for (var i = 0; i < 25; i++)
    {
      var id = await Seed("a@example.com", false, T0);
      await Race(id, Rec("a@example.com", true, T1), Rec(null, null, T2), Rec("a@example.com", true, T1));
      var r = await Row(id);
      r.Email.Should().BeNull($"iteration {i}");
      r.EmailVerified.Should().BeNull($"iteration {i}");
      r.EmailSnapshotAt.Should().Be(T2, $"iteration {i}");
    }
  }

  [Fact]
  public async Task Concurrent_equal_iat_conflicting_snapshots_never_end_verified()
  {
    if (Conn is null) return;
    for (var i = 0; i < 25; i++)
    {
      var id = await Seed("a@example.com", false, T0);
      await Race(id, Rec("a@example.com", true, T1), Rec("b@example.com", false, T1));
      var r = await Row(id);
      r.EmailVerified.Should().NotBe(true, $"iteration {i}");
      r.EmailSnapshotAt.Should().Be(T1, $"iteration {i}");
    }
  }

  // Deterministic wipe-vs-sync: the wipe transaction holds the user row lock, the sync is proven to be
  // WAITING on it (pg_stat_activity), then the wipe commits. The sync must read not-found and must not
  // restore any erased PII - with or without an email snapshot in the request.
  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task A_sync_waiting_on_a_wipe_never_restores_the_erased_pii(bool withSnapshot)
  {
    if (Conn is null) return;
    var id = await Seed("seal@example.com", true, T0);
    var attempted = withSnapshot ? Rec("back@example.com", true, T2, "restored_" + Guid.NewGuid().ToString("N")) : Rec(null, null, null, "restored_" + Guid.NewGuid().ToString("N"));

    await using var wipeDb = NewDb();
    await using var wipeTx = await wipeDb.Database.BeginTransactionAsync();
    var live = await wipeDb.Users.SingleAsync(x => x.Id == id);
    UserRepository.ApplyWipe(live, "admin", T1);
    await wipeDb.SaveChangesAsync(); // takes the row lock

    await using var syncDb = NewDb();
    var sync = Task.Run(() => new UserRepository(syncDb, NullLogger<UserRepository>.Instance).Update(id, attempted));

    // the sync must be blocked on the wipe's lock before the wipe is allowed to commit
    await using var probe = NewDb();
    var deadline = DateTime.UtcNow.AddSeconds(30);
    while (true)
    {
      var waiting = await probe.Database
        .SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock' AND query LIKE '%FOR UPDATE%' AND query LIKE '%Users%'")
        .SingleAsync();
      if (waiting > 0) break;
      sync.IsCompleted.Should().BeFalse("the sync must wait on the wipe's row lock, not run past it");
      DateTime.UtcNow.Should().BeBefore(deadline, "the sync never reached its lock wait");
      await Task.Delay(25);
    }

    await wipeTx.CommitAsync();
    var res = await sync;
    res.IsSuccess().Should().BeTrue(res.FailureOrDefault()?.ToString());
    res.SuccessOrDefault().Should().BeNull();

    var r = await Row(id);
    r.WipedAt.Should().NotBeNull();
    r.Username.Should().NotStartWith("restored_");
    r.Username.Should().Be(UserWipeService.AnonymizedUsername(id));
    r.Email.Should().BeEmpty();
    r.EmailVerified.Should().BeFalse();
    r.EmailSnapshotAt.Should().BeNull();
    r.Roles.Should().BeNull();
  }

  // A reused context (identity resolution) must compare against the LOCKED row, not its stale copy.
  [Fact]
  public async Task A_reused_repository_never_compares_against_its_stale_tracked_copy()
  {
    if (Conn is null) return;
    var id = await Seed("a@example.com", false, T0);
    await using var dbA = NewDb();
    var repoA = new UserRepository(dbA, NullLogger<UserRepository>.Instance);
    (await repoA.Update(id, Rec(null, null, null, id))).IsSuccess().Should().BeTrue(); // tracks (a,false,T0)
    await Sync(id, Rec("b@example.com", false, T2)); // another request moves the row to (b,false,T2)
    (await repoA.Update(id, Rec("a@example.com", true, T1, id))).IsSuccess().Should().BeTrue(); // older token

    var r = await Row(id);
    r.Email.Should().Be("b@example.com");
    r.EmailVerified.Should().BeFalse();
    r.EmailSnapshotAt.Should().Be(T2);
  }

  // A caller's explicit EF transaction is joined (and left to the caller to commit or roll back).
  [Fact]
  public async Task Update_joins_a_callers_explicit_transaction()
  {
    if (Conn is null) return;
    var id = await Seed("a@example.com", true, T0);
    await using (var db = NewDb())
    {
      await using var outer = await db.Database.BeginTransactionAsync();
      var res = await new UserRepository(db, NullLogger<UserRepository>.Instance).Update(id, Rec("b@example.com", true, T1, id));
      res.IsSuccess().Should().BeTrue(res.FailureOrDefault()?.ToString());
      await outer.RollbackAsync();
    }
    (await Row(id)).Email.Should().Be("a@example.com");

    await using (var db = NewDb())
    {
      await using var outer = await db.Database.BeginTransactionAsync();
      (await new UserRepository(db, NullLogger<UserRepository>.Instance).Update(id, Rec("b@example.com", true, T1, id))).IsSuccess().Should().BeTrue();
      await outer.CommitAsync();
    }
    (await Row(id)).Email.Should().Be("b@example.com");
  }

  // The sync is one transaction: a snapshot that cannot be persisted (email beyond the column length)
  // rolls back the username/roles written in the same sync and keeps the old verified address.
  [Fact]
  public async Task A_failed_snapshot_write_rolls_back_the_username_and_roles_too()
  {
    if (Conn is null) return;
    var id = await Seed("seal@example.com", true, T1);
    await using (var db = NewDb())
    {
      var u = await db.Users.SingleAsync(x => x.Id == id);
      u.Roles = ["old"];
      await db.SaveChangesAsync();
    }

    await using var syncDb = NewDb();
    var tooLong = new string('x', 300) + "@example.com";
    var act = () => new UserRepository(syncDb, NullLogger<UserRepository>.Instance).Update(id, Rec(tooLong, true, T2, "renamed_" + Guid.NewGuid().ToString("N")));
    await act.Should().ThrowAsync<Exception>();

    var r = await Row(id);
    r.Username.Should().Be(id);
    r.Roles.Should().BeEquivalentTo("old");
    r.Email.Should().Be("seal@example.com");
    r.EmailVerified.Should().BeTrue();
    r.EmailSnapshotAt.Should().Be(T1);
  }
}
