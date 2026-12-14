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
  public static async Task UpsertDue(MainDbContext db, string key, DateTime now)
  {
    var existing = await db.TicketDeletionJobs.FirstOrDefaultAsync(j => j.ObjectKey == key);
    if (existing == null)
    {
      db.TicketDeletionJobs.Add(new TicketDeletionJobData { Id = Guid.NewGuid(), ObjectKey = key, CreatedAt = now });
      return;
    }
    existing.DoneAt = null;
    existing.NextAttemptAt = null;
    existing.Attempts = 0;
    existing.LastError = null;
  }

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
      if (!await db.TicketDeletionJobs.AnyAsync(j => j.ObjectKey == key))
      {
        db.TicketDeletionJobs.Add(
          new TicketDeletionJobData
          {
            Id = Guid.NewGuid(),
            ObjectKey = key,
            CreatedAt = now,
            NextAttemptAt = now + grace,
          }
        );
        await db.SaveChangesAsync();
      }
      return new Unit();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to queue a possibly orphaned ticket object");
      db.ChangeTracker.Clear();
      return e;
    }
  }

  public async Task<int> Drain(int limit)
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
        .ToListAsync();
      var done = 0;
      foreach (var j in jobs)
      {
        // an object some booking still points at is never deleted (an upload whose write did commit)
        var key = j.ObjectKey;
        if (await db.Bookings.AsNoTracking().AnyAsync(b => b.Ticket == key))
        {
          // the candidate was used: drop the row (NOT "done"), so the reference being removed later
          // can create/reopen the job and the object is deleted then
          await db.TicketDeletionJobs.Where(x => x.Id == j.Id).ExecuteDeleteAsync();
          continue;
        }
        var r = await storage.Remove(j.ObjectKey);
        if (r.IsSuccess())
        {
          var now = clock.GetUtcNow().UtcDateTime;
          await db
            .TicketDeletionJobs.Where(x => x.Id == j.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.DoneAt, now));
          done++;
        }
        else
        {
          var msg = r.FailureOrDefault()?.Message ?? "failed";
          msg = msg.Length > 512 ? msg[..512] : msg;
          var next = due.AddMinutes(Math.Min(Math.Pow(2, Math.Min(j.Attempts + 1, 10)), 60));
          await db
            .TicketDeletionJobs.Where(x => x.Id == j.Id)
            .ExecuteUpdateAsync(s =>
              s.SetProperty(x => x.Attempts, x => x.Attempts + 1)
                .SetProperty(x => x.LastError, msg)
                .SetProperty(x => x.NextAttemptAt, next)
            );
        }
      }
      return done;
    }
    catch (Exception e)
    {
      logger.LogError(e, "Ticket deletion drain failed");
      return 0;
    }
  }
}
