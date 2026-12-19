using CSharp_Result;

namespace Domain.PayNow;

// A PayNow order: ONE Airwallex PaymentIntent (one QR) that pays for 1..N bookings up front. The id is the
// booking submission's id (the bookings carry it as SubmissionId).
public enum PayNowOrderStatus : byte
{
  // QR shown (or being made); the bookings wait in BookStatus.AwaitingPayment, invisible to the buyer
  AwaitingPayment = 0,

  // the money arrived in time: the bookings entered the buying queue together
  Paid = 1,

  // nobody paid before the QR expired: the intent was cancelled, the bookings cancelled, no money moved
  Expired = 2,

  // the user abandoned the QR (or the gateway could not make one): no money moved
  Cancelled = 3,

  // the money arrived after the order had expired / was cancelled: every booking is refunded in full
  LatePaid = 4,

  // the gateway says paid, but not what we asked for (amount / currency): nothing is queued, a human decides
  RequireManualIntervention = 5,
}

public record PayNowPayee(string LegalName, string Phone);

public record PayNowOrder
{
  public required Guid Id { get; init; }
  public required string UserId { get; init; }
  public required decimal Amount { get; init; }
  public required string Currency { get; init; }
  public required PayNowOrderStatus Status { get; init; }
  public string? IntentId { get; init; }
  public string? ClientSecret { get; init; }
  public string? QrCode { get; init; }
  public string? QrPageUrl { get; init; }
  public required DateTime ExpiresAt { get; init; }
  public DateTime? PaidAt { get; init; }
  public decimal? PaidAmount { get; init; }

  // the refund target, snapshotted from the user's PayNow profile when the order was made
  public required string PayeeLegalName { get; init; }
  public required string PayeePhone { get; init; }
  public DateTime? ReceiptEmailSentAt { get; init; }
  public DateTime? LastCheckedAt { get; init; }
  public string? OrphanIntentId { get; init; }
  public required DateTime CreatedAt { get; init; }
  public required DateTime UpdatedAt { get; init; }
  public IReadOnlyList<Guid> BookingIds { get; init; } = [];

  // gateway idempotency: the intent is created with this request id and merchant order id; every later call on the
  // intent uses it plus a suffix, so every payment_intent.* event of an order keeps the "ssn_" route
  public string RequestId => PayNowIds.Request(this.Id);

  public bool IsOpen => this.Status == PayNowOrderStatus.AwaitingPayment;

  // what the QR asks for: SGD has cents, the quote may carry more precision (a percentage priority fee)
  public decimal GatewayAmount => PayNowAmounts.Gateway(this.Amount);
}

public static class PayNowAmounts
{
  public static decimal Gateway(decimal amount) => decimal.Round(amount, 2, MidpointRounding.AwayFromZero);

  // What each booking of an order PAID, in whole cents, so the parts add up to EXACTLY what the QR charged, even when
  // line prices carry more decimals. Each line's exact share is charge x price / total (in cents); every line gets its
  // share cut down to whole cents, then the cents left over (fewer than the number of lines) go one each to the lines
  // with the largest cut-off fractions (ties: booking id order). Deterministic: the same order always splits the same
  // way. When the charge is the rounded total of the prices (always, for a paid order), a share is the line's price
  // rounded to cents give or take one cent. No prices (all zero) = the charge split evenly the same way.
  public static IReadOnlyDictionary<Guid, decimal> Allocate(decimal charged, IReadOnlyList<(Guid Id, decimal Price)> lines)
  {
    var result = new Dictionary<Guid, decimal>();
    if (lines.Count == 0)
      return result;
    if (charged < 0 || lines.Any(l => l.Price < 0))
      throw new ArgumentOutOfRangeException(nameof(charged), "A PayNow charge and its line prices are never negative");
    var sorted = lines.OrderBy(l => l.Id).ToList();
    var target = (long)decimal.Round(charged * 100m, 0, MidpointRounding.AwayFromZero);
    var total = sorted.Sum(l => l.Price);
    var weights = total > 0 ? sorted.Select(l => l.Price).ToArray() : sorted.Select(_ => 1m).ToArray();
    var weightSum = total > 0 ? total : sorted.Count;
    var exact = weights.Select(w => target * w / weightSum).ToArray();
    var cents = exact.Select(e => (long)decimal.Floor(e)).ToArray();
    var left = target - cents.Sum();
    foreach (var i in Enumerable.Range(0, sorted.Count).OrderByDescending(i => exact[i] - cents[i]).ThenBy(i => i).Take((int)left))
      cents[i]++;
    if (cents.Sum() != target)
      throw new InvalidOperationException("PayNow shares do not add up to the charge");
    for (var i = 0; i < sorted.Count; i++)
      result[sorted[i].Id] = cents[i] / 100m;
    return result;
  }
}

