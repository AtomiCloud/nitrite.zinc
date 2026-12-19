using App.StartUp.Database;
using CSharp_Result;
using Domain.PayNow;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.PayNow.Data;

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
        .OrderBy(r => r.PayableAt)
        .Take(limit)
        .ToListAsync();
      return Map(rows).ToResult();
    });

  public Task<Result<IReadOnlyList<PayNowRefund>>> ListInFlight(DateTime before, int limit) =>
    this.Run<IReadOnlyList<PayNowRefund>>("list in flight", async () =>
    {
      var inFlight = (byte)PayNowRefundStatus.InFlight;
      var rows = await db.PayNowRefunds.AsNoTracking()
        .Where(r => r.Status == inFlight && r.UpdatedAt < before)
        .OrderBy(r => r.UpdatedAt)
        .Take(limit)
        .ToListAsync();
      return Map(rows).ToResult();
    });

  public Task<Result<IReadOnlyList<PayNowRefund>>> ListEmailDue(DateTime before, int limit) =>
    this.Run<IReadOnlyList<PayNowRefund>>("list email due", async () =>
    {
      var settled = (byte)PayNowRefundStatus.Settled;
      var manual = (byte)PayNowRefundStatus.ManuallyPaid;
      var rows = await db.PayNowRefunds.AsNoTracking()
        .Where(r => (r.Status == settled || r.Status == manual) && r.EmailSentAt == null && r.UpdatedAt < before)
        .OrderBy(r => r.UpdatedAt)
        .Take(limit)
        .ToListAsync();
      return Map(rows).ToResult();
    });

  public Task<Result<bool>> BeginAttempt(Guid id, int generation, DateTime next) =>
    this.Run<bool>("begin attempt", async () =>
    {
      var due = (byte)PayNowRefundStatus.Due;
      var now = this.Now;
      var n = await db.PayNowRefunds
        .Where(r => r.Id == id && r.Status == due && r.Generation == generation
          && (r.NextAttemptAt == null || r.NextAttemptAt <= now))
        .ExecuteUpdateAsync(u => u
          .SetProperty(r => r.Attempts, r => r.Attempts + 1)
          .SetProperty(r => r.NextAttemptAt, next)
          .SetProperty(r => r.UpdatedAt, now));
      return n == 1;
    });

  public Task<Result<bool>> Move(Guid id, PayNowRefundStatus from, int generation, PayNowRefundStatus to,
    string? transferId = null, string? failure = null, bool nextGeneration = false, DateTime? nextAttemptAt = null,
    string? manualReference = null) =>
    this.Run<bool>("move", async () =>
    {
      var now = this.Now;
      var settled = to is PayNowRefundStatus.Settled or PayNowRefundStatus.ManuallyPaid;
      var n = await db.PayNowRefunds
        .Where(r => r.Id == id && r.Status == (byte)from && r.Generation == generation)
        .ExecuteUpdateAsync(u => u
          .SetProperty(r => r.Status, (byte)to)
          .SetProperty(r => r.TransferId, r => nextGeneration ? null : transferId ?? r.TransferId)
          .SetProperty(r => r.FailureReason, r => failure ?? r.FailureReason)
          .SetProperty(r => r.Generation, r => nextGeneration ? r.Generation + 1 : r.Generation)
          // a fresh request id starts its own attempt count
          .SetProperty(r => r.Attempts, r => nextGeneration ? 0 : r.Attempts)
          .SetProperty(r => r.NextAttemptAt, r => nextAttemptAt ?? r.NextAttemptAt)
          .SetProperty(r => r.SettledAt, r => settled ? now : r.SettledAt)
          .SetProperty(r => r.ManualReference, r => manualReference ?? r.ManualReference)
          .SetProperty(r => r.UpdatedAt, now));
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

  public Task<Result<bool>> RetargetPayee(Guid id, PayNowPayee payee) =>
    this.Run<bool>("retarget payee", async () =>
    {
      var inFlight = (byte)PayNowRefundStatus.InFlight;
      var n = await db.PayNowRefunds.Where(r => r.Id == id && r.Status != inFlight)
        .ExecuteUpdateAsync(u => u
          .SetProperty(r => r.PayeeLegalName, payee.LegalName)
          .SetProperty(r => r.PayeePhone, payee.Phone)
          .SetProperty(r => r.UpdatedAt, this.Now));
      return n == 1;
    });
}
