using App.StartUp.Database;
using CSharp_Result;
using Domain.PayNow;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.PayNow.Data;

// Every state change is ONE guarded UPDATE (status + generation [+ attempts]): two senders, a webhook and an admin can
// never both move the same refund from the same state.
public class PayNowRefundRepository(MainDbContext db, TimeProvider clock, ILogger<PayNowRefundRepository> logger)
  : IPayNowRefundRepository
{
  private DateTime Now => clock.GetUtcNow().UtcDateTime;

  private async Task<Result<T>> Run<T>(string what, Func<Task<Result<T>>> action)
  {
    try
    {
      return await action();
    }
    catch (Exception e)
    {
      // ids only: the payee name / phone never reach a log line
      logger.LogError(e, "PayNow refund repository: {What} failed", what);
      return e;
    }
  }

  private static IReadOnlyList<PayNowRefund> Map(IEnumerable<PayNowRefundData> rows) =>
    rows.Select(PayNowOrderRepository.ToDomain).ToList();

  public Task<Result<PayNowRefund?>> Get(Guid id) =>
    this.Run<PayNowRefund?>("get", async () =>
    {
      var row = await db.PayNowRefunds.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id);
      return row == null ? (PayNowRefund?)null : PayNowOrderRepository.ToDomain(row);
    });

  public Task<Result<IReadOnlyList<PayNowRefund>>> ListSendable(DateTime now, int limit) =>
    this.Run<IReadOnlyList<PayNowRefund>>("list sendable", async () =>
    {
      var due = (byte)PayNowRefundStatus.Due;
      var rows = await db.PayNowRefunds.AsNoTracking()
        .Where(r => r.Status == due && r.PayableAt != null && r.PayableAt <= now
          && (r.NextAttemptAt == null || r.NextAttemptAt <= now))
        .OrderBy(r => r.NextAttemptAt ?? r.PayableAt)
        .Take(limit)
        .ToListAsync();
      return Map(rows).ToResult();
    });

  public Task<Result<IReadOnlyList<PayNowRefund>>> ListStale(PayNowRefundStatus status, DateTime before, int limit) =>
    this.Run<IReadOnlyList<PayNowRefund>>("list stale", async () =>
    {
      var s = (byte)status;
      var rows = await db.PayNowRefunds.AsNoTracking()
        .Where(r => r.Status == s && r.UpdatedAt < before)
        .OrderBy(r => r.UpdatedAt)
        .Take(limit)
        .ToListAsync();
      return Map(rows).ToResult();
    });

  public Task<Result<IReadOnlyList<PayNowRefund>>> ListEmailDue(DateTime now, int limit) =>
    this.Run<IReadOnlyList<PayNowRefund>>("list email due", async () =>
    {
      var settled = (byte)PayNowRefundStatus.Settled;
      var manual = (byte)PayNowRefundStatus.ManuallyPaid;
      var rows = await db.PayNowRefunds.AsNoTracking()
        .Where(r => (r.Status == settled || r.Status == manual) && r.EmailSentAt == null
          && (r.EmailClaimUntil == null || r.EmailClaimUntil < now))
        .OrderBy(r => r.EmailClaimUntil ?? r.UpdatedAt)
        .Take(limit)
        .ToListAsync();
      return Map(rows).ToResult();
    });

  public Task<Result<bool>> Claim(Guid id, int generation, DateTime now, DateTime next) =>
    this.Run<bool>("claim", async () =>
    {
      var due = (byte)PayNowRefundStatus.Due;
      var sending = (byte)PayNowRefundStatus.Sending;
      var n = await db.PayNowRefunds
        .Where(r => r.Id == id && r.Status == due && r.Generation == generation
          && r.PayableAt != null && r.PayableAt <= now
          && (r.NextAttemptAt == null || r.NextAttemptAt <= now))
        .ExecuteUpdateAsync(u => u
          .SetProperty(r => r.Status, sending)
          .SetProperty(r => r.Attempts, r => r.Attempts + 1)
          .SetProperty(r => r.SendingSince, r => r.SendingSince ?? now)
          .SetProperty(r => r.NextAttemptAt, next)
          .SetProperty(r => r.UpdatedAt, now));
      return n == 1;
    });

  public Task<Result<bool>> Move(Guid id, PayNowRefundStatus from, int generation, PayNowRefundStatus to,
    string? transferId = null, string? failure = null, bool nextGeneration = false, DateTime? nextAttemptAt = null,
    string? manualReference = null, PayNowPayee? payee = null, int? attempts = null) =>
    this.Run<bool>("move", async () =>
    {
      var now = this.Now;
      var settled = to is PayNowRefundStatus.Settled or PayNowRefundStatus.ManuallyPaid;
      var name = payee?.LegalName;
      var phone = payee?.Phone;
      var n = await db.PayNowRefunds
        .Where(r => r.Id == id && r.Status == (byte)from && r.Generation == generation
          && (attempts == null || r.Attempts == attempts))
        .ExecuteUpdateAsync(u => u
          .SetProperty(r => r.Status, (byte)to)
          .SetProperty(r => r.TransferId, r => nextGeneration ? null : transferId ?? r.TransferId)
          .SetProperty(r => r.FailureReason, r => failure ?? r.FailureReason)
          .SetProperty(r => r.Generation, r => nextGeneration ? r.Generation + 1 : r.Generation)
          // a fresh request id starts its own attempt count and de-duplication window
          .SetProperty(r => r.Attempts, r => nextGeneration ? 0 : r.Attempts)
          .SetProperty(r => r.SendingSince, r => nextGeneration ? null : r.SendingSince)
          .SetProperty(r => r.NextAttemptAt, r => nextAttemptAt ?? r.NextAttemptAt)
          .SetProperty(r => r.SettledAt, r => settled ? now : r.SettledAt)
          .SetProperty(r => r.ManualReference, r => manualReference ?? r.ManualReference)
          .SetProperty(r => r.PayeeLegalName, r => name ?? r.PayeeLegalName)
          .SetProperty(r => r.PayeePhone, r => phone ?? r.PayeePhone)
          .SetProperty(r => r.UpdatedAt, now));
      return n == 1;
    });

  public Task<Result<bool>> ClaimEmail(Guid id, DateTime now, DateTime until) =>
    this.Run<bool>("claim email", async () =>
    {
      var n = await db.PayNowRefunds
        .Where(r => r.Id == id && r.EmailSentAt == null && (r.EmailClaimUntil == null || r.EmailClaimUntil < now))
        .ExecuteUpdateAsync(u => u.SetProperty(r => r.EmailClaimUntil, until));
      return n == 1;
    });

  public Task<Result<Unit>> MarkEmailSent(Guid id, DateTime at) =>
    this.Run<Unit>("mark email sent", async () =>
    {
      await db.PayNowRefunds.Where(r => r.Id == id && r.EmailSentAt == null)
        .ExecuteUpdateAsync(u => u.SetProperty(r => r.EmailSentAt, at));
      return new Unit();
    });

  public Task<Result<PayNowRefund?>> MakePayable(Guid bookingId, DateTime at) =>
    this.Run<PayNowRefund?>("make payable", async () =>
    {
      await db.PayNowRefunds.Where(r => r.BookingId == bookingId && r.PayableAt == null)
        .ExecuteUpdateAsync(u => u.SetProperty(r => r.PayableAt, at).SetProperty(r => r.UpdatedAt, at));
      var row = await db.PayNowRefunds.AsNoTracking().SingleOrDefaultAsync(r => r.BookingId == bookingId);
      return row == null ? (PayNowRefund?)null : PayNowOrderRepository.ToDomain(row);
    });

  public Task<Result<IReadOnlyList<PayNowRefund>>> Search(PayNowRefundStatus? status, string? userId, int limit, int skip) =>
    this.Run<IReadOnlyList<PayNowRefund>>("search", async () =>
    {
      var q = db.PayNowRefunds.AsNoTracking();
      if (status is { } s)
        q = q.Where(r => r.Status == (byte)s);
      if (!string.IsNullOrEmpty(userId))
        q = q.Where(r => r.UserId == userId);
      var rows = await q.OrderByDescending(r => r.CreatedAt).ThenBy(r => r.Id).Skip(skip).Take(limit).ToListAsync();
      return Map(rows).ToResult();
    });
}