public static class PayNowIds
{
  public const string Prefix = "ssn_";

  public static string Request(Guid orderId) => $"{Prefix}{orderId:N}";

  public static string Confirm(Guid orderId) => $"{Prefix}{orderId:N}_c";

  public static string Cancel(Guid orderId) => $"{Prefix}{orderId:N}_x";

  // "ssn_<32 hex>" with any suffix -> the order id; anything else -> null
  public static Guid? OrderId(string? requestId)
  {
    if (string.IsNullOrEmpty(requestId) || !requestId.StartsWith(Prefix, StringComparison.Ordinal))
      return null;
    var rest = requestId[Prefix.Length..];
    if (rest.Length < 32)
      return null;
    return Guid.TryParseExact(rest[..32], "N", out var id) ? id : null;
  }
}

// ---- gateway ----

public enum PayNowIntentState
{
  // created / confirmed, waiting for the payer
  Open,

  // paid (captured)
  Succeeded,

  // cancelled at the gateway: it can no longer be paid
  Cancelled,
}

public record PayNowIntentView
{
  public required string IntentId { get; init; }
  public required PayNowIntentState State { get; init; }
  public required decimal? Amount { get; init; }
  public required decimal CapturedAmount { get; init; }
  public required string Currency { get; init; }

  // the order the gateway itself ties the intent to (merchant_order_id = "ssn_<orderId>"); null = not reported (tests)
  public string? OrderRef { get; init; }
}

public record PayNowQr
{
  public required PayNowIntentView Intent { get; init; }
  public string? ClientSecret { get; init; }

  // the EMV PayNow payload (render it as a QR); null once the intent is no longer open
  public string? QrCode { get; init; }
  public string? QrPageUrl { get; init; }

  // when the gateway stops accepting this QR (payment attempt expiry)
  public DateTime? ExpiresAt { get; init; }
}

public interface IPayNowGateway
{
  // create (request id ssn_<orderId>) and confirm with PayNow; both idempotent, so a retry returns the same QR
  Task<Result<PayNowQr>> CreateQr(Guid orderId, decimal amount, string currency);

  // null when the gateway has no such intent
  Task<Result<PayNowIntentView?>> Get(string intentId);

  // by merchant order id (the intent id was never stored: a crash between create and save); null = none
  Task<Result<PayNowIntentView?>> FindByOrder(Guid orderId);

  // cancel the intent so it can no longer be paid. The returned view is the gateway's truth AFTER the call: it may
  // say Succeeded (the payer won the race), which the caller must honour
  Task<Result<PayNowIntentView>> Cancel(string intentId, Guid orderId);
}

// ---- refunds owed (sent by PayNow transfer: see PayNowRefund) ----

public enum PayNowRefundReason : byte
{
  Cancelled = 0,
  Refunded = 1,
  Duplicate = 2,
  Terminated = 3,
  LatePaid = 4,
}

public enum PayNowRefundStatus : byte
{
  // owed, not yet sent
  Due = 0,
  InFlight = 1,
  Settled = 2,
  Failed = 3,
  RequireManualIntervention = 4,
  ManuallyPaid = 5,

  // a payout create is being made / its outcome is not known yet: only a gateway READ moves it on
  Sending = 6,

  // an admin reserved it to pay by hand (the sender never touches it): ManuallyPaid once they confirm
  ManualPending = 7,
}

public record PayNowRefund
{
  public required Guid Id { get; init; }
  public required Guid BookingId { get; init; }
  public required Guid OrderId { get; init; }
  public required string UserId { get; init; }
  public required decimal Amount { get; init; }
  public required PayNowRefundReason Reason { get; init; }
  public required PayNowRefundStatus Status { get; init; }
  public required string PayeeLegalName { get; init; }
  public required string PayeePhone { get; init; }
  public int Generation { get; init; }
  public string? TransferId { get; init; }
  public string? FailureReason { get; init; }
  public int Attempts { get; init; }
  public DateTime? EmailSentAt { get; init; }
  public DateTime? PayableAt { get; init; }
  public DateTime? NextAttemptAt { get; init; }
  public DateTime? SettledAt { get; init; }
  public string? ManualReference { get; init; }
  // when this generation's FIRST create was attempted (the gateway de-duplicates a request id for 7 days)
  public DateTime? SendingSince { get; init; }
  // the claiming worker owns the create until then
  public DateTime? SendingUntil { get; init; }
  // bumped by every change: every transition is fenced on it
  public int Version { get; init; }
  public DateTime CreatedAt { get; init; }
  public DateTime UpdatedAt { get; init; }

