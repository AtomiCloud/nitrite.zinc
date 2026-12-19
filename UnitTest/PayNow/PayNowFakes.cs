using CSharp_Result;
using Domain;
using Domain.Booking;
using Domain.PayNow;

namespace UnitTest.PayNow;

// In-memory PayNow order store + refund ledger: bookings are tracked by status only
public sealed class FakePayNowOrders : IPayNowOrderRepository, IPayNowRefundLedger
{
  public readonly Dictionary<Guid, PayNowOrder> Orders = [];
  public readonly Dictionary<Guid, BookStatus> Bookings = [];
  public readonly Dictionary<Guid, decimal> Paid = [];
  public readonly List<(Guid BookingId, decimal? Amount, PayNowRefundReason Reason)> Owed = [];
  public int Activations;

  public PayNowOrder Add(PayNowOrderStatus status = PayNowOrderStatus.AwaitingPayment, decimal amount = 36m,
    int lines = 2, string? intentId = "int_1", DateTime? expiresAt = null, string? qr = "000201")
  {
    var id = Guid.NewGuid();
    var ids = Enumerable.Range(0, lines).Select(_ => Guid.NewGuid()).ToList();
    foreach (var b in ids)
    {
      this.Bookings[b] = status == PayNowOrderStatus.AwaitingPayment ? BookStatus.AwaitingPayment : BookStatus.Cancelled;
      this.Paid[b] = amount / lines;
    }
    var o = new PayNowOrder
    {
      Id = id,
      UserId = "user-1",
      Amount = amount,
      Currency = "SGD",
      Status = status,
      IntentId = intentId,
      QrCode = qr,
      ExpiresAt = expiresAt ?? DateTime.UtcNow.AddMinutes(10),
      PayeeLegalName = "Tan Wei Ming",
      PayeePhone = "+6591234567",
      CreatedAt = DateTime.UtcNow,
      UpdatedAt = DateTime.UtcNow,
      BookingIds = ids,
    };
    this.Orders[id] = o;
    return o;
  }

  public Task<Result<Unit>> Create(PayNowOrderCreate order)
  {
    this.Orders[order.Id] = new PayNowOrder
    {
      Id = order.Id,
      UserId = order.UserId,
      Amount = order.Amount,
      Currency = order.Currency,
      Status = PayNowOrderStatus.AwaitingPayment,
      ExpiresAt = order.ExpiresAt,
      PayeeLegalName = order.Payee.LegalName,
      PayeePhone = order.Payee.Phone,
      CreatedAt = DateTime.UtcNow,
      UpdatedAt = DateTime.UtcNow,
    };
    return Task.FromResult(new Unit().ToResult());
  }

  public Task<Result<PayNowOrder?>> Get(Guid id, string? userId = null) =>
    Task.FromResult((Result<PayNowOrder?>)(this.Orders.TryGetValue(id, out var o) && (userId == null || o.UserId == userId) ? o : null));

  public Task<Result<PayNowOrder?>> Lock(Guid id) => this.Get(id);

  public Task<Result<PayNowOrder?>> FindByIntent(string intentId) =>
    Task.FromResult((Result<PayNowOrder?>)this.Orders.Values.FirstOrDefault(o => o.IntentId == intentId));

  // test hook: runs just before the QR is saved (e.g. a cancel that wins the race)
  public Action<Guid>? BeforeSetQr;

  public Task<Result<bool>> SetQr(Guid id, PayNowQr qr, DateTime expiresAt)
  {
    this.BeforeSetQr?.Invoke(id);
    if (this.Orders[id].Status != PayNowOrderStatus.AwaitingPayment)
      return Task.FromResult(false.ToResult());
    this.Orders[id] = this.Orders[id] with
    {
      IntentId = qr.Intent.IntentId,
      ClientSecret = qr.ClientSecret,
      QrCode = qr.QrCode,
      QrPageUrl = qr.QrPageUrl,
      ExpiresAt = expiresAt,
    };
    return Task.FromResult(true.ToResult());
  }

  public Task<Result<Unit>> MarkOrphan(Guid id, string intentId)
  {
    if (this.Orders[id].Status != PayNowOrderStatus.AwaitingPayment)
      this.Orders[id] = this.Orders[id] with { OrphanIntentId = intentId };
    return Task.FromResult(new Unit().ToResult());
  }

