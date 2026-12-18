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

  internal sealed class Clock(DateTimeOffset start) : TimeProvider
  {
    public DateTimeOffset Now { get; set; } = start;

    public override DateTimeOffset GetUtcNow() => this.Now;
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

  internal static readonly DateTimeOffset T0 = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

  internal static LogtoUserDeletionJobs Jobs(
    MainDbContext db,
    ILogtoUserClient client,
    bool enabled = true,
    Clock? clock = null,
    ILogger<LogtoUserDeletionJobs>? log = null
  ) =>
    new(
      db,
      client,
      Options.Create(new LogtoUserDeletionOption { Enabled = enabled }),
      clock ?? new Clock(T0),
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
    var clock = new Clock(T0);
    var client = new FakeClient(_ => new LogtoDeleteOutcome(false, "http_500"));
    var jobs = Jobs(db, client, clock: clock);
    await jobs.Enqueue(id);

    (await jobs.Drain(10)).Should().Be(0);
    var first = (await Row(id))!;
    first.DoneAt.Should().BeNull();
    first.Attempts.Should().Be(1);
    first.LastError.Should().Be("http_500");
    first.NextAttemptAt.Should().Be(T0.UtcDateTime.AddMinutes(2));

    // not due yet: no second call
    await jobs.Drain(10);
    client.Calls.Should().HaveCount(1);

    clock.Now = T0.AddMinutes(3);
    await jobs.Drain(10);
    var second = (await Row(id))!;
    second.Attempts.Should().Be(2);
    second.NextAttemptAt.Should().Be(T0.UtcDateTime.AddMinutes(3).AddMinutes(4));
    client.Calls.Should().HaveCount(2);
  }

  [Fact]
  public async Task The_back_off_is_capped()
  {
    LogtoUserDeletionJobs.NextAttempt(T0.UtcDateTime, 30).Should().Be(T0.UtcDateTime.AddMinutes(60));
  }

  [Fact]
  public async Task A_job_that_succeeds_on_a_later_attempt_ends_done()
  {
    if (Conn == null)
      return;
    await using var db = await FreshDb();
    var id = NewId();
    var clock = new Clock(T0);
    var ok = false;
    var client = new FakeClient(_ => ok ? new LogtoDeleteOutcome(true, "http_204") : new LogtoDeleteOutcome(false, "timeout"));
    var jobs = Jobs(db, client, clock: clock);
    await jobs.Enqueue(id);
    await jobs.Drain(10);

    ok = true;
    clock.Now = T0.AddHours(1);
    (await jobs.Drain(10)).Should().Be(1);

    var row = (await Row(id))!;
    row.DoneAt.Should().NotBeNull();
    row.LastError.Should().BeNull("a done job carries no stale error");
  }

  [Fact]
  public async Task Back_off_counts_from_when_the_attempt_failed_not_from_the_batch_start()
  {
    if (Conn == null)
      return;
    await using var db = await FreshDb();
    var clock = new Clock(T0);
    var first = NewId();
    var second = NewId();
    // the first job takes 3 minutes; the second fails right after it
    var client = new FakeClient(u =>
    {
      if (u == first)
        clock.Now = clock.Now.AddMinutes(3);
      return new LogtoDeleteOutcome(false, "http_500");
    });
    var jobs = Jobs(db, client, clock: clock);
    await jobs.Enqueue(first);
    await jobs.Enqueue(second);

    await jobs.Drain(10);

    var late = (await Row(second))!;
    late.NextAttemptAt.Should().BeAfter(clock.Now.UtcDateTime, "a retry is never due before the back-off has elapsed");
    late.NextAttemptAt.Should().Be(clock.Now.UtcDateTime.AddMinutes(2));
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

  private static LogtoUserDeletionJobs Pod(MainDbContext db, ILogtoUserClient c, Clock clock) => Jobs(db, c, clock: clock);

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
    var clock = new Clock(T0);
    await Pod(seed, new FakeClient(_ => new LogtoDeleteOutcome(true, "x")), clock).Enqueue(id);

    var entered = new TaskCompletionSource();
    var release = new TaskCompletionSource();
    var a = new BlockingClient(entered, release.Task, new LogtoDeleteOutcome(false, "http_500"));
    await using var dbA = NewDb();
    var drainA = Pod(dbA, a, clock).Drain(10);
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

    // pod B runs a full drain while A is mid-attempt
    await using var dbB = NewDb();
    var b = new FakeClient(_ => new LogtoDeleteOutcome(true, "http_204"));
    (await Pod(dbB, b, clock).Drain(10)).Should().Be(0);
    b.Calls.Should().BeEmpty("the job is leased by pod A");

    release.SetResult();
    await drainA;
    var row = (await Row(id))!;
    row.Attempts.Should().Be(1);
    row.NextAttemptAt.Should().Be(T0.UtcDateTime.AddMinutes(2));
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
    var clock = new Clock(T0);
    await Pod(seed, new FakeClient(_ => new LogtoDeleteOutcome(true, "x")), clock).Enqueue(id);

    await using var dbA = NewDb();
    await using var dbB = NewDb();
    var a = new FakeClient(_ => new LogtoDeleteOutcome(true, "http_204"));
    var b = new FakeClient(_ => new LogtoDeleteOutcome(true, "http_204"));
    var podB = Pod(dbB, b, clock);
    // B has READ the job (stale snapshot); only then does A finish it
    podB.AfterRead = async _ => await Pod(dbA, a, clock).Drain(10);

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
    var clock = new Clock(T0);
    await Pod(seed, new FakeClient(_ => new LogtoDeleteOutcome(true, "x")), clock).Enqueue(id);

    await using var dbA = NewDb();
    await using var dbB = NewDb();
    var a = new FakeClient(_ => new LogtoDeleteOutcome(false, "http_500"));
    var b = new FakeClient(_ => new LogtoDeleteOutcome(false, "http_502"));
    var podB = Pod(dbB, b, clock);
    podB.AfterRead = async _ => await Pod(dbA, a, clock).Drain(10);

    await podB.Drain(10);

    b.Calls.Should().BeEmpty();
    var row = (await Row(id))!;
    row.Attempts.Should().Be(1, "exactly one failed attempt happened");
    row.LastError.Should().Be("http_500");
    row.NextAttemptAt.Should().Be(T0.UtcDateTime.AddMinutes(2));
  }

  [Fact]
  public async Task Concurrent_drains_call_logto_exactly_once_per_job()
  {
    if (Conn == null)
      return;
    await using var seed = await FreshDb();
    var clock = new Clock(T0);
    var ids = Enumerable.Range(0, 6).Select(_ => NewId()).ToList();
    foreach (var id in ids)
      await Pod(seed, new FakeClient(_ => new LogtoDeleteOutcome(true, "x")), clock).Enqueue(id);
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
        return await Pod(db, Counting(), clock).Drain(10);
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
    var clock = new Clock(T0);
    await Pod(seed, new FakeClient(_ => new LogtoDeleteOutcome(true, "x")), clock).Enqueue(id);
    // a pod claimed the job and then died mid-attempt: its lease row is all that is left
    await seed.Database.ExecuteSqlRawAsync(
      "UPDATE \"LogtoUserDeletionJobs\" SET \"ClaimedUntil\" = {0}, \"ClaimToken\" = {1} WHERE \"LogtoUserId\" = {2}",
      (T0 + LogtoUserDeletionJobs.Lease).UtcDateTime,
      Guid.NewGuid(),
      id
    );
    var alive = new FakeClient(_ => new LogtoDeleteOutcome(true, "http_204"));
    await using var db = NewDb();

    (await Pod(db, alive, clock).Drain(10)).Should().Be(0);
    alive.Calls.Should().BeEmpty("the dead pod's lease is still running");

    clock.Now = T0 + LogtoUserDeletionJobs.Lease + TimeSpan.FromSeconds(1);
    (await Pod(db, alive, clock).Drain(10)).Should().Be(1);
    (await Row(id))!.DoneAt.Should().NotBeNull();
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
