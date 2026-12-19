using App.StartUp.Database;
using CSharp_Result;
using Domain.Booking;
using Domain.PayNow;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.PayNow.Data;

public class PayNowOrderRepository(MainDbContext db, TimeProvider clock, ILogger<PayNowOrderRepository> logger)
  : IPayNowOrderRepository, IPayNowRefundLedger
{
  private DateTime Now => clock.GetUtcNow().UtcDateTime;

  private const byte AwaitingPayment = (byte)BookStatus.AwaitingPayment;
  private const byte Open = (byte)PayNowOrderStatus.AwaitingPayment;

  private async Task<Result<T>> Run<T>(string what, Func<Task<Result<T>>> action)
  {
    try
    {
      return await action();
    }
    catch (Exception e)
    {
      // ids only: the payee name / phone never reach a log line
      logger.LogError(e, "PayNow order repository: {What} failed", what);
      return e;
    }
  }

  private async Task<IReadOnlyList<PayNowOrder>> Map(IEnumerable<PayNowOrderData> rows)
  {
    var list = rows.ToList();
    var ids = list.Select(x => (Guid?)x.Id).ToList();
    var bookings = await db.Bookings.AsNoTracking()
      .Where(b => ids.Contains(b.SubmissionId))
      .OrderBy(b => b.CreatedAt).ThenBy(b => b.Id)
      .Select(b => new { b.Id, b.SubmissionId })
      .ToListAsync();
    return list.Select(o => ToDomain(o, bookings.Where(b => b.SubmissionId == o.Id).Select(b => b.Id).ToList())).ToList();
  }

  internal static PayNowOrder ToDomain(PayNowOrderData o, IReadOnlyList<Guid> bookingIds) =>
    new()
    {
      Id = o.Id,
      UserId = o.UserId,
      Amount = o.Amount,
      Currency = o.Currency,
      Status = (PayNowOrderStatus)o.Status,
      IntentId = o.IntentId,
      ClientSecret = o.ClientSecret,
      QrCode = o.QrCode,
      QrPageUrl = o.QrPageUrl,
      ExpiresAt = DateTime.SpecifyKind(o.ExpiresAt, DateTimeKind.Utc),
      PaidAt = o.PaidAt,
      PaidAmount = o.PaidAmount,
      PayeeLegalName = o.PayeeLegalName,
      PayeePhone = o.PayeePhone,
      ReceiptEmailSentAt = o.ReceiptEmailSentAt,
      LastCheckedAt = o.LastCheckedAt,
      OrphanIntentId = o.OrphanIntentId,
      CreatedAt = o.CreatedAt,
      UpdatedAt = o.UpdatedAt,
      BookingIds = bookingIds,
    };

  public Task<Result<Unit>> Create(PayNowOrderCreate order) =>
    this.Run<Unit>("create", async () =>
    {
      var now = this.Now;
      db.PayNowOrders.Add(new PayNowOrderData
      {
        Id = order.Id,
        UserId = order.UserId,
        Amount = order.Amount,
        Currency = order.Currency,
        Status = Open,
        ExpiresAt = order.ExpiresAt,
        PayeeLegalName = order.Payee.LegalName,
        PayeePhone = order.Payee.Phone,
        CreatedAt = now,
        UpdatedAt = now,
      });
      await db.SaveChangesAsync();
      // fix each booking's whole-cent share of the charge now (same transaction as the bookings)
      var lines = await this.Lines(order.Id);
      var shares = PayNowAmounts.Allocate(PayNowAmounts.Gateway(order.Amount), lines);
      foreach (var (bookingId, share) in shares)
        await db.Bookings.Where(b => b.Id == bookingId)
          .ExecuteUpdateAsync(u => u.SetProperty(b => b.PayNowShare, share));
      return new Unit();
    });

  // (booking id, ticket + priority fee) of every booking of an order
  private async Task<IReadOnlyList<(Guid Id, decimal Price)>> Lines(Guid orderId) =>
    (await db.Bookings.AsNoTracking()
      .Where(b => b.SubmissionId == orderId)
      .Join(db.Transactions, b => b.TransactionId, t => t.Id, (b, t) => new { b.Id, t.Amount, b.PriorityFee })
      .ToListAsync())
    .Select(l => (l.Id, l.Amount + (l.PriorityFee ?? 0m)))
    .ToList();

  public Task<Result<PayNowOrder?>> Get(Guid id, string? userId = null) =>
    this.Run<PayNowOrder?>("get", async () =>
    {
      var row = await db.PayNowOrders.AsNoTracking()
        .SingleOrDefaultAsync(o => o.Id == id && (userId == null || o.UserId == userId));
      return row == null ? (PayNowOrder?)null : (await this.Map([row]))[0];
    });

  public Task<Result<PayNowOrder?>> Lock(Guid id) =>
    this.Run<PayNowOrder?>("lock", async () =>
    {
      var row = await db.PayNowOrders
        .FromSqlInterpolated($"SELECT * FROM \"PayNowOrders\" WHERE \"Id\" = {id} FOR UPDATE")
        .AsNoTracking()
        .SingleOrDefaultAsync();
      return row == null ? (PayNowOrder?)null : (await this.Map([row]))[0];
    });

  public Task<Result<PayNowOrder?>> FindByIntent(string intentId) =>
    this.Run<PayNowOrder?>("find by intent", async () =>
    {
      var row = await db.PayNowOrders.AsNoTracking().SingleOrDefaultAsync(o => o.IntentId == intentId);
      return row == null ? (PayNowOrder?)null : (await this.Map([row]))[0];
    });

  public Task<Result<bool>> SetQr(Guid id, PayNowQr qr, DateTime expiresAt) =>
    this.Run<bool>("set qr", async () =>
    {
      var now = this.Now;
      var n = await db.PayNowOrders.Where(o => o.Id == id && o.Status == Open).ExecuteUpdateAsync(u => u
        .SetProperty(o => o.IntentId, qr.Intent.IntentId)
        .SetProperty(o => o.ClientSecret, qr.ClientSecret)
        .SetProperty(o => o.QrCode, qr.QrCode)
        .SetProperty(o => o.QrPageUrl, qr.QrPageUrl)
        .SetProperty(o => o.ExpiresAt, expiresAt)
        .SetProperty(o => o.LastCheckedAt, now)
        .SetProperty(o => o.UpdatedAt, now));
      return n == 1;
    });

  public Task<Result<Unit>> SetStatus(Guid id, PayNowOrderStatus status, DateTime now, decimal? paidAmount = null) =>
    this.Run<Unit>("set status", async () =>
    {
      var paid = status is PayNowOrderStatus.Paid or PayNowOrderStatus.LatePaid
        or PayNowOrderStatus.RequireManualIntervention;
      await db.PayNowOrders.Where(o => o.Id == id).ExecuteUpdateAsync(u => u
        .SetProperty(o => o.Status, (byte)status)
        .SetProperty(o => o.PaidAt, o => paid ? now : o.PaidAt)
        .SetProperty(o => o.PaidAmount, o => paidAmount ?? o.PaidAmount)
        .SetProperty(o => o.LastCheckedAt, now)
        .SetProperty(o => o.UpdatedAt, now));
      return new Unit();
    });

  public Task<Result<Unit>> MarkChecked(Guid id, DateTime at) =>
    this.Run<Unit>("mark checked", async () =>
    {
      await db.PayNowOrders.Where(o => o.Id == id).ExecuteUpdateAsync(u => u.SetProperty(o => o.LastCheckedAt, at));
      return new Unit();
    });

  public Task<Result<bool>> ClaimReceipt(Guid id, DateTime now, DateTime until) =>
    this.Run<bool>("claim receipt", async () =>
    {
      var paid = (byte)PayNowOrderStatus.Paid;
      var n = await db.PayNowOrders
        .Where(o => o.Id == id && o.Status == paid && o.ReceiptEmailSentAt == null
          && (o.ReceiptClaimUntil == null || o.ReceiptClaimUntil < now))
        .ExecuteUpdateAsync(u => u.SetProperty(o => o.ReceiptClaimUntil, until));
      return n == 1;
    });

  public Task<Result<Unit>> MarkReceiptSent(Guid id, DateTime at) =>
    this.Run<Unit>("mark receipt sent", async () =>
    {
      await db.PayNowOrders.Where(o => o.Id == id && o.ReceiptEmailSentAt == null)
        .ExecuteUpdateAsync(u => u.SetProperty(o => o.ReceiptEmailSentAt, at));
      return new Unit();
    });

  public Task<Result<IReadOnlyList<PayNowOrder>>> ListOpen(DateTime now, DateTime checkedBefore, int limit) =>
    this.Run<IReadOnlyList<PayNowOrder>>("list open", async () =>
    {
      var rows = await db.PayNowOrders.AsNoTracking()
        .Where(o => o.Status == Open
          && (o.ExpiresAt <= now || o.LastCheckedAt == null || o.LastCheckedAt < checkedBefore))
        .OrderBy(o => o.ExpiresAt)
        .Take(limit)
        .ToListAsync();
      return (await this.Map(rows)).ToResult();
    });

  public Task<Result<Unit>> MarkOrphan(Guid id, string intentId) =>
    this.Run<Unit>("mark orphan", async () =>
    {
      await db.PayNowOrders.Where(o => o.Id == id && o.Status != Open)
        .ExecuteUpdateAsync(u => u.SetProperty(o => o.OrphanIntentId, intentId).SetProperty(o => o.UpdatedAt, this.Now));
      return new Unit();
    });

  public Task<Result<Unit>> ClearOrphan(Guid id, string intentId) =>
    this.Run<Unit>("clear orphan", async () =>
    {
      await db.PayNowOrders.Where(o => o.Id == id && o.OrphanIntentId == intentId)
        .ExecuteUpdateAsync(u => u.SetProperty(o => o.OrphanIntentId, (string?)null).SetProperty(o => o.UpdatedAt, this.Now));
      return new Unit();
    });

  public Task<Result<IReadOnlyList<PayNowOrder>>> ListOrphans(int limit) =>
    this.Run<IReadOnlyList<PayNowOrder>>("list orphans", async () =>
    {
      var rows = await db.PayNowOrders.AsNoTracking()
        .Where(o => o.OrphanIntentId != null)
        .OrderBy(o => o.UpdatedAt)
        .Take(limit)
        .ToListAsync();
      return (await this.Map(rows)).ToResult();
    });

  public Task<Result<IReadOnlyList<PayNowOrder>>> ListReceiptsDue(DateTime paidBefore, int limit) =>
    this.Run<IReadOnlyList<PayNowOrder>>("list receipts due", async () =>
    {
      var paid = (byte)PayNowOrderStatus.Paid;
      var rows = await db.PayNowOrders.AsNoTracking()
        .Where(o => o.Status == paid && o.ReceiptEmailSentAt == null && o.PaidAt < paidBefore)
        .OrderBy(o => o.PaidAt)
        .Take(limit)
        .ToListAsync();
      return (await this.Map(rows)).ToResult();
    });

  public Task<Result<IReadOnlyList<Guid>>> ActivateBookings(Guid id) =>
    this.Run<IReadOnlyList<Guid>>("activate bookings", async () =>
    {
      var ids = await db.Bookings.Where(b => b.SubmissionId == id && b.Status == AwaitingPayment)
        .Select(b => b.Id).ToListAsync();
      await db.Bookings.Where(b => b.SubmissionId == id && b.Status == AwaitingPayment)
        .ExecuteUpdateAsync(u => u.SetProperty(b => b.Status, (byte)BookStatus.Pending));
      return ids.ToResult<IReadOnlyList<Guid>>();
    });

  public Task<Result<int>> CancelBookings(Guid id, DateTime now) =>
    this.Run<int>("cancel bookings", async () =>
      await db.Bookings.Where(b => b.SubmissionId == id && b.Status == AwaitingPayment)
        .ExecuteUpdateAsync(u => u
          .SetProperty(b => b.Status, (byte)BookStatus.Cancelled)
          .SetProperty(b => b.CompletedAt, now)));

  public Task<Result<IReadOnlyList<PayNowOrder>>> Search(PayNowOrderStatus? status, string? userId, int limit, int skip) =>
    this.Run<IReadOnlyList<PayNowOrder>>("search", async () =>
    {
      var q = db.PayNowOrders.AsNoTracking();
      if (status is { } s)
        q = q.Where(o => o.Status == (byte)s);
      if (!string.IsNullOrEmpty(userId))
        q = q.Where(o => o.UserId == userId);
      var rows = await q.OrderByDescending(o => o.CreatedAt).ThenBy(o => o.Id).Skip(skip).Take(limit).ToListAsync();
      return (await this.Map(rows)).ToResult();
    });

  // ---- IPayNowRefundLedger ----

  public Task<Result<PayNowRefund?>> Owe(Guid bookingId, decimal? amount, PayNowRefundReason reason) =>
    this.Run<PayNowRefund?>("owe refund", async () =>
    {
      // one refund per booking: a repeat of the same end state (or a second path reaching it) is a no-op
      var existing = await db.PayNowRefunds.AsNoTracking().SingleOrDefaultAsync(r => r.BookingId == bookingId);
      if (existing != null)
        return ToDomain(existing);
      var booking = await db.Bookings.AsNoTracking()
        .Where(b => b.Id == bookingId)
        .Select(b => new { b.Id, b.UserId, b.SubmissionId, b.PriorityFee, b.TransactionId, b.PayNowShare })
        .SingleOrDefaultAsync();
      if (booking?.SubmissionId is not { } orderId)
        return new InvalidOperationException("A PayNow refund needs the booking's PayNow order");
      var order = await db.PayNowOrders.AsNoTracking().SingleOrDefaultAsync(o => o.Id == orderId);
      if (order == null)
        return new InvalidOperationException("A PayNow refund needs the booking's PayNow order");
      // what THIS booking paid, in whole cents: its share of what the QR actually charged (the order's parts add up
      // to the charge exactly). A refund is never more than that share, and is always whole cents.
      // the share fixed at order time; an order made before shares were stored is split the same way now
      var share = booking.PayNowShare
        ?? (PayNowAmounts.Allocate(PayNowAmounts.Gateway(order.Amount), await this.Lines(orderId))
          .TryGetValue(bookingId, out var s) ? s : 0m);
      decimal? paid = amount is { } part
        ? Math.Min(share, Math.Max(0m, decimal.Round(part, 2, MidpointRounding.ToZero)))
        : share;
      if (paid <= 0)
        return (PayNowRefund?)null;
      var now = this.Now;
      var row = new PayNowRefundData
      {
        Id = Guid.NewGuid(),
        BookingId = bookingId,
        OrderId = orderId,
        UserId = booking.UserId,
        Amount = paid.Value,
        Reason = (byte)reason,
        Status = (byte)PayNowRefundStatus.Due,
        PayeeLegalName = order.PayeeLegalName,
        PayeePhone = order.PayeePhone,
        // a ticket that was bought and cancelled is payable only once KTMB confirmed the cancellation
        PayableAt = reason == PayNowRefundReason.Terminated ? null : now,
        CreatedAt = now,
        UpdatedAt = now,
      };
      db.PayNowRefunds.Add(row);
      await db.SaveChangesAsync();
      return ToDomain(row);
    });

  public Task<Result<PayNowRefund?>> ForBooking(Guid bookingId) =>
    this.Run<PayNowRefund?>("refund for booking", async () =>
    {
      var row = await db.PayNowRefunds.AsNoTracking().SingleOrDefaultAsync(r => r.BookingId == bookingId);
      return row == null ? (PayNowRefund?)null : ToDomain(row);
    });

  public Task<Result<IReadOnlyDictionary<Guid, PayNowOrderStatus>>> StatusForBookings(IReadOnlyList<Guid> bookingIds) =>
    this.Run<IReadOnlyDictionary<Guid, PayNowOrderStatus>>("order status for bookings", async () =>
    {
      var rows = await db.Bookings.AsNoTracking()
        .Where(b => bookingIds.Contains(b.Id) && b.SubmissionId != null)
        .Join(db.PayNowOrders, b => b.SubmissionId, o => o.Id, (b, o) => new { b.Id, o.Status })
        .ToListAsync();
      return rows.ToDictionary(r => r.Id, r => (PayNowOrderStatus)r.Status)
        .ToResult<IReadOnlyDictionary<Guid, PayNowOrderStatus>>();
    });

  public Task<Result<IReadOnlyDictionary<Guid, PayNowRefund>>> ForBookings(IReadOnlyList<Guid> bookingIds) =>
    this.Run<IReadOnlyDictionary<Guid, PayNowRefund>>("refunds for bookings", async () =>
    {
      var rows = await db.PayNowRefunds.AsNoTracking().Where(r => bookingIds.Contains(r.BookingId)).ToListAsync();
      return rows.ToDictionary(r => r.BookingId, ToDomain).ToResult<IReadOnlyDictionary<Guid, PayNowRefund>>();
    });

  public static PayNowRefund ToDomain(PayNowRefundData r) =>
    new()
    {
      Id = r.Id,
      BookingId = r.BookingId,
      OrderId = r.OrderId,
      UserId = r.UserId,
      Amount = r.Amount,
      Reason = (PayNowRefundReason)r.Reason,
      Status = (PayNowRefundStatus)r.Status,
      PayeeLegalName = r.PayeeLegalName,
      PayeePhone = r.PayeePhone,
      Generation = r.Generation,
      TransferId = r.TransferId,
      FailureReason = r.FailureReason,
      Attempts = r.Attempts,
      EmailSentAt = r.EmailSentAt,
      PayableAt = r.PayableAt,
      NextAttemptAt = r.NextAttemptAt,
      SettledAt = r.SettledAt,
      ManualReference = r.ManualReference,
      SendingSince = r.SendingSince,
      SendingUntil = r.SendingUntil,
      Version = r.Version,
      CreatedAt = r.CreatedAt,
      UpdatedAt = r.UpdatedAt,
    };
}
