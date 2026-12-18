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

  public static DateTime NextAttempt(DateTime now, int attemptsSoFar) =>
    now.AddMinutes(Math.Min(Math.Pow(2, Math.Min(attemptsSoFar + 1, 10)), MaxBackoffMinutes));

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
      var jobs = await db
        .LogtoUserDeletionJobs.AsNoTracking()
        .Where(j => j.DoneAt == null && (j.NextAttemptAt == null || j.NextAttemptAt <= due))
        .OrderBy(j => j.NextAttemptAt ?? j.CreatedAt)
        .Take(limit)
        .ToListAsync(ct);
      var done = 0;
      var failed = 0;
      foreach (var j in jobs)
      {
        ct.ThrowIfCancellationRequested(); // no new Logto call once stop began
        var r = await client.DeleteUser(j.LogtoUserId, ct);
        if (r.Done)
        {
          var now = clock.GetUtcNow().UtcDateTime;
          var marked = await db
            .LogtoUserDeletionJobs.Where(x => x.Id == j.Id && x.DoneAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.DoneAt, now).SetProperty(x => x.LastError, (string?)null));
          if (marked > 0)
            done++;
        }
        else
        {
          failed++;
          var msg = r.Detail.Length > 64 ? r.Detail[..64] : r.Detail;
          // back-off counts from when the attempt FAILED, not from the start of the batch
          var next = NextAttempt(clock.GetUtcNow().UtcDateTime, j.Attempts);
          await db
            .LogtoUserDeletionJobs.Where(x => x.Id == j.Id && x.DoneAt == null)
            .ExecuteUpdateAsync(s =>
              s.SetProperty(x => x.Attempts, x => x.Attempts + 1)
                .SetProperty(x => x.LastError, msg)
                .SetProperty(x => x.NextAttemptAt, next)
            );
        }
      }
      if (failed > 0)
        logger.LogWarning("Logto user deletion: {Failed} of {Total} job(s) failed and will be retried", failed, jobs.Count);
      return done;
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw; // shutdown, not a failure: unfinished jobs remain for the next worker
    }
    catch (Exception e)
    {
      logger.LogError("Logto user deletion drain failed ({Type})", e.GetType().Name);
      return 0;
    }
  }
}