  public const string Prefix = "ssp_";

  public string RequestId => this.Generation == 0 ? $"{Prefix}{this.Id:N}" : $"{Prefix}{this.Id:N}_{this.Generation}";
}

// Records what a PayNow booking is owed, INSIDE the transaction that ends the booking (one per booking: a repeat is
// a no-op). Sending it is the refund sender's job, after the commit.
public interface IPayNowRefundLedger
{
  // amount null = everything the booking's order paid for it (ticket + priority fee)
  Task<Result<PayNowRefund?>> Owe(Guid bookingId, decimal? amount, PayNowRefundReason reason);

  Task<Result<PayNowRefund?>> ForBooking(Guid bookingId);

  // the refunds of these bookings (booking reads: the trips page)
  Task<Result<IReadOnlyDictionary<Guid, PayNowRefund>>> ForBookings(IReadOnlyList<Guid> bookingIds);
}

// ---- orders ----

public record PayNowOrderCreate
{
  public required Guid Id { get; init; }
  public required string UserId { get; init; }
  public required decimal Amount { get; init; }
  public required string Currency { get; init; }
  public required DateTime ExpiresAt { get; init; }
  public required PayNowPayee Payee { get; init; }
}

public interface IPayNowOrderRepository
{
  Task<Result<Unit>> Create(PayNowOrderCreate order);

  Task<Result<PayNowOrder?>> Get(Guid id, string? userId = null);

  // SELECT ... FOR UPDATE inside the caller's transaction
  Task<Result<PayNowOrder?>> Lock(Guid id);

  Task<Result<PayNowOrder?>> FindByIntent(string intentId);

  // only while the order is still AwaitingPayment; false = it was closed meanwhile (the QR must not be shown)
  Task<Result<bool>> SetQr(Guid id, PayNowQr qr, DateTime expiresAt);

  Task<Result<Unit>> SetStatus(Guid id, PayNowOrderStatus status, DateTime now, decimal? paidAmount = null);

  Task<Result<Unit>> MarkChecked(Guid id, DateTime at);

  // take the receipt for sending until "until" (false = sent already, or another sender holds it)
  Task<Result<bool>> ClaimReceipt(Guid id, DateTime now, DateTime until);

  Task<Result<Unit>> MarkReceiptSent(Guid id, DateTime at);

  // open orders that expired, or were not checked at the gateway since `checkedBefore`
  Task<Result<IReadOnlyList<PayNowOrder>>> ListOpen(DateTime now, DateTime checkedBefore, int limit);

  // the order's bookings AwaitingPayment -> Pending; returns the moved ids
  Task<Result<IReadOnlyList<Guid>>> ActivateBookings(Guid id);

  // the order's bookings AwaitingPayment -> Cancelled
  Task<Result<int>> CancelBookings(Guid id, DateTime now);

  // paid orders whose receipt was not sent (paid before `paidBefore`, so a live send is not raced)
  Task<Result<IReadOnlyList<PayNowOrder>>> ListReceiptsDue(DateTime paidBefore, int limit);

  // An intent made for an order that was closed meanwhile (its QR was never shown) must not stay payable: it is
  // recorded here until the gateway authoritatively cancelled it (or it was paid and settled as LatePaid)
  Task<Result<Unit>> MarkOrphan(Guid id, string intentId);
  Task<Result<Unit>> ClearOrphan(Guid id, string intentId);
  Task<Result<IReadOnlyList<PayNowOrder>>> ListOrphans(int limit);

  // admin list
  Task<Result<IReadOnlyList<PayNowOrder>>> Search(PayNowOrderStatus? status, string? userId, int limit, int skip);

  // the status of the order each booking belongs to (bookings without one are left out)
  Task<Result<IReadOnlyDictionary<Guid, PayNowOrderStatus>>> StatusForBookings(IReadOnlyList<Guid> bookingIds);
}

// What staff and emails see of a payee (the owner sees their own details unmasked)
public static class PayNowMask
{
  // "+6591234567" -> "+65 ****4567"
  public static string Phone(string? phone)
  {
    if (string.IsNullOrEmpty(phone))
      return "";
    var digits = new string(phone.Where(char.IsDigit).ToArray());
    var last4 = digits.Length >= 4 ? digits[^4..] : digits;
    return $"+65 ****{last4}";
  }

  // "Tan Wei Ming" -> "T** W** M**"
  public static string Name(string? name) =>
    string.Join(' ', (name ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => $"{w[0]}**"));
}
