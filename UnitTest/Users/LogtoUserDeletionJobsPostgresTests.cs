using App.Modules.Users.Data;
using App.StartUp.Database;
using App.StartUp.Options;
using Domain.User;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UnitTest.Cards;

namespace UnitTest.Users;

[CollectionDefinition(Name)]
public class PgCollection
{
  public const string Name = "LogtoJobsPostgres";
}

// The durable Logto-deletion job against a REAL Postgres (opt-in like the card tests):
// ZINC_TEST_PG="Host=127.0.0.1;Port=5432;Database=zinc;Username=pg;Password=pw"
// one collection: these tests share one table, so they must not run in parallel with each other
[Collection(PgCollection.Name)]
public class LogtoUserDeletionJobsPostgresTests
{
  internal static readonly string? Conn = Environment.GetEnvironmentVariable("ZINC_TEST_PG");

  private sealed class Monitor(Dictionary<string, DatabaseOption> v) : IOptionsMonitor<Dictionary<string, DatabaseOption>>
  {
    public Dictionary<string, DatabaseOption> CurrentValue => v;

    public Dictionary<string, DatabaseOption> Get(string? name) => v;

    public IDisposable? OnChange(Action<Dictionary<string, DatabaseOption>, string?> listener) => null;
  }

  internal static MainDbContext NewDb()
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

  internal sealed class FakeClient(Func<string, LogtoDeleteOutcome> answer) : ILogtoUserClient
  {
    public List<string> Calls { get; } = [];

    public Task<LogtoDeleteOutcome> DeleteUser(string userId, CancellationToken ct = default)
    {
      this.Calls.Add(userId);
      return Task.FromResult(answer(userId));
    }
  }

  private sealed class CapturingLogger : ILogger<LogtoUserDeletionJobs>
  {
    public List<string> Lines { get; } = [];

