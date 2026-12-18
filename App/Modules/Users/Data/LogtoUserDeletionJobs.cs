using System.ComponentModel.DataAnnotations;
using App.StartUp.Database;
using App.StartUp.Options;
using CSharp_Result;
using Domain.User;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace App.Modules.Users.Data;

public class LogtoUserDeletionJobData
{
  public Guid Id { get; set; }

  // the zinc user id == the Logto user id (JWT sub)
  [MaxLength(128)]
  public string LogtoUserId { get; set; } = string.Empty;

  public int Attempts { get; set; }

  // a short PII-free code ("http_500", "timeout"), never a response body or an exception message
  [MaxLength(512)]
  public string? LastError { get; set; }

  public DateTime CreatedAt { get; set; }

  // exponential back-off: an account Logto keeps refusing must not sit at the head of the queue
  public DateTime? NextAttemptAt { get; set; }

  public DateTime? DoneAt { get; set; }

  // a short LEASE taken before Logto is called, so two pods never work on the same job at once. A pod
  // that dies mid-attempt simply lets the lease expire.
  public DateTime? ClaimedUntil { get; set; }

  public Guid? ClaimToken { get; set; }
}

public class LogtoUserDeletionJobs(
  MainDbContext db,
  ILogtoUserClient client,
  IOptions<LogtoUserDeletionOption> options,
  TimeProvider clock,
  ILogger<LogtoUserDeletionJobs> logger
) : ILogtoUserDeletionJobs
{
  public const int MaxBackoffMinutes = 60;

  // longer than a token request + a delete at their 15 s timeouts, shorter than the worker interval
  public static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

  public static DateTime NextAttempt(DateTime now, int attemptsSoFar) =>
    now.AddMinutes(Math.Min(Math.Pow(2, Math.Min(attemptsSoFar + 1, 10)), MaxBackoffMinutes));

  // test seam: runs after the due jobs were read and before the first one is claimed (a "stale snapshot")
  public Func<LogtoUserDeletionJobData, Task>? AfterRead { get; set; }

  // ONE atomic statement on the caller's transaction (unique index on LogtoUserId): the job exists
  // iff the erasure commits, and a second enqueue for the same user changes nothing.
  public async Task<Result<Unit>> Enqueue(string userId)
  {
    try
    {
      var now = clock.GetUtcNow().UtcDateTime;
      await db.Database.ExecuteSqlRawAsync(
        "INSERT INTO \"LogtoUserDeletionJobs\" (\"Id\", \"LogtoUserId\", \"Attempts\", \"CreatedAt\") "
          + "VALUES ({0}, {1}, 0, {2}) ON CONFLICT (\"LogtoUserId\") DO NOTHING",
        Guid.NewGuid(),
        userId,
        now
      );
      return new Unit();
    }
    catch (Exception e)
    {
      logger.LogError("Failed to queue a Logto user deletion ({Type})", e.GetType().Name);
      db.ChangeTracker.Clear();
      return e;
    }
  }

  public async Task<int> Drain(int limit, CancellationToken ct = default)
  {
    // disabled = no query and no HTTP call: the jobs wait, durable, for the flag to be turned on
    if (!options.Value.Enabled)
      return 0;
    try
    {
      var due = clock.GetUtcNow().UtcDateTime;
      // due, unleased jobs only, longest-waiting first
      var jobs = await db
        .LogtoUserDeletionJobs.AsNoTracking()
        .Where(j =>
          j.DoneAt == null
          && (j.NextAttemptAt == null || j.NextAttemptAt <= due)
          && (j.ClaimedUntil == null || j.ClaimedUntil <= due)
        )
        .OrderBy(j => j.NextAttemptAt ?? j.CreatedAt)
        .Take(limit)
        .ToListAsync(ct);
      var done = 0;
      var failed = 0;
      foreach (var j in jobs)
      {
        ct.ThrowIfCancellationRequested(); // no new Logto call once stop began
        if (this.AfterRead != null)
          await this.AfterRead(j);

        // CLAIM (compare-and-set on what we read): only the pod whose UPDATE matches calls Logto. A
        // peer that completed, backed off or claimed this job since we read it makes this match
        // nothing, so a stale snapshot never reaches Logto.
        var now = clock.GetUtcNow().UtcDateTime;
        var token = Guid.NewGuid();
        var until = now + Lease;
        var claimed = await db
          .LogtoUserDeletionJobs.Where(x =>
            x.Id == j.Id
            && x.DoneAt == null
            && x.Attempts == j.Attempts
            && (x.NextAttemptAt == null || x.NextAttemptAt <= now)
            && (x.ClaimedUntil == null || x.ClaimedUntil <= now)
          )
          .ExecuteUpdateAsync(
            s => s.SetProperty(x => x.ClaimedUntil, until).SetProperty(x => x.ClaimToken, token),
            ct
          );
        if (claimed == 0)
          continue;

        LogtoDeleteOutcome r;
        try
        {
          r = await client.DeleteUser(j.LogtoUserId, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
          // a client bug must still back off (never an endless lease-expiry loop) and leak nothing
          logger.LogWarning("Logto user deletion client failed ({Type})", e.GetType().Name);
          r = new LogtoDeleteOutcome(false, "client_error");
        }
        if (r.Done)
        {
          var finished = clock.GetUtcNow().UtcDateTime;
          // confirmed gone: always correct to record, whoever holds the lease now
          var marked = await db
            .LogtoUserDeletionJobs.Where(x => x.Id == j.Id && x.DoneAt == null)
            .ExecuteUpdateAsync(
              s =>
                s.SetProperty(x => x.DoneAt, finished)
                  .SetProperty(x => x.LastError, (string?)null)
                  .SetProperty(x => x.ClaimedUntil, (DateTime?)null)
                  .SetProperty(x => x.ClaimToken, (Guid?)null),
              ct
            );
          if (marked > 0)
            done++;
        }
        else
        {
          failed++;
          var msg = r.Detail.Length > 64 ? r.Detail[..64] : r.Detail;
          // back-off from the value we CLAIMED (not a stale read) and from when the attempt FAILED
          var next = NextAttempt(clock.GetUtcNow().UtcDateTime, j.Attempts);
          // only the lease holder writes the outcome
          await db
            .LogtoUserDeletionJobs.Where(x => x.Id == j.Id && x.DoneAt == null && x.ClaimToken == token)
            .ExecuteUpdateAsync(
              s =>
                s.SetProperty(x => x.Attempts, j.Attempts + 1)
                  .SetProperty(x => x.LastError, msg)
                  .SetProperty(x => x.NextAttemptAt, next)
                  .SetProperty(x => x.ClaimedUntil, (DateTime?)null)
                  .SetProperty(x => x.ClaimToken, (Guid?)null),
              ct
            );
        }
      }
      if (failed > 0)
        logger.LogWarning("Logto user deletion: {Failed} of {Total} job(s) failed and will be retried", failed, jobs.Count);
      return done;
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw; // shutdown or budget spent, not a failure: unfinished jobs remain for the next worker
    }
    catch (Exception e) when (ct.IsCancellationRequested)
    {
      // the driver surfaced the cancellation as another exception type
      logger.LogWarning("Logto user deletion drain cancelled ({Type})", e.GetType().Name);
      throw new OperationCanceledException(ct);
    }
    catch (Exception e)
    {
      logger.LogError("Logto user deletion drain failed ({Type})", e.GetType().Name);
      return 0;
    }
  }
}