  public Task<Result<Unit>> ClearOrphan(Guid id, string intentId)
  {
    if (this.Orders[id].OrphanIntentId == intentId)
      this.Orders[id] = this.Orders[id] with { OrphanIntentId = null };
    return Task.FromResult(new Unit().ToResult());
  }

  public Task<Result<IReadOnlyList<PayNowOrder>>> ListOrphans(int limit) =>
    Task.FromResult(this.Orders.Values.Where(o => o.OrphanIntentId != null).Take(limit).ToList().AsReadOnly()
      .ToResult<IReadOnlyList<PayNowOrder>>());

  public readonly HashSet<Guid> ReceiptClaims = [];

  public Task<Result<bool>> ClaimReceipt(Guid id, DateTime now, DateTime until) =>
    Task.FromResult(this.ReceiptClaims.Add(id).ToResult());

  public Task<Result<IReadOnlyDictionary<Guid, PayNowOrderStatus>>> StatusForBookings(IReadOnlyList<Guid> bookingIds) =>
    Task.FromResult(this.Orders.Values
      .SelectMany(o => o.BookingIds.Select(b => (b, o.Status)))
      .Where(x => bookingIds.Contains(x.b))
      .ToDictionary(x => x.b, x => x.Status)
      .ToResult<IReadOnlyDictionary<Guid, PayNowOrderStatus>>());

  public Task<Result<Unit>> SetStatus(Guid id, PayNowOrderStatus status, DateTime now, decimal? paidAmount = null)
  {
    var paid = status is PayNowOrderStatus.Paid or PayNowOrderStatus.LatePaid or PayNowOrderStatus.RequireManualIntervention;
    this.Orders[id] = this.Orders[id] with
    {
      Status = status,
      PaidAt = paid ? now : this.Orders[id].PaidAt,
      PaidAmount = paidAmount ?? this.Orders[id].PaidAmount,
      LastCheckedAt = now,
    };
    return Task.FromResult(new Unit().ToResult());
  }

  public int Checks;

  public Task<Result<Unit>> MarkChecked(Guid id, DateTime at)
  {
    this.Checks++;
    this.Orders[id] = this.Orders[id] with { LastCheckedAt = at };
    return Task.FromResult(new Unit().ToResult());
  }

  public Task<Result<Unit>> MarkReceiptSent(Guid id, DateTime at)
  {
    this.Orders[id] = this.Orders[id] with { ReceiptEmailSentAt = at };
    return Task.FromResult(new Unit().ToResult());
  }

  public Task<Result<IReadOnlyList<PayNowOrder>>> ListOpen(DateTime now, DateTime checkedBefore, int limit) =>
    Task.FromResult((Result<IReadOnlyList<PayNowOrder>>)this.Orders.Values
      .Where(o => o.IsOpen && (o.ExpiresAt <= now || o.LastCheckedAt == null || o.LastCheckedAt < checkedBefore))
      .Take(limit).ToList());

  public Task<Result<IReadOnlyList<PayNowOrder>>> ListReceiptsDue(DateTime paidBefore, int limit) =>
    Task.FromResult((Result<IReadOnlyList<PayNowOrder>>)this.Orders.Values
      .Where(o => o.Status == PayNowOrderStatus.Paid && o.ReceiptEmailSentAt == null && o.PaidAt < paidBefore)
      .Take(limit).ToList());

  public Task<Result<IReadOnlyList<Guid>>> ActivateBookings(Guid id)
  {
    this.Activations++;
    var moved = this.Orders[id].BookingIds.Where(b => this.Bookings[b] == BookStatus.AwaitingPayment).ToList();
    foreach (var b in moved)
      this.Bookings[b] = BookStatus.Pending;
    return Task.FromResult((Result<IReadOnlyList<Guid>>)moved);
  }

  public Task<Result<int>> CancelBookings(Guid id, DateTime now)
  {
    var moved = this.Orders[id].BookingIds.Where(b => this.Bookings[b] == BookStatus.AwaitingPayment).ToList();
    foreach (var b in moved)
      this.Bookings[b] = BookStatus.Cancelled;
    return Task.FromResult((Result<int>)moved.Count);
  }

