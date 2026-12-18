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
  ILogger<LogtoUserDeletionJobs> logger
) : ILogtoUserDeletionJobs
{
  public const int MaxBackoffMinutes = 60;

  // longer than a token request + a delete at their 15 s timeouts, shorter than the worker interval
  public static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

  // minutes to wait after the (attemptsSoFar+1)th failed attempt: 2, 4, 8 ... capped
  public static int BackoffMinutes(int attemptsSoFar) =>
    (int)Math.Min(Math.Pow(2, Math.Min(attemptsSoFar + 1, 10)), MaxBackoffMinutes);

  // test seam: runs after the due jobs were read and before the first one is claimed (a "stale snapshot")
  public Func<LogtoUserDeletionJobData, Task>? AfterRead { get; set; }

  // EVERY time decision (due, lease, back-off, created/done stamps) is taken by the DATABASE clock
  // (now() inside the statement), never by a pod's wall clock: pods with skewed clocks can neither steal
  // a live lease early nor push NextAttemptAt/ClaimedUntil far into the future.

  // ONE atomic statement on the caller's transaction (unique index on LogtoUserId): the job exists
  // iff the erasure commits, and a second enqueue for the same user changes nothing.
  public async Task<Result<Unit>> Enqueue(string userId)
  {
    try
    {
      await db.Database.ExecuteSqlRawAsync(
        "INSERT INTO \"LogtoUserDeletionJobs\" (\"Id\", \"LogtoUserId\", \"Attempts\", \"CreatedAt\") "
          + "VALUES ({0}, {1}, 0, now()) ON CONFLICT (\"LogtoUserId\") DO NOTHING",
        Guid.NewGuid(),
        userId
      );
      return new Unit();
    }
    catch (Exception e)
    {
      // The driver's exception can carry the failing value or SQL; the caller (the transaction manager)
      // logs the failure it gets back in full. So hand back a SANITIZED failure (type only, no message,
      // no inner exception). Returning a failure still makes the erasure transaction roll back.
      var type = e.GetType().Name;
      logger.LogError("Failed to queue a Logto user deletion ({Type})", type);
      db.ChangeTracker.Clear();
      return new ApplicationException($"Failed to queue a Logto user deletion ({type})");
    }
  }

  public async Task<int> Drain(int limit, CancellationToken ct = default)
  {
    // disabled = no query and no HTTP call: the jobs wait, durable, for the flag to be turned on
    if (!options.Value.Enabled)
      return 0;
    try
    {
      // due, unleased jobs only, longest-waiting first
      var jobs = await db
        .LogtoUserDeletionJobs.FromSqlRaw(
          "SELECT * FROM \"LogtoUserDeletionJobs\" WHERE \"DoneAt\" IS NULL "
            + "AND (\"NextAttemptAt\" IS NULL OR \"NextAttemptAt\" <= now()) "
            + "AND (\"ClaimedUntil\" IS NULL OR \"ClaimedUntil\" <= now())"
        )
        .AsNoTracking()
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
        var token = Guid.NewGuid();
        var claimed = await db.Database.ExecuteSqlRawAsync(
          "UPDATE \"LogtoUserDeletionJobs\" SET \"ClaimedUntil\" = now() + make_interval(secs => {0}), \"ClaimToken\" = {1} "
            + "WHERE \"Id\" = {2} AND \"DoneAt\" IS NULL AND \"Attempts\" = {3} "
            + "AND (\"NextAttemptAt\" IS NULL OR \"NextAttemptAt\" <= now()) "
            + "AND (\"ClaimedUntil\" IS NULL OR \"ClaimedUntil\" <= now())",
          [(int)Lease.TotalSeconds, token, j.Id, j.Attempts],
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
          // confirmed gone: monotonic and always correct to record, whoever holds the lease now (a
          // duplicate DELETE after an expired lease is harmless: success and 404 both mean done)
          var marked = await db.Database.ExecuteSqlRawAsync(
            "UPDATE \"LogtoUserDeletionJobs\" SET \"DoneAt\" = now(), \"LastError\" = NULL, \"ClaimedUntil\" = NULL, \"ClaimToken\" = NULL "
              + "WHERE \"Id\" = {0} AND \"DoneAt\" IS NULL",
            [j.Id],
            ct
          );
          if (marked > 0)
            done++;
        }
        else
        {
          failed++;
          var msg = r.Detail.Length > 64 ? r.Detail[..64] : r.Detail;
          // only the lease holder writes a failure (ClaimToken fence): a stale failure from a pod whose
          // lease expired can neither bump the attempts nor reset a peer's lease or back-off. The
          // back-off starts at the DATABASE's now() and is sized from the claimed attempt count.
          await db.Database.ExecuteSqlRawAsync(
            "UPDATE \"LogtoUserDeletionJobs\" SET \"Attempts\" = {0}, \"LastError\" = {1}, "
              + "\"NextAttemptAt\" = now() + make_interval(mins => {2}), \"ClaimedUntil\" = NULL, \"ClaimToken\" = NULL "
              + "WHERE \"Id\" = {3} AND \"DoneAt\" IS NULL AND \"ClaimToken\" = {4}",
            [j.Attempts + 1, msg, BackoffMinutes(j.Attempts), j.Id, token],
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
