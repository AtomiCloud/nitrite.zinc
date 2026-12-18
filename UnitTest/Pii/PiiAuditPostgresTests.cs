using App.Modules.Pii.Data;
using App.StartUp.Database;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Pii;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using UnitTest.Cards;

namespace UnitTest.Pii;

// The SQL half of the PII audit, against a REAL Postgres: the migration
// applies, attempts are counted under a per-actor lock (parallel requests
// cannot slip past the limit), rows are append-only (UPDATE and DELETE are
// rejected by the trigger), and the audit page filters.
//
// Opt-in like the card Postgres tests: set ZINC_TEST_PG="Host=127.0.0.1;Port=15477;Database=pii;Username=pii;Password=pw".
// Without it every test returns immediately.
public class PiiAuditPostgresTests
{
  private static readonly string? Conn = Environment.GetEnvironmentVariable("ZINC_TEST_PG");

  private sealed class Monitor(Dictionary<string, DatabaseOption> v)
    : IOptionsMonitor<Dictionary<string, DatabaseOption>>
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

  private static async Task<PiiAuditRepository> Repo()
  {
    var db = NewDb();
    await PgMigrate.Once(db);
    return new PiiAuditRepository(db, TimeProvider.System, NullLogger<PiiAuditRepository>.Instance);
  }

  private static PiiRevealAuditRecord Draft(string actor, string subject = "subject-1") =>
    new()
    {
      ActorUserId = actor,
      ActorUsername = "staffer",
      SubjectUserId = subject,
      Reason = "support_request",
      Outcome = PiiRevealOutcome.Mismatch,
      RequesterIp = "203.0.113.1",
    };

  private static Task<Result<PiiReveal>> Loaded() =>
    Task.FromResult(
      (Result<PiiReveal>)
        new PiiReveal
        {
          SubjectUserId = "subject-1",
          RevealedAt = DateTime.UtcNow,
          ExpiresAt = DateTime.UtcNow.AddMinutes(5),
          Passengers = [],
          Bookings = [],
          BookingsTruncated = false,
        }
    );

  private static string NewActor() => "actor_" + Guid.NewGuid().ToString("N");

  [Fact]
  public async Task Attempts_are_recorded_and_the_sixth_in_the_window_is_rate_limited()
  {
    if (Conn is null)
      return;
    var repo = await Repo();
    var actor = NewActor();

    var outcomes = new List<PiiRevealOutcome>();
    for (var i = 0; i < 7; i++)
    {
      var r = await repo.RecordAttempt(Draft(actor), 5, TimeSpan.FromMinutes(10), _ => i % 2 == 0, Loaded);
      outcomes.Add(r.SuccessOrDefault()!.Audit.Record.Outcome);
    }

    outcomes.Should().Equal(
      PiiRevealOutcome.Success, PiiRevealOutcome.Mismatch, PiiRevealOutcome.Success, PiiRevealOutcome.Mismatch,
      PiiRevealOutcome.Success, PiiRevealOutcome.RateLimited, PiiRevealOutcome.RateLimited);
  }

  [Fact]
  public async Task Rate_limited_rows_report_when_to_retry_and_do_not_call_the_username_check()
  {
    if (Conn is null)
      return;
    var repo = await Repo();
    var actor = NewActor();
    for (var i = 0; i < 5; i++)
      await repo.RecordAttempt(Draft(actor), 5, TimeSpan.FromMinutes(10), _ => false, Loaded);
    var called = false;

    var limited = await repo.RecordAttempt(Draft(actor), 5, TimeSpan.FromMinutes(10), _ =>
    {
      called = true;
      return true;
    }, Loaded);

    called.Should().BeFalse();
    var attempt = limited.SuccessOrDefault()!;
    attempt.Audit.Record.Outcome.Should().Be(PiiRevealOutcome.RateLimited);
    attempt.RetryAfter!.Value.Should().BeGreaterThan(TimeSpan.FromMinutes(9)).And.BeLessThanOrEqualTo(TimeSpan.FromMinutes(10));
  }