  public Task<Result<IReadOnlyList<PayNowOrder>>> Search(PayNowOrderStatus? status, string? userId, int limit, int skip) =>
    Task.FromResult((Result<IReadOnlyList<PayNowOrder>>)this.Orders.Values.ToList());

  public Task<Result<PayNowRefund?>> Owe(Guid bookingId, decimal? amount, PayNowRefundReason reason)
  {
    if (this.Owed.Any(o => o.BookingId == bookingId))
      return Task.FromResult((Result<PayNowRefund?>)(PayNowRefund?)null);
    this.Owed.Add((bookingId, amount, reason));
    return Task.FromResult((Result<PayNowRefund?>)(PayNowRefund?)null);
  }

  public Task<Result<PayNowRefund?>> ForBooking(Guid bookingId) =>
    Task.FromResult((Result<PayNowRefund?>)(PayNowRefund?)null);

  public readonly Dictionary<Guid, PayNowRefund> Refunds = [];

  public Task<Result<IReadOnlyDictionary<Guid, PayNowRefund>>> ForBookings(IReadOnlyList<Guid> bookingIds) =>
    Task.FromResult((Result<IReadOnlyDictionary<Guid, PayNowRefund>>)this.Refunds
      .Where(kv => bookingIds.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value));
}

public sealed class FakePayNowGateway : IPayNowGateway
{
  public Func<Guid, decimal, Result<PayNowQr>> OnCreate = (_, amount) => new PayNowQr
  {
    Intent = Intent("int_1", PayNowIntentState.Open, amount),
    ClientSecret = "secret",
    QrCode = "00020101021226580009SG.PAYNOW",
    QrPageUrl = "https://example.test/qr",
    ExpiresAt = DateTime.UtcNow.AddMinutes(10),
  };

  public Func<string, Result<PayNowIntentView?>> OnGet = id => Intent(id, PayNowIntentState.Open, 36m);
  public Func<Guid, Result<PayNowIntentView?>> OnFind = _ => (PayNowIntentView?)null;
  public Func<string, Result<PayNowIntentView>> OnCancel = id => Intent(id, PayNowIntentState.Cancelled, 36m);
  public readonly List<string> Calls = [];

  public static PayNowIntentView Intent(string id, PayNowIntentState state, decimal amount, string currency = "SGD") =>
    new()
    {
      IntentId = id,
      State = state,
      Amount = amount,
      CapturedAmount = state == PayNowIntentState.Succeeded ? amount : 0m,
      Currency = currency,
    };

  public Task<Result<PayNowQr>> CreateQr(Guid orderId, decimal amount, string currency)
  {
    this.Calls.Add("create");
    return Task.FromResult(this.OnCreate(orderId, amount));
  }

  public Task<Result<PayNowIntentView?>> Get(string intentId)
  {
    this.Calls.Add("get");
    return Task.FromResult(this.OnGet(intentId));
  }

  public Task<Result<PayNowIntentView?>> FindByOrder(Guid orderId)
  {
    this.Calls.Add("find");
    return Task.FromResult(this.OnFind(orderId));
  }

  public Task<Result<PayNowIntentView>> Cancel(string intentId, Guid orderId)
  {
    this.Calls.Add("cancel");
    return Task.FromResult(this.OnCancel(intentId));
  }
}

public sealed class FakePayees(PayNowPayee? payee) : IPayNowPayeeSource
{
  public Task<Result<PayNowPayee?>> Get(string userId) => Task.FromResult((Result<PayNowPayee?>)payee);
}

public sealed class FakeNotifier : IPayNowNotifier
{
  public readonly List<Guid> Receipts = [];

  public Task<Result<Unit>> Receipt(PayNowOrder order)
  {
    this.Receipts.Add(order.Id);
    return Task.FromResult(new Unit().ToResult());
  }
}

public sealed class CountingCdc : IBookingCdcRepository
{
  public readonly List<string> Actions = [];

  public Task<Result<Unit>> Add(string action)
  {
    this.Actions.Add(action);
    return Task.FromResult(new Unit().ToResult());
  }
}

public sealed class PassThroughTx : ITransactionManager
{
  public Task<Result<T>> Start<T>(Func<Task<Result<T>>> func) => func();
}