    public IDisposable? BeginScope<TState>(TState state)
      where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel l, EventId id, TState state, Exception? e, Func<TState, Exception?, string> f) =>
      this.Lines.Add(f(state, e) + (e?.ToString() ?? ""));
  }

  // the DATABASE's clock: the only clock the job logic uses
  internal static async Task<DateTime> DbNow()
  {
    await using var c = NewDb();
    return (await c.Database.SqlQueryRaw<DateTime>("SELECT now() AS \"Value\"").ToListAsync())[0];
  }

  internal static async Task Sql(string sql, params object[] args)
  {
    await using var c = NewDb();
    await c.Database.ExecuteSqlRawAsync(sql, args);
  }

  internal static Task MakeDue(string id) =>
    Sql("UPDATE \"LogtoUserDeletionJobs\" SET \"NextAttemptAt\" = now() - interval '1 second' WHERE \"LogtoUserId\" = {0}", id);

  internal static Task ExpireLease(string id) =>
    Sql("UPDATE \"LogtoUserDeletionJobs\" SET \"ClaimedUntil\" = now() - interval '1 second' WHERE \"LogtoUserId\" = {0}", id);

  // a stamp written from the database's now() lands between the DB time read just before and just after
  internal static void ShouldBeNear(DateTime? actual, DateTime before, DateTime after, TimeSpan offset)
  {
    actual.Should().NotBeNull();
    actual!.Value.Should().BeOnOrAfter(before + offset - TimeSpan.FromSeconds(1)).And.BeOnOrBefore(after + offset + TimeSpan.FromSeconds(1));
  }

  internal static LogtoUserDeletionJobs Jobs(
    MainDbContext db,
    ILogtoUserClient client,
    bool enabled = true,
    ILogger<LogtoUserDeletionJobs>? log = null
  ) =>
    new(
      db,
      client,
      Options.Create(new LogtoUserDeletionOption { Enabled = enabled }),
      log ?? NullLogger<LogtoUserDeletionJobs>.Instance
    );

  internal static string NewId() => "logto_" + Guid.NewGuid().ToString("N");

  internal static async Task<LogtoUserDeletionJobData?> Row(string id)
  {
    await using var db = NewDb();
    return await db.LogtoUserDeletionJobs.AsNoTracking().SingleOrDefaultAsync(j => j.LogtoUserId == id);
  }

  // a clean slate for the shared table, so Drain only ever sees this test's rows
  internal static async Task<MainDbContext> FreshDb()
  {
    var db = NewDb();
    await PgMigrate.Once(db);
    await db.Database.ExecuteSqlRawAsync("DELETE FROM \"LogtoUserDeletionJobs\"");
    return db;
  }

  [Fact]
  public async Task Enqueue_is_idempotent_per_user_id()
  {
    if (Conn == null)
      return;
    await using var db = await FreshDb();
    var id = NewId();
    var jobs = Jobs(db, new FakeClient(_ => new LogtoDeleteOutcome(true, "http_204")));

    (await jobs.Enqueue(id)).IsSuccess().Should().BeTrue();
    (await jobs.Enqueue(id)).IsSuccess().Should().BeTrue();

    (await db.LogtoUserDeletionJobs.CountAsync(j => j.LogtoUserId == id)).Should().Be(1);
  }

  [Theory]
  [InlineData("http_204")]
  [InlineData("http_404")]
  public async Task A_confirmed_deletion_marks_the_job_done_and_is_not_retried(string detail)
  {
    if (Conn == null)
      return;
    await using var db = await FreshDb();
    var id = NewId();
    var client = new FakeClient(_ => new LogtoDeleteOutcome(true, detail));
    var jobs = Jobs(db, client);
    await jobs.Enqueue(id);

    (await jobs.Drain(10)).Should().Be(1);
    (await jobs.Drain(10)).Should().Be(0);

    var row = await Row(id);
    row!.DoneAt.Should().NotBeNull();
    row.LastError.Should().BeNull();
    client.Calls.Should().Equal(id);
  }

  [Fact]
  public async Task A_failed_attempt_backs_off_exponentially_and_keeps_the_job()
  {
    if (Conn == null)
      return;
    await using var db = await FreshDb();
    var id = NewId();
    var client = new FakeClient(_ => new LogtoDeleteOutcome(false, "http_500"));
    var jobs = Jobs(db, client);
    await jobs.Enqueue(id);

    var before = await DbNow();
    (await jobs.Drain(10)).Should().Be(0);
    var after = await DbNow();
    var first = (await Row(id))!;
    first.DoneAt.Should().BeNull();
    first.Attempts.Should().Be(1);
    first.LastError.Should().Be("http_500");
    ShouldBeNear(first.NextAttemptAt, before, after, TimeSpan.FromMinutes(2));

    // not due yet: no second call
    await jobs.Drain(10);
    client.Calls.Should().HaveCount(1);

    await MakeDue(id);
    before = await DbNow();
    await jobs.Drain(10);
    after = await DbNow();
    var second = (await Row(id))!;
    second.Attempts.Should().Be(2);
    ShouldBeNear(second.NextAttemptAt, before, after, TimeSpan.FromMinutes(4));
    client.Calls.Should().HaveCount(2);
  }

  [Fact]
  public void The_back_off_doubles_and_is_capped()
  {
    LogtoUserDeletionJobs.BackoffMinutes(0).Should().Be(2);
    LogtoUserDeletionJobs.BackoffMinutes(1).Should().Be(4);
    LogtoUserDeletionJobs.BackoffMinutes(4).Should().Be(32);
    LogtoUserDeletionJobs.BackoffMinutes(5).Should().Be(60);
    LogtoUserDeletionJobs.BackoffMinutes(30).Should().Be(60);
  }

  [Fact]
  public void No_pod_clock_is_an_input_to_the_job_logic()
  {
    // due checks, leases and back-off are the database's now(): the job takes no TimeProvider at all, so a
    // skewed or far-future pod clock can neither steal a live lease nor push a stamp out of bounds
    typeof(LogtoUserDeletionJobs)
      .GetConstructors()
      .Single()
      .GetParameters()
      .Should()
      .NotContain(p => p.ParameterType == typeof(TimeProvider));
  }

  [Fact]
  public async Task A_job_that_succeeds_on_a_later_attempt_ends_done()
  {
    if (Conn == null)
      return;
    await using var db = await FreshDb();
    var id = NewId();
    var ok = false;
    var client = new FakeClient(_ => ok ? new LogtoDeleteOutcome(true, "http_204") : new LogtoDeleteOutcome(false, "timeout"));
    var jobs = Jobs(db, client);
    await jobs.Enqueue(id);
    await jobs.Drain(10);

    ok = true;
    await MakeDue(id);
    (await jobs.Drain(10)).Should().Be(1);

    var row = (await Row(id))!;
    row.DoneAt.Should().NotBeNull();
    row.LastError.Should().BeNull("a done job carries no stale error");
  }

  [Fact]
  public async Task Back_off_starts_at_the_database_time_of_the_failure_not_at_the_batch_start()
  {
    if (Conn == null)
      return;
    await using var db = await FreshDb();
    var first = NewId();
    var second = NewId();
    var client = new FakeClient(u =>
    {
      if (u == first)
        Thread.Sleep(3000); // the first job is slow; the second fails right after it
      return new LogtoDeleteOutcome(false, "http_500");
    });
    var jobs = Jobs(db, client);
    await jobs.Enqueue(first);
    await jobs.Enqueue(second);

    await jobs.Drain(10);
    var after = await DbNow();

    var late = (await Row(second))!;
    late.NextAttemptAt.Should().BeAfter(after.AddMinutes(2) - TimeSpan.FromSeconds(2), "counted from the failure, i.e. after the 3 s the first job took");
    late.NextAttemptAt.Should().BeOnOrBefore(after.AddMinutes(2) + TimeSpan.FromSeconds(1));
  }

  [Fact]
  public async Task While_disabled_no_call_is_made_and_the_job_waits_until_enabled()
  {
    if (Conn == null)
      return;
    await using var db = await FreshDb();
    var id = NewId();
    var client = new FakeClient(_ => new LogtoDeleteOutcome(true, "http_204"));
    await Jobs(db, client, enabled: true).Enqueue(id);

    (await Jobs(db, client, enabled: false).Drain(10)).Should().Be(0);

    client.Calls.Should().BeEmpty();
    var waiting = (await Row(id))!;
    waiting.DoneAt.Should().BeNull();
    waiting.Attempts.Should().Be(0, "a disabled drain does not even count an attempt");

    // the flag is turned on: the erasure done while it was off is deleted now
    (await Jobs(db, client, enabled: true).Drain(10)).Should().Be(1);
    client.Calls.Should().Equal(id);
  }

  [Fact]
  public async Task Neither_the_stored_error_nor_the_logs_contain_the_user_id_or_a_message()
  {
    if (Conn == null)
      return;
    await using var db = await FreshDb();
    var id = NewId();
    var log = new CapturingLogger();
    var client = new FakeClient(u => new LogtoDeleteOutcome(false, "http_500"));
    var jobs = Jobs(db, client, log: log);
    await jobs.Enqueue(id);

    await jobs.Drain(10);

    (await Row(id))!.LastError.Should().NotContain(id);
    log.Lines.Should().NotContain(l => l.Contains(id));
  }

  [Fact]
  public async Task A_client_exception_never_escapes_or_leaks()
  {
    if (Conn == null)
      return;
    await using var db = await FreshDb();
    var id = NewId();
    var log = new CapturingLogger();
    var jobs = Jobs(db, new ThrowingClient(), log: log);
    await jobs.Enqueue(id);

    var n = await jobs.Drain(10);

    n.Should().Be(0);
    (await Row(id))!.DoneAt.Should().BeNull();
    log.Lines.Should().NotContain(l => l.Contains(id) || l.Contains("secret-in-exception"));
  }

  private sealed class ThrowingClient : ILogtoUserClient
  {
    public Task<LogtoDeleteOutcome> DeleteUser(string userId, CancellationToken ct = default) =>
      throw new InvalidOperationException($"secret-in-exception {userId}");
  }

  [Fact]
  public async Task Shutdown_stops_before_the_next_logto_call_and_keeps_the_job()
  {
    if (Conn == null)
      return;
    await using var db = await FreshDb();
    var id = NewId();
    var client = new FakeClient(_ => new LogtoDeleteOutcome(true, "http_204"));
    var jobs = Jobs(db, client);
    await jobs.Enqueue(id);
    using var cts = new CancellationTokenSource();
    await cts.CancelAsync();

    var act = () => jobs.Drain(10, cts.Token);

    await act.Should().ThrowAsync<OperationCanceledException>();
    client.Calls.Should().BeEmpty();
    (await Row(id))!.DoneAt.Should().BeNull();
  }

  // ---- the job exists iff the erasure transaction committed ---------------------

  [Fact]
  public async Task An_enqueue_inside_a_committed_transaction_persists_exactly_one_job()
  {
    if (Conn == null)
      return;
    await using var db = await FreshDb();
    var id = NewId();
    var jobs = Jobs(db, new FakeClient(_ => new LogtoDeleteOutcome(true, "http_204")));
    var tx = new App.Modules.System.TransactionManager(NullLogger<App.Modules.System.TransactionManager>.Instance);

    var r = await tx.Start(async () =>
    {
      await jobs.Enqueue(id);
      return await jobs.Enqueue(id); // a retry inside the same transaction stays a single row
    });

    r.IsSuccess().Should().BeTrue();
    (await Row(id)).Should().NotBeNull();
    await using var check = NewDb();
    (await check.LogtoUserDeletionJobs.CountAsync(j => j.LogtoUserId == id)).Should().Be(1);
  }

  [Fact]
  public async Task An_enqueue_inside_a_rolled_back_transaction_leaves_no_job()
  {
    if (Conn == null)
      return;
    await using var db = await FreshDb();
    var id = NewId();
    var jobs = Jobs(db, new FakeClient(_ => new LogtoDeleteOutcome(true, "http_204")));
    var tx = new App.Modules.System.TransactionManager(NullLogger<App.Modules.System.TransactionManager>.Instance);

    var r = await tx.Start<CSharp_Result.Unit>(async () =>
    {
      await jobs.Enqueue(id);
      return new ApplicationException("a later erasure step failed");
    });

    r.IsFailure().Should().BeTrue();
    (await Row(id)).Should().BeNull("a rolled-back erasure must not queue a Logto deletion");
  }

  // ---- concurrent drains (two pods): lease / compare-and-set claim -----------------

  private static LogtoUserDeletionJobs Pod(MainDbContext db, ILogtoUserClient c) => Jobs(db, c);

  // holds a row lock from ANOTHER connection until disposed (a peer's open write)
  private sealed class RowLock : IAsyncDisposable
  {
    private readonly MainDbContext db = NewDb();
    private Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? tx;

    public async Task Take(string id)
    {
      this.tx = await this.db.Database.BeginTransactionAsync();
      await this.db.Database.ExecuteSqlRawAsync(
        "UPDATE \"LogtoUserDeletionJobs\" SET \"Attempts\" = \"Attempts\" WHERE \"LogtoUserId\" = {0}",
        id
      );
    }

    public async ValueTask DisposeAsync()
    {
      if (this.tx != null)
        await this.tx.RollbackAsync();
      await this.db.DisposeAsync();
    }
  }

  private sealed class BlockingClient(TaskCompletionSource entered, Task release, LogtoDeleteOutcome answer) : ILogtoUserClient
  {
    public int Calls;

    public async Task<LogtoDeleteOutcome> DeleteUser(string userId, CancellationToken ct = default)
    {
      Interlocked.Increment(ref this.Calls);
      entered.TrySetResult();
      await release;
      return answer;
    }
  }

  [Fact]
  public async Task A_leased_job_is_not_picked_up_by_a_second_pod_and_the_back_off_uses_the_claimed_attempts()
  {
    if (Conn == null)
      return;
    await using var seed = await FreshDb();
    var id = NewId();
    await Pod(seed, new FakeClient(_ => new LogtoDeleteOutcome(true, "x"))).Enqueue(id);

    var entered = new TaskCompletionSource();
    var release = new TaskCompletionSource();
    var a = new BlockingClient(entered, release.Task, new LogtoDeleteOutcome(false, "http_500"));
    await using var dbA = NewDb();
    var before = await DbNow();
    var drainA = Pod(dbA, a).Drain(10);
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

    // pod B runs a full drain while A is mid-attempt
    await using var dbB = NewDb();
    var b = new FakeClient(_ => new LogtoDeleteOutcome(true, "http_204"));
    (await Pod(dbB, b).Drain(10)).Should().Be(0);
    b.Calls.Should().BeEmpty("the job is leased by pod A");

    release.SetResult();
    await drainA;
    var after = await DbNow();
    var row = (await Row(id))!;
    row.Attempts.Should().Be(1);
    ShouldBeNear(row.NextAttemptAt, before, after, TimeSpan.FromMinutes(2));
    row.ClaimedUntil.Should().BeNull();
    row.ClaimToken.Should().BeNull();
  }

  [Fact]
  public async Task A_stale_snapshot_never_calls_logto_after_a_peer_completed_the_job()
  {
    if (Conn == null)
      return;
    await using var seed = await FreshDb();
    var id = NewId();
    await Pod(seed, new FakeClient(_ => new LogtoDeleteOutcome(true, "x"))).Enqueue(id);

    await using var dbA = NewDb();
    await using var dbB = NewDb();
    var a = new FakeClient(_ => new LogtoDeleteOutcome(true, "http_204"));
    var b = new FakeClient(_ => new LogtoDeleteOutcome(true, "http_204"));
    var podB = Pod(dbB, b);
    // B has READ the job (stale snapshot); only then does A finish it
    podB.AfterRead = async _ => await Pod(dbA, a).Drain(10);

    (await podB.Drain(10)).Should().Be(0);

    a.Calls.Should().Equal(id);
    b.Calls.Should().BeEmpty("the snapshot was stale: the peer already completed the job");
    (await Row(id))!.DoneAt.Should().NotBeNull();
  }

  [Fact]
  public async Task A_stale_snapshot_never_calls_logto_or_clobbers_the_back_off_after_a_peer_failed_it()
  {
    if (Conn == null)
      return;
    await using var seed = await FreshDb();
    var id = NewId();
    await Pod(seed, new FakeClient(_ => new LogtoDeleteOutcome(true, "x"))).Enqueue(id);

    await using var dbA = NewDb();
    await using var dbB = NewDb();
    var a = new FakeClient(_ => new LogtoDeleteOutcome(false, "http_500"));
    var b = new FakeClient(_ => new LogtoDeleteOutcome(false, "http_502"));
    var podB = Pod(dbB, b);
    var before = await DbNow();
    podB.AfterRead = async _ => await Pod(dbA, a).Drain(10);

    await podB.Drain(10);
    var after = await DbNow();

    b.Calls.Should().BeEmpty();
    var row = (await Row(id))!;
    row.Attempts.Should().Be(1, "exactly one failed attempt happened");
    row.LastError.Should().Be("http_500");
    ShouldBeNear(row.NextAttemptAt, before, after, TimeSpan.FromMinutes(2));
  }

  [Fact]
  public async Task Concurrent_drains_call_logto_exactly_once_per_job()
  {
    if (Conn == null)
      return;
    await using var seed = await FreshDb();
    var ids = Enumerable.Range(0, 6).Select(_ => NewId()).ToList();
    foreach (var id in ids)
      await Pod(seed, new FakeClient(_ => new LogtoDeleteOutcome(true, "x"))).Enqueue(id);
    var calls = new System.Collections.Concurrent.ConcurrentBag<string>();
    ILogtoUserClient Counting() =>
      new FakeClient(u =>
      {
        calls.Add(u);
        return new LogtoDeleteOutcome(true, "http_204");
      });

    var drains = Enumerable
      .Range(0, 4)
      .Select(async _ =>
      {
        await using var db = NewDb();
        return await Pod(db, Counting()).Drain(10);
      });
    var done = await Task.WhenAll(drains);

    done.Sum().Should().Be(6);
    calls.OrderBy(x => x).Should().Equal(ids.OrderBy(x => x), "each account was deleted by exactly one pod");
  }

  [Fact]
  public async Task A_lease_left_by_a_dead_pod_expires_and_the_job_is_retried()
  {
    if (Conn == null)
      return;
    await using var seed = await FreshDb();
    var id = NewId();
    await Pod(seed, new FakeClient(_ => new LogtoDeleteOutcome(true, "x"))).Enqueue(id);
    // a pod claimed the job and then died mid-attempt: its lease row is all that is left
    await Sql(
      "UPDATE \"LogtoUserDeletionJobs\" SET \"ClaimedUntil\" = now() + make_interval(secs => {0}), \"ClaimToken\" = {1} WHERE \"LogtoUserId\" = {2}",
      (int)LogtoUserDeletionJobs.Lease.TotalSeconds,
      Guid.NewGuid(),
      id
    );
    var alive = new FakeClient(_ => new LogtoDeleteOutcome(true, "http_204"));
    await using var db = NewDb();

    (await Pod(db, alive).Drain(10)).Should().Be(0);
    alive.Calls.Should().BeEmpty("the dead pod's lease is still running");

    await ExpireLease(id);
    (await Pod(db, alive).Drain(10)).Should().Be(1);
    (await Row(id))!.DoneAt.Should().NotBeNull();
  }

  [Fact]
  public async Task The_lease_is_stamped_from_the_database_clock_and_is_bounded()
  {
    if (Conn == null)
      return;
    await using var seed = await FreshDb();
    var id = NewId();
    await Pod(seed, new FakeClient(_ => new LogtoDeleteOutcome(true, "x"))).Enqueue(id);
    var entered = new TaskCompletionSource();
    var release = new TaskCompletionSource();
    var a = new BlockingClient(entered, release.Task, new LogtoDeleteOutcome(true, "http_204"));
    await using var dbA = NewDb();
    var before = await DbNow();
    var drain = Pod(dbA, a).Drain(10);
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
    var after = await DbNow();

    var row = (await Row(id))!;
    ShouldBeNear(row.ClaimedUntil, before, after, LogtoUserDeletionJobs.Lease);

    release.SetResult();
    await drain;
  }

  // ---- an expired lease while the first holder is still in flight -----------------------

  // pod A holds the job and is stuck in Logto; its lease expires; pod B takes over. Both may DELETE: success
  // and 404 are monotonic, and a stale FAILURE from A is fenced by the claim token.
  private static async Task<(string Id, TaskCompletionSource Release, Task<int> DrainA)> HolderInFlight(LogtoDeleteOutcome aAnswer)
  {
    await using var seed = await FreshDb();
    var id = NewId();
    await Pod(seed, new FakeClient(_ => new LogtoDeleteOutcome(true, "x"))).Enqueue(id);
    var entered = new TaskCompletionSource();
    var release = new TaskCompletionSource();
    var dbA = NewDb(); // lives until the test process ends the connection with the drain
    var drainA = Task.Run(async () =>
    {
      await using var _ = dbA;
      return await Pod(dbA, new BlockingClient(entered, release.Task, aAnswer)).Drain(10);
    });
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
    await ExpireLease(id);
    return (id, release, drainA);
  }

  [Fact]
  public async Task After_a_peer_took_over_an_expired_lease_a_stale_failure_cannot_undo_its_success()
  {
    if (Conn == null)
      return;
    var (id, release, drainA) = await HolderInFlight(new LogtoDeleteOutcome(false, "http_500"));
    await using var dbB = NewDb();
    var b = new FakeClient(_ => new LogtoDeleteOutcome(true, "http_204"));

    (await Pod(dbB, b).Drain(10)).Should().Be(1);
    b.Calls.Should().Equal(id); // the duplicate DELETE is fine
    release.SetResult();
    (await drainA).Should().Be(0);

    var row = (await Row(id))!;
    row.DoneAt.Should().NotBeNull("done is monotonic");
    row.Attempts.Should().Be(0, "the stale failure was fenced");
    row.LastError.Should().BeNull();
  }

  [Fact]
  public async Task After_a_peer_took_over_an_expired_lease_a_stale_failure_cannot_clobber_its_back_off()
  {
    if (Conn == null)
      return;
    var (id, release, drainA) = await HolderInFlight(new LogtoDeleteOutcome(false, "http_503"));
    await using var dbB = NewDb();
    var b = new FakeClient(_ => new LogtoDeleteOutcome(false, "http_500"));
    var before = await DbNow();
    await Pod(dbB, b).Drain(10);
    var after = await DbNow();
    var mid = (await Row(id))!;

    release.SetResult();
    await drainA;

    var row = (await Row(id))!;
    row.Attempts.Should().Be(1, "only the lease holder (B) counted an attempt");
    row.LastError.Should().Be("http_500");
    row.NextAttemptAt.Should().Be(mid.NextAttemptAt);
    ShouldBeNear(row.NextAttemptAt, before, after, TimeSpan.FromMinutes(2));
  }

  [Fact]
  public async Task A_late_success_from_the_first_holder_still_completes_the_job_after_a_peer_failed_it()
  {
    if (Conn == null)
      return;
    var (id, release, drainA) = await HolderInFlight(new LogtoDeleteOutcome(true, "http_404"));
    await using var dbB = NewDb();
    await Pod(dbB, new FakeClient(_ => new LogtoDeleteOutcome(false, "http_500"))).Drain(10);

    release.SetResult();
    (await drainA).Should().Be(1);

    (await Row(id))!.DoneAt.Should().NotBeNull("success/404 is monotonic whoever reports it");
  }

  // ---- the enqueue failure is sanitised --------------------------------------------------

  private sealed class CapturingTxLogger : ILogger<App.Modules.System.TransactionManager>
  {
    public List<string> Lines { get; } = [];

    public IDisposable? BeginScope<TState>(TState state)
      where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel l, EventId id, TState state, Exception? e, Func<TState, Exception?, string> f) =>
      this.Lines.Add(f(state, e) + (e?.ToString() ?? ""));
  }

  [Fact]
  public async Task A_failing_enqueue_returns_a_sanitised_failure_rolls_back_and_leaks_nothing_through_the_transaction_log()
  {
    if (Conn == null)
      return;
    await using var db = await FreshDb();
    var other = NewId();
    var marker = "PII-MARKER-" + new string('x', 140); // too long for varchar(128): the database refuses it
    var log = new CapturingLogger();
    var txLog = new CapturingTxLogger();
    var jobs = Jobs(db, new FakeClient(_ => new LogtoDeleteOutcome(true, "x")), log: log);
    var tx = new App.Modules.System.TransactionManager(txLog);

    var r = await tx.Start(async () =>
    {
      (await jobs.Enqueue(other)).IsSuccess().Should().BeTrue();
      return await jobs.Enqueue(marker);
    });

    r.IsFailure().Should().BeTrue("the erasure must roll back when its job cannot be written");
    var e = r.FailureOrDefault()!;
    e.Should().BeOfType<ApplicationException>();
    e.InnerException.Should().BeNull();
    e.Message.Should().NotContain("PII-MARKER").And.NotContain("varying").And.NotContain("INSERT");
    (await Row(other)).Should().BeNull("the earlier enqueue in the same transaction was rolled back too");
    txLog.Lines.Should().NotBeEmpty();
    txLog.Lines.Concat(log.Lines).Should().NotContain(l => l.Contains("PII-MARKER") || l.Contains("varying") || l.Contains("INSERT INTO"));
  }

  // ---- cancellation reaches persistence -----------------------------------------------

  [Fact]
  public async Task Cancellation_interrupts_a_claim_that_waits_on_a_locked_row()
  {
    if (Conn == null)
      return;
    await using var seed = await FreshDb();
    var id = NewId();
    await Jobs(seed, new FakeClient(_ => new LogtoDeleteOutcome(true, "x"))).Enqueue(id);
    await using var peer = new RowLock();
    await peer.Take(id);
    await using var db = NewDb();
    var client = new FakeClient(_ => new LogtoDeleteOutcome(true, "http_204"));
    using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));

    var act = () => Jobs(db, client).Drain(10, cts.Token).WaitAsync(TimeSpan.FromSeconds(20));

    await act.Should().ThrowAsync<OperationCanceledException>();
    client.Calls.Should().BeEmpty();
  }

  [Fact]
  public async Task Cancellation_interrupts_the_outcome_write_that_waits_on_a_locked_row()
  {
    if (Conn == null)
      return;
    await using var seed = await FreshDb();
    var id = NewId();
    await Jobs(seed, new FakeClient(_ => new LogtoDeleteOutcome(true, "x"))).Enqueue(id);
    await using var peer = new RowLock();
    await using var db = NewDb();
    // Logto answers, then a peer grabs the row: recording the outcome would wait for it
    var client = new FakeClient(_ =>
    {
      peer.Take(id).GetAwaiter().GetResult();
      return new LogtoDeleteOutcome(true, "http_204");
    });
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));

    var act = () => Jobs(db, client).Drain(10, cts.Token).WaitAsync(TimeSpan.FromSeconds(30));

    await act.Should().ThrowAsync<OperationCanceledException>();
    client.Calls.Should().Equal(id);
  }
}