  [Fact]
  public async Task Parallel_attempts_cannot_slip_past_the_limit()
  {
    if (Conn is null)
      return;
    var actor = NewActor();

    var results = await Task.WhenAll(
      Enumerable.Range(0, 20).Select(async _ =>
      {
        var repo = await Repo();
        var r = await repo.RecordAttempt(Draft(actor), 5, TimeSpan.FromMinutes(10), _ => false, Loaded);
        return r.SuccessOrDefault()!.Audit.Record.Outcome;
      })
    );

    results.Count(o => o == PiiRevealOutcome.Mismatch).Should().Be(5);
    results.Count(o => o == PiiRevealOutcome.RateLimited).Should().Be(15);
  }

  [Fact]
  public async Task A_failing_payload_read_writes_nothing_and_fails()
  {
    if (Conn is null)
      return;
    var repo = await Repo();
    var actor = NewActor();

    var r = await repo.RecordAttempt(
      Draft(actor),
      5,
      TimeSpan.FromMinutes(10),
      _ => true,
      () => Task.FromResult((Result<PiiReveal>)new InvalidOperationException("db down"))
    );

    r.IsFailure().Should().BeTrue();
    var page = await repo.Search(new PiiAuditSearch { ActorUserId = actor });
    page.SuccessOrDefault()!.Total.Should().Be(0);
  }

  [Fact]
  public async Task Scoped_rows_do_not_count_toward_the_username_limit()
  {
    if (Conn is null)
      return;
    var repo = await Repo();
    var actor = NewActor();
    for (var i = 0; i < 8; i++)
      await repo.Add(Draft(actor) with
      {
        Kind = PiiAccessKind.ManualPayout,
        Outcome = PiiRevealOutcome.Success,
        WithdrawalId = Guid.NewGuid(),
      });

    var r = await repo.RecordAttempt(Draft(actor), 5, TimeSpan.FromMinutes(10), _ => true, Loaded);

    r.SuccessOrDefault()!.Audit.Record.Outcome.Should().Be(PiiRevealOutcome.Success);
  }

  [Fact]
  public async Task Rows_cannot_be_updated_or_deleted()
  {
    if (Conn is null)
      return;
    var repo = await Repo();
    var row = (await repo.Add(Draft(NewActor()))).SuccessOrDefault()!;
    await using var db = NewDb();

    var update = async () => await db.Database.ExecuteSqlRawAsync(
      "UPDATE \"PiiRevealAudits\" SET \"Reason\" = 'edited' WHERE \"Id\" = {0}", row.Id);
    var delete = async () => await db.Database.ExecuteSqlRawAsync(
      "DELETE FROM \"PiiRevealAudits\" WHERE \"Id\" = {0}", row.Id);

    (await update.Should().ThrowAsync<Exception>()).Which.ToString().Should().Contain("append-only");
    (await delete.Should().ThrowAsync<Exception>()).Which.ToString().Should().Contain("append-only");
    var truncate = async () => await db.Database.ExecuteSqlRawAsync("TRUNCATE TABLE \"PiiRevealAudits\"");
    (await truncate.Should().ThrowAsync<Exception>()).Which.ToString().Should().Contain("append-only");
    var still = await repo.Search(new PiiAuditSearch { ActorUserId = row.Record.ActorUserId });
    still.SuccessOrDefault()!.Items.Single().Record.Reason.Should().Be("support_request");
  }

