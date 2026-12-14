using System.ComponentModel.DataAnnotations;
using App.StartUp.Database;
using CSharp_Result;
using Domain.Booking;
using Domain.User;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Bookings.Data;

public class TicketDeletionJobData
{
  public Guid Id { get; set; }

  [MaxLength(512)]
  public string ObjectKey { get; set; } = string.Empty;

  public int Attempts { get; set; }

  [MaxLength(512)]
  public string? LastError { get; set; }

  public DateTime CreatedAt { get; set; }

  // exponential back-off: a job the storage keeps refusing must not sit at the head of the queue
  public DateTime? NextAttemptAt { get; set; }

  public DateTime? DoneAt { get; set; }

  // bumped every time the job is REOPENED (a reference to the object was removed). Every decision of
  // the drain is one statement guarded by the generation it read, so a reopen in between always wins.
  public int Generation { get; set; }
}

public class TicketDeletionJobs(
  MainDbContext db,
  IBookingStorage storage,
  TimeProvider clock,
  ILogger<TicketDeletionJobs> logger
) : ITicketDeletionJobs
{
  // A job is keyed per OBJECT. The caller has just removed the reference to it (replacement / wipe), so
  // an existing job - pending as a grace-period candidate, or already done - is REOPENED to be due now;
  // otherwise the object would never be deleted. Part of the caller's SaveChanges.
  public static async Task UpsertDue(MainDbContext db, string key, DateTime now) =>
    // ONE atomic statement (unique index on ObjectKey): no select-then-write window in which a concurrent
    // drain's delete could lose the job. An existing row is reopened and its generation bumped.
    await db.Database.ExecuteSqlRawAsync(
      "INSERT INTO \"TicketDeletionJobs\" (\"Id\", \"ObjectKey\", \"Attempts\", \"Generation\", \"CreatedAt\") "
        + "VALUES ({0}, {1}, 0, 0, {2}) "
        + "ON CONFLICT (\"ObjectKey\") DO UPDATE SET \"DoneAt\" = NULL, \"NextAttemptAt\" = NULL, \"Attempts\" = 0, "
        + "\"LastError\" = NULL, \"Generation\" = \"TicketDeletionJobs\".\"Generation\" + 1",
      Guid.NewGuid(),
      key,
      now
    );

  public async Task<Result<Unit>> Enqueue(string[] keys)
  {
    try
    {
      var now = clock.GetUtcNow().UtcDateTime;
      foreach (var key in keys.Distinct())
        await UpsertDue(db, key, now);
      await db.SaveChangesAsync();
      return new Unit();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to queue ticket deletions");
      db.ChangeTracker.Clear();
      return e;
    }
  }

  public async Task<Result<Unit>> EnqueueOrphanCandidate(string key, TimeSpan grace)
  {
    try
    {
      var now = clock.GetUtcNow().UtcDateTime;
      // atomic and idempotent: an existing job (pending, reopened or done) is left exactly as it is
      await db.Database.ExecuteSqlRawAsync(
        "INSERT INTO \"TicketDeletionJobs\" (\"Id\", \"ObjectKey\", \"Attempts\", \"Generation\", \"CreatedAt\", \"NextAttemptAt\") "
          + "VALUES ({0}, {1}, 0, 0, {2}, {3}) ON CONFLICT (\"ObjectKey\") DO NOTHING",
        Guid.NewGuid(),
        key,
        now,
        now + grace
      );
      return new Unit();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to queue a possibly orphaned ticket object");
      db.ChangeTracker.Clear();
      return e;
    }
  }

  // test seam: runs after a job was read and before the drain decides anything about it
  public Func<TicketDeletionJobData, Task>? AfterRead { get; set; }

  public async Task<int> Drain(int limit, CancellationToken ct = default)
  {
    try
    {
      var due = clock.GetUtcNow().UtcDateTime;
      // due jobs only, longest-waiting first: persistent failures back off and cannot block newer jobs
      var jobs = await db
        .TicketDeletionJobs.AsNoTracking()
        .Where(j => j.DoneAt == null && (j.NextAttemptAt == null || j.NextAttemptAt <= due))
        .OrderBy(j => j.NextAttemptAt ?? j.CreatedAt)
        .Take(limit)
        .ToListAsync(ct);
      var done = 0;
      foreach (var j in jobs)
      {
        ct.ThrowIfCancellationRequested(); // no new job once stop began
        if (this.AfterRead != null)
          await this.AfterRead(j);
        // an object some booking still points at is never deleted (an upload whose write did commit).
        // ONE conditional statement: it only drops the row if it is STILL the generation we read, still
        // open, and the reference STILL exists; a reopen (replacement / wipe) in between makes it match
        // nothing, so the job stays pending and the object is deleted later.
        var key = j.ObjectKey;
        var gen = j.Generation;
        var dropped = await db
          .TicketDeletionJobs.Where(x =>
            x.Id == j.Id && x.Generation == gen && x.DoneAt == null && db.Bookings.Any(b => b.Ticket == x.ObjectKey)
          )
          .ExecuteDeleteAsync();
        if (dropped > 0)
          continue;
        // referenced but the row changed under us: leave it for the next pass
        if (await db.Bookings.AsNoTracking().AnyAsync(b => b.Ticket == key))
          continue;
        ct.ThrowIfCancellationRequested(); // before the storage effect; the job stays durable
        var r = await storage.Remove(j.ObjectKey);
        if (r.IsSuccess())
        {
          var now = clock.GetUtcNow().UtcDateTime;
          // never mark done a job that was reopened after we read it
          var marked = await db
            .TicketDeletionJobs.Where(x => x.Id == j.Id && x.Generation == gen && x.DoneAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.DoneAt, now));
          if (marked > 0)
            done++;
        }
        else
        {
          var msg = r.FailureOrDefault()?.Message ?? "failed";
          msg = msg.Length > 512 ? msg[..512] : msg;
          var next = due.AddMinutes(Math.Min(Math.Pow(2, Math.Min(j.Attempts + 1, 10)), 60));
          await db
            .TicketDeletionJobs.Where(x => x.Id == j.Id && x.Generation == gen && x.DoneAt == null)
            .ExecuteUpdateAsync(s =>
              s.SetProperty(x => x.Attempts, x => x.Attempts + 1)
                .SetProperty(x => x.LastError, msg)
                .SetProperty(x => x.NextAttemptAt, next)
            );
        }
      }
      return done;
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw; // shutdown, not a failure: unfinished jobs remain for the next worker
    }
    catch (Exception e)
    {
      logger.LogError(e, "Ticket deletion drain failed");
      return 0;
    }
  }
}
