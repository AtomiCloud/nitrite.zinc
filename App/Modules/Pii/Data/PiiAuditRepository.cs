using App.StartUp.Database;
using CSharp_Result;
using Domain.Pii;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Pii.Data;

public class PiiAuditRepository(
  MainDbContext db,
  TimeProvider clock,
  ILogger<PiiAuditRepository> logger
) : IPiiAuditRepository
{
  // stable code for log search / alerting when the audit store cannot be written
  public const string AuditUnavailable = "PII_AUDIT_UNAVAILABLE";

  private void DropPendingAuditRows()
  {
    foreach (var e in db.ChangeTracker.Entries<PiiRevealAuditData>().Where(x => x.State == EntityState.Added).ToList())
      e.State = EntityState.Detached;
  }

  public async Task<Result<PiiRevealAttempt>> RecordAttempt(
    PiiRevealAuditRecord draft,
    int limit,
    TimeSpan window,
    Func<string?, bool> isMatch,
    Func<Task<Result<PiiReveal>>> load
  )
  {
    try
    {
      await using var tx = await db.Database.BeginTransactionAsync();
      // serialise this staff member's attempts: the count and the insert are one
      // unit, so parallel requests cannot all slip under the limit
      await db.Database.ExecuteSqlRawAsync(
        "SELECT pg_advisory_xact_lock(hashtextextended({0}, 2))",
        draft.ActorUserId
      );

      var now = clock.GetUtcNow().UtcDateTime;
      var since = now - window;
      var success = (byte)PiiRevealOutcome.Success;
      var mismatch = (byte)PiiRevealOutcome.Mismatch;
      // only the username door is rate limited; the scoped doors are status-gated
      var reveal = (byte)PiiAccessKind.UsernameReveal;
      var recent = db
        .PiiRevealAudits.Where(x =>
          x.ActorUserId == draft.ActorUserId && x.CreatedAt > since && x.Kind == reveal
        )
        .Where(x => x.Outcome == success || x.Outcome == mismatch);
      var used = await recent.CountAsync();

      // A throttled request takes NO lock on the subject (it cannot reveal anything
      // and must not hold up a rename or wipe); only an attempt that may go on to
      // match pins the live row under a share lock for the rest of the transaction.
      var live = used >= limit
        ? await db
          .Users.AsNoTracking()
          .Where(x => x.Id == draft.SubjectUserId)
          .Select(x => new { x.Username, x.WipedAt })
          .FirstOrDefaultAsync()
        : await db
          .Users.FromSqlInterpolated($"SELECT * FROM \"Users\" WHERE \"Id\" = {draft.SubjectUserId} FOR SHARE")
          .AsNoTracking()
          .Select(x => new { x.Username, x.WipedAt })
          .FirstOrDefaultAsync();
      var liveUsername = live is { WipedAt: null } ? live.Username : null;

      PiiRevealOutcome outcome;
      TimeSpan? retryAfter = null;
      PiiReveal? revealed = null;
      if (used >= limit)
      {
        outcome = PiiRevealOutcome.RateLimited;
        var oldest = await recent.MinAsync(x => x.CreatedAt);
        var wait = oldest + window - now;
        retryAfter = wait < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : wait;
      }
      else
      {
        if (isMatch(liveUsername))
        {
          // read the payload in THIS transaction, before the audit row commits:
          // a failed read rolls the row back and nothing is revealed
          var loaded = await load();
          if (loaded.IsFailure())
            return loaded.FailureOrDefault()!;
          revealed = loaded.SuccessOrDefault();
          outcome = PiiRevealOutcome.Success;
        }
        else
          outcome = PiiRevealOutcome.Mismatch;
      }

      var row = new PiiRevealAuditData
      {
        Id = Guid.NewGuid(),
        CreatedAt = now,
        ActorUserId = draft.ActorUserId,
        ActorUsername = draft.ActorUsername,
        SubjectUserId = PiiSubject.Stored(draft.SubjectUserId, liveUsername != null),
        Reason = draft.Reason,
        Outcome = (byte)outcome,
        RequesterIp = draft.RequesterIp,
        Kind = (byte)PiiAccessKind.UsernameReveal,
      };
      db.PiiRevealAudits.Add(row);
      await db.SaveChangesAsync();
      await tx.CommitAsync();

      return new PiiRevealAttempt
      {
        Audit = row.ToDomain(),
        RetryAfter = retryAfter,
        Reveal = revealed,
      };
    }
    catch (Exception e)
    {
      // no row, no reveal: the caller sees a failure, never unmasked data. The failed
      // row must not stay tracked, or the next write would retry it.
      this.DropPendingAuditRows();
      logger.LogError(e, "{Code} op=reveal", AuditUnavailable);
      return e;
    }
  }

  public async Task<Result<PiiScopedAttempt<T>>> RecordScoped<T>(
    PiiRevealAuditRecord draft,
    PiiLockTarget target,
    Guid targetId,
    Func<Task<Result<T?>>> read,
    Func<T, PiiScopeVerdict> judge
  )
    where T : class
  {
    try
    {
      await using var tx = await db.Database.BeginTransactionAsync();
      // the row lock makes a concurrent state change wait for this commit
      if (target == PiiLockTarget.Withdrawal)
        await db.Database.ExecuteSqlRawAsync(
          "SELECT 1 FROM \"Withdrawals\" WHERE \"Id\" = {0} FOR UPDATE",
          targetId
        );
      else
        await db.Database.ExecuteSqlRawAsync(
          "SELECT 1 FROM \"Bookings\" WHERE \"Id\" = {0} FOR UPDATE",
          targetId
        );

      var read1 = await read();
      if (read1.IsFailure())
        return read1.FailureOrDefault()!;
      var snapshot = read1.SuccessOrDefault();

      var verdict = snapshot == null ? null : judge(snapshot);
      var applies = verdict?.Applies == true;
      var row = new PiiRevealAuditData
      {
        Id = Guid.NewGuid(),
        CreatedAt = clock.GetUtcNow().UtcDateTime,
        ActorUserId = draft.ActorUserId,
        ActorUsername = draft.ActorUsername,
        SubjectUserId = verdict == null
          ? PiiSubject.Reference(targetId.ToString())
          : PiiSubject.Stored(verdict.OwnerUserId, true),
        Reason = draft.Reason,
        Outcome = (byte)(applies ? PiiRevealOutcome.Success : PiiRevealOutcome.NotApplicable),
        RequesterIp = draft.RequesterIp,
        Kind = (byte)draft.Kind,
        WithdrawalId = draft.WithdrawalId,
        BookingId = draft.BookingId,
      };
      db.PiiRevealAudits.Add(row);
      await db.SaveChangesAsync();
      await tx.CommitAsync();
      return new PiiScopedAttempt<T>
      {
        Snapshot = snapshot,
        Applies = applies,
        Audit = row.ToDomain(),
      };
    }
    catch (Exception e)
    {
      this.DropPendingAuditRows();
      logger.LogError(e, "{Code} op=scoped kind={Kind}", AuditUnavailable, draft.Kind);
      return e;
    }
  }

  public async Task<Result<PiiRevealAudit>> Add(PiiRevealAuditRecord record)
  {
    try
    {
      // a row that failed to save earlier on this context must not ride along
      this.DropPendingAuditRows();
      var row = new PiiRevealAuditData
      {
        Id = Guid.NewGuid(),
        CreatedAt = clock.GetUtcNow().UtcDateTime,
        ActorUserId = record.ActorUserId,
        ActorUsername = record.ActorUsername,
        SubjectUserId = record.SubjectUserId,
        Reason = record.Reason,
        Outcome = (byte)record.Outcome,
        RequesterIp = record.RequesterIp,
        Kind = (byte)record.Kind,
        WithdrawalId = record.WithdrawalId,
        BookingId = record.BookingId,
      };
      db.PiiRevealAudits.Add(row);
      await db.SaveChangesAsync();
      return row.ToDomain();
    }
    catch (Exception e)
    {
      this.DropPendingAuditRows();
      logger.LogError(e, "{Code} op=add kind={Kind}", AuditUnavailable, record.Kind);
      return e;
    }
  }

  public async Task<Result<PiiAuditPage>> Search(PiiAuditSearch search)
  {
    try
    {
      var q = db.PiiRevealAudits.AsNoTracking().AsQueryable();
      if (!string.IsNullOrEmpty(search.SubjectUserId))
        q = q.Where(x => x.SubjectUserId == search.SubjectUserId);
      if (!string.IsNullOrEmpty(search.ActorUserId))
        q = q.Where(x => x.ActorUserId == search.ActorUserId);
      if (search.Kind is { } kind)
      {
        var k = (byte)kind;
        q = q.Where(x => x.Kind == k);
      }
      if (search.From is { } from)
        q = q.Where(x => x.CreatedAt >= from);
      if (search.To is { } to)
        q = q.Where(x => x.CreatedAt < to);

      var total = await q.CountAsync();
      var page = Math.Max(search.Page, 1);
      var size = Math.Clamp(search.PageSize, 1, 200);
      var rows = await q
        .OrderByDescending(x => x.CreatedAt)
        .ThenByDescending(x => x.Id)
        .Skip((page - 1) * size)
        .Take(size)
        .ToArrayAsync();
      return new PiiAuditPage { Items = rows.Select(r => r.ToDomain()).ToArray(), Total = total };
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to search PII audit rows");
      return e;
    }
  }
}

public static class PiiAuditDataMapper
{
  public static PiiRevealAudit ToDomain(this PiiRevealAuditData d) =>
    new()
    {
      Id = d.Id,
      CreatedAt = DateTime.SpecifyKind(d.CreatedAt, DateTimeKind.Utc),
      Record = new PiiRevealAuditRecord
      {
        ActorUserId = d.ActorUserId,
        ActorUsername = d.ActorUsername,
        SubjectUserId = d.SubjectUserId,
        Reason = d.Reason,
        Outcome = (PiiRevealOutcome)d.Outcome,
        RequesterIp = d.RequesterIp,
        Kind = (PiiAccessKind)d.Kind,
        WithdrawalId = d.WithdrawalId,
        BookingId = d.BookingId,
      },
    };
}