  [Fact]
  public async Task Search_filters_by_subject_actor_kind_and_time_and_pages_newest_first()
  {
    if (Conn is null)
      return;
    var repo = await Repo();
    var actor = NewActor();
    var subject = "subject_" + Guid.NewGuid().ToString("N");
    for (var i = 0; i < 3; i++)
      await repo.Add(Draft(actor, subject) with { Reason = $"r{i}" });
    await repo.Add(Draft(actor, subject) with { Kind = PiiAccessKind.BookingAccess, BookingId = Guid.NewGuid(), Outcome = PiiRevealOutcome.Success });
    var since = DateTime.UtcNow.AddMinutes(-1);

    var all = (await repo.Search(new PiiAuditSearch { SubjectUserId = subject })).SuccessOrDefault()!;
    var kind = (await repo.Search(new PiiAuditSearch { ActorUserId = actor, Kind = PiiAccessKind.BookingAccess })).SuccessOrDefault()!;
    var paged = (await repo.Search(new PiiAuditSearch { ActorUserId = actor, Page = 2, PageSize = 3 })).SuccessOrDefault()!;
    var future = (await repo.Search(new PiiAuditSearch { ActorUserId = actor, From = DateTime.UtcNow.AddHours(1) })).SuccessOrDefault()!;
    var recent = (await repo.Search(new PiiAuditSearch { ActorUserId = actor, From = since })).SuccessOrDefault()!;

    all.Total.Should().Be(4);
    all.Items.Select(i => i.CreatedAt).Should().BeInDescendingOrder();
    kind.Total.Should().Be(1);
    kind.Items[0].Record.BookingId.Should().NotBeNull();
    paged.Total.Should().Be(4);
    paged.Items.Should().HaveCount(1);
    future.Total.Should().Be(0);
    recent.Total.Should().Be(4);
  }

  [Fact]
  public async Task A_failed_audit_write_does_not_stay_tracked_so_the_failed_row_is_the_only_new_row()
  {
    if (Conn is null)
      return;
    var repo = await Repo();
    var actor = NewActor();

    // the column is varchar(256): this row cannot be saved
    var broken = await repo.RecordAttempt(
      Draft(actor) with { ActorUsername = new string('x', 400) },
      5,
      TimeSpan.FromMinutes(10),
      _ => false,
      Loaded
    );
    var failed = await repo.Add(Draft(actor) with { Outcome = PiiRevealOutcome.Failed });
    var page = await repo.Search(new PiiAuditSearch { ActorUserId = actor, Page = 1, PageSize = 50 });

    broken.IsFailure().Should().BeTrue();
    failed.IsSuccess().Should().BeTrue("the failed-event write must not drag the rejected row along");
    page.SuccessOrDefault()!.Items.Should().ContainSingle().Which.Record.Outcome.Should().Be(PiiRevealOutcome.Failed);
  }

  [Fact]
  public async Task A_throttled_attempt_takes_no_lock_on_the_subject_user()
  {
    if (Conn is null)
      return;
    var repo = await Repo();
    var actor = NewActor();
    var subject = "locked_" + Guid.NewGuid().ToString("N");
    await using (var seed = NewDb())
    {
      seed.Users.Add(new App.Modules.Users.Data.UserData { Id = subject, Username = subject });
      await seed.SaveChangesAsync();
    }
    for (var i = 0; i < 5; i++)
      await repo.RecordAttempt(Draft(actor, subject), 5, TimeSpan.FromMinutes(10), _ => false, Loaded);

    // another connection holds the subject row exclusively (a rename in flight)
    await using var holder = NewDb();
    await using var tx = await holder.Database.BeginTransactionAsync();
    await holder.Database.ExecuteSqlRawAsync("SELECT 1 FROM \"Users\" WHERE \"Id\" = {0} FOR UPDATE", subject);

    var limited = repo.RecordAttempt(Draft(actor, subject), 5, TimeSpan.FromMinutes(10), _ => true, Loaded);
    var done = await Task.WhenAny(limited, Task.Delay(TimeSpan.FromSeconds(5)));

    done.Should().BeSameAs(limited, "a throttled request must not wait for the subject's row lock");
    (await limited).SuccessOrDefault()!.Audit.Record.Outcome.Should().Be(PiiRevealOutcome.RateLimited);
  }
}
