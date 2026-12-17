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
  public async Task<Result<PiiRevealAttempt>> RecordAttempt(
    PiiRevealAuditRecord draft,
    int limit,
    TimeSpan window,
    Func<Task<Result<bool>>> isMatch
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

      PiiRevealOutcome outcome;
      TimeSpan? retryAfter = null;
      if (used >= limit)
      {
        outcome = PiiRevealOutcome.RateLimited;
        var oldest = await recent.MinAsync(x => x.CreatedAt);
        var wait = oldest + window - now;
        retryAfter = wait < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : wait;
      }
      else
      {
        var matched = await isMatch();
        if (matched.IsFailure())
          return matched.FailureOrDefault()!;
        outcome = matched.SuccessOrDefault() ? PiiRevealOutcome.Success : PiiRevealOutcome.Mismatch;
      }

      var row = new PiiRevealAuditData
      {
        Id = Guid.NewGuid(),
        CreatedAt = now,
        ActorUserId = draft.ActorUserId,
        ActorUsername = draft.ActorUsername,
        SubjectUserId = draft.SubjectUserId,
        Reason = draft.Reason,
        Outcome = (byte)outcome,
        RequesterIp = draft.RequesterIp,
        Kind = (byte)PiiAccessKind.UsernameReveal,
      };
      db.PiiRevealAudits.Add(row);
      await db.SaveChangesAsync();
      await tx.CommitAsync();

      return new PiiRevealAttempt { Audit = row.ToDomain(), RetryAfter = retryAfter };
    }
    catch (Exception e)
    {
      // no row, no reveal: the caller sees a failure, never unmasked data
      logger.LogError(
        e,
        "Failed to record PII reveal attempt: actor {Actor}, subject {Subject}",
        draft.ActorUserId,
        draft.SubjectUserId
      );
      return e;
    }
  }

  public async Task<Result<PiiRevealAudit>> Add(PiiRevealAuditRecord record)
  {
    try
    {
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
      logger.LogError(
        e,
        "Failed to record PII access: actor {Actor}, kind {Kind}",
        record.ActorUserId,
        record.Kind
      );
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
