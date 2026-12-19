using CSharp_Result;
using Domain.Booking;
using Domain.Exceptions;
using Microsoft.Extensions.Logging;

namespace Domain.PayNow;

public record PayNowSettings
{
  // how long a QR may stay unpaid (the gateway's own PayNow QR lives 10 minutes)
  public TimeSpan Ttl { get; init; } = TimeSpan.FromMinutes(10);
  public string Currency { get; init; } = "SGD";

  // a poll re-reads the intent at the gateway at most this often (webhook-lost safety)
  public TimeSpan PollThrottle { get; init; } = TimeSpan.FromSeconds(10);

  // the sweeper re-reads an open order not checked for this long
  public TimeSpan SweepRecheck { get; init; } = TimeSpan.FromSeconds(60);
}

// where a PayNow order's refund target comes from (the user's PayNow profile); null = none saved
public interface IPayNowPayeeSource
{
  Task<Result<PayNowPayee?>> Get(string userId);
}

public interface IPayNowNotifier
{
  // the receipt of a paid order (one email for the whole order)
  Task<Result<Unit>> Receipt(PayNowOrder order);
}

public interface IPayNowOrderService
{
  Task<Result<PayNowOrder>> Create(string userId, string key, string requestHash, BookingSubmitRequest request,
    string[]? callerTokenRoles, int maxLines);

  // refresh = the customer is polling: an open order is re-read at the gateway (throttled) and expired when due
  Task<Result<PayNowOrder?>> Get(string? userId, Guid orderId, bool refresh);

  // the customer abandons the QR. Paid meanwhile = the paid order is returned (the payer won the race)
  Task<Result<PayNowOrder>> Cancel(string? userId, Guid orderId);

  // a payment_intent.* webhook: a POKE, the gateway is asked for the truth
  Task<Result<Unit>> OnIntentEvent(string? requestId, string? intentId);

  // expiry + webhook-lost safety + receipts not sent yet
  Task<int> Sweep(int limit);

  Task<Result<IReadOnlyList<PayNowOrder>>> Search(PayNowOrderStatus? status, string? userId, int limit, int skip);
}

public class PayNowOrderService(
  IPayNowOrderRepository orders,
  IPayNowGateway gateway,
  IPayNowRefundLedger refunds,
  IPayNowPayeeSource payees,
  IPayNowNotifier notifier,
  IBookingSubmitService submit,
  IBookingCdcRepository cdc,
  ITransactionManager transaction,
  PayNowSettings settings,
  ILogger<PayNowOrderService> logger,
  TimeProvider? timeProvider = null
) : IPayNowOrderService
{
  private TimeProvider Clock { get; } = timeProvider ?? TimeProvider.System;

  private DateTime Now => this.Clock.GetUtcNow().UtcDateTime;

  public async Task<Result<PayNowOrder>> Create(string userId, string key, string requestHash,
    BookingSubmitRequest request, string[]? callerTokenRoles, int maxLines)
  {
    // the profile is read by the submit only for a NEW order, after its key replay (a replay never needs it)
    var submitted = await submit.SubmitPayNow(userId, key, requestHash, request, callerTokenRoles, maxLines,
      () => payees.Get(userId),
      settings.Ttl, settings.Currency);
    if (submitted.IsFailure())
      return submitted.FailureOrDefault()!;

    var read = await this.Read(submitted.Get().OrderId);
    if (read.IsFailure())
      return read.FailureOrDefault()!;
    var order = read.Get();
    // a first request, or a replay whose QR step did not finish: (re)make the QR with the same gateway ids
    if (order.IsOpen && order.QrCode == null)
      return await this.MakeQr(order);
    return order;
  }

  private async Task<Result<PayNowOrder>> MakeQr(PayNowOrder order)
  {
    var qr = await gateway.CreateQr(order.Id, order.GatewayAmount, order.Currency);
    if (qr.IsFailure() || qr.Get() is not { } made
      || (made.Intent.State == PayNowIntentState.Open && string.IsNullOrEmpty(made.QrCode)))
    {
      logger.LogError("PayNow order {OrderId}: the gateway could not make a QR ({Type})", order.Id,
        qr.FailureOrDefault()?.GetType().Name ?? "no qr code");
      // nobody saw a QR: close the order (no money moved). If even that fails, the sweeper expires it.
      var closed = await this.Close(order, PayNowOrderStatus.Cancelled);
      // the close found the order paid after all (a payment that won): that is the answer, not an error
      if (closed.IsSuccess() && closed.Get().Status is not (PayNowOrderStatus.Cancelled or PayNowOrderStatus.AwaitingPayment))
        return closed;
      return new BookingSubmitException(502, "paynow_unavailable",
        "PayNow is not available right now. Nothing was charged; please try again");
    }

    var expires = made.ExpiresAt is { } gatewayExpiry && gatewayExpiry < order.ExpiresAt ? gatewayExpiry : order.ExpiresAt;
    var saved = await orders.SetQr(order.Id, made, expires);
    if (saved.IsFailure())
      return saved.FailureOrDefault()!;
    if (!saved.Get())
      return await this.Orphan(order, made.Intent);
    if (made.Intent.State == PayNowIntentState.Succeeded)
    {
      var settled = await this.Settle(order with { IntentId = made.Intent.IntentId }, made.Intent);
      if (settled.IsFailure())
        return settled.FailureOrDefault()!;
    }
    return await this.Read(order.Id);
  }

  public async Task<Result<PayNowOrder?>> Get(string? userId, Guid orderId, bool refresh)
  {
    var found = await orders.Get(orderId, userId);
    if (found.IsFailure() || found.Get() is not { } order)
      return found;
    if (!refresh || !order.IsOpen)
      return order;
    // best effort: the poll must answer even while the gateway is down
    if (this.Now >= order.ExpiresAt)
      await this.Close(order, PayNowOrderStatus.Expired);
    else if (order.IntentId != null
      && (order.LastCheckedAt == null || this.Now - order.LastCheckedAt.Value >= settings.PollThrottle))
      await this.Settle(order);
    return await orders.Get(orderId, userId);
  }

  public async Task<Result<PayNowOrder>> Cancel(string? userId, Guid orderId)
  {
    var found = await orders.Get(orderId, userId);
    if (found.IsFailure())
      return found.FailureOrDefault()!;
    if (found.Get() is not { } order)
      return new NotFoundException(typeof(PayNowOrder), orderId.ToString());
    if (!order.IsOpen)
      return order;
    var closed = await this.Close(order, PayNowOrderStatus.Cancelled);
    if (closed.IsFailure())
      return closed.FailureOrDefault()!;
    return await this.Read(orderId);
  }

  public async Task<Result<Unit>> OnIntentEvent(string? requestId, string? intentId)
  {
    var orderId = PayNowIds.OrderId(requestId);
    var found = orderId is { } id
      ? await orders.Get(id)
      : !string.IsNullOrEmpty(intentId)
        ? await orders.FindByIntent(intentId)
        : new Result<PayNowOrder?>((PayNowOrder?)null);
    if (found.IsFailure())
      return found.FailureOrDefault()!;
    if (found.Get() is not { } order)
    {
      // not ours (or not stored yet: the create call answers the customer and the poll / sweeper settle it)
      logger.LogInformation("PayNow intent event for no known order: acknowledged");
      return new Unit();
    }
    // the event names the intent: prefer it when the order has not stored one yet (crash between create and save)
    var settled = await this.Settle(order.IntentId == null && !string.IsNullOrEmpty(intentId)
      ? order with { IntentId = intentId }
      : order);
    return settled.IsFailure() ? settled.FailureOrDefault()! : new Unit();
  }

  public async Task<int> Sweep(int limit)
  {
    var n = 0;
    var open = await orders.ListOpen(this.Now, this.Now - settings.SweepRecheck, limit);
    if (open.IsFailure())
    {
      logger.LogError("PayNow sweep could not list open orders ({Type})", open.FailureOrDefault()?.GetType().Name);
      return 0;
    }
    foreach (var order in open.Get())
    {
      var r = this.Now >= order.ExpiresAt
        ? await this.Close(order, PayNowOrderStatus.Expired)
        : await this.Settle(order);
      if (r.IsSuccess())
        n++;
    }
    // an intent made after its order closed whose cancel did not go through: try again until the gateway answers
    var orphans = await orders.ListOrphans(limit);
    if (orphans.IsSuccess())
      foreach (var order in orphans.Get())
      {
        var read = await gateway.Get(order.OrphanIntentId!);
        if (read.IsSuccess() && read.Get() is { } view && (await this.Orphan(order, view)).IsSuccess())
          n++;
      }
    // a receipt the paid path could not send (mail outage, crash after the commit)
    var receipts = await orders.ListReceiptsDue(this.Now - TimeSpan.FromMinutes(1), limit);
    if (receipts.IsSuccess())
      foreach (var order in receipts.Get())
        await this.SendReceipt(order.Id);
    return n;
  }

  public Task<Result<IReadOnlyList<PayNowOrder>>> Search(PayNowOrderStatus? status, string? userId, int limit, int skip) =>
    orders.Search(status, userId, limit, skip);

  // ---- core ----

  // Reads the gateway's truth (unless given) and applies it. Only a SUCCEEDED intent moves anything.
  internal async Task<Result<PayNowOrder>> Settle(PayNowOrder order, PayNowIntentView? known = null)
  {
    if (order.Status is PayNowOrderStatus.Paid or PayNowOrderStatus.LatePaid or PayNowOrderStatus.RequireManualIntervention)
      return order;
    var view = known;
    if (view == null)
    {
      var read = order.IntentId != null ? await gateway.Get(order.IntentId) : await gateway.FindByOrder(order.Id);
      if (read.IsFailure())
        return read.FailureOrDefault()!;
      view = read.Get();
    }
    if (view is not { State: PayNowIntentState.Succeeded })
    {
      await orders.MarkChecked(order.Id, this.Now);
      return order;
    }
    // only an intent the gateway itself ties to THIS order may pay it
    if (view.OrderRef != null && view.OrderRef != PayNowIds.Request(order.Id))
    {
      logger.LogError("PayNow order {OrderId}: an intent of another order was offered; ignored", order.Id);
      return order;
    }

    IReadOnlyList<Guid> activated = [];
    var outcome = PayNowOrderStatus.AwaitingPayment;
    var paidAt = this.Now;
    var result = await transaction.StartReadCommitted<PayNowOrder>(async () =>
    {
      var locked = await orders.Lock(order.Id);
      if (locked.IsFailure())
        return locked.FailureOrDefault()!;
      if (locked.Get() is not { } current)
        return new NotFoundException(typeof(PayNowOrder), order.Id.ToString());
      if (current.Status is PayNowOrderStatus.Paid or PayNowOrderStatus.LatePaid
        or PayNowOrderStatus.RequireManualIntervention)
        return current;

      var paid = view.CapturedAmount > 0 ? view.CapturedAmount : view.Amount ?? 0m;
      if (!string.Equals(view.Currency, current.Currency, StringComparison.OrdinalIgnoreCase) || paid != current.GatewayAmount)
      {
        outcome = PayNowOrderStatus.RequireManualIntervention;
        var parked = await orders.SetStatus(current.Id, outcome, paidAt, paid);
        return parked.IsFailure() ? parked.FailureOrDefault()! : current;
      }

      if (current.Status == PayNowOrderStatus.AwaitingPayment)
      {
        outcome = PayNowOrderStatus.Paid;
        var set = await orders.SetStatus(current.Id, outcome, paidAt, paid);
        if (set.IsFailure())
          return set.FailureOrDefault()!;
        // every booking of the order enters the queue in this same transaction
        var moved = await orders.ActivateBookings(current.Id);
        if (moved.IsFailure())
          return moved.FailureOrDefault()!;
        activated = moved.Get();
        return current;
      }

      // Expired / Cancelled: the money arrived after we closed the order; every booking is refunded in full
      outcome = PayNowOrderStatus.LatePaid;
      var late = await orders.SetStatus(current.Id, outcome, paidAt, paid);
      if (late.IsFailure())
        return late.FailureOrDefault()!;
      foreach (var bookingId in current.BookingIds)
      {
        var owed = await refunds.Owe(bookingId, null, PayNowRefundReason.LatePaid);
        if (owed.IsFailure())
          return owed.FailureOrDefault()!;
      }
      return current;
    });
    if (result.IsFailure())
      return result;

    switch (outcome)
    {
      case PayNowOrderStatus.Paid:
        logger.LogInformation("PayNow order {OrderId} paid: {Count} booking(s) queued", order.Id, activated.Count);
        if (activated.Count > 0)
          await cdc.Add("create");
        await this.SendReceipt(order.Id);
        break;
      case PayNowOrderStatus.LatePaid:
        logger.LogWarning("PayNow order {OrderId} was paid after it closed: every booking is refunded", order.Id);
        break;
      case PayNowOrderStatus.RequireManualIntervention:
        logger.LogError("PayNow order {OrderId} was paid a different amount or currency: parked for a human", order.Id);
        break;
    }
    return await this.Read(order.Id);
  }

  // Cancels the intent FIRST and acts on the gateway's answer: a payment that won the race is settled, never lost.
  // The order was closed while its QR was being made (a cancel / expiry that ran before the intent existed): the
  // intent must not stay payable. Cancel it at the gateway; one that was paid meanwhile settles (LatePaid: owed back).
  private async Task<Result<PayNowOrder>> Orphan(PayNowOrder order, PayNowIntentView intent)
  {
    logger.LogWarning("PayNow order {OrderId} closed while its QR was made: cancelling the new intent", order.Id);
    // durable first: until the gateway answers, the sweep keeps trying (the QR was never shown to anyone)
    var marked = await orders.MarkOrphan(order.Id, intent.IntentId);
    if (marked.IsFailure())
      return marked.FailureOrDefault()!;
    var view = intent;
    if (intent.State == PayNowIntentState.Open)
    {
      var cancelled = await gateway.Cancel(intent.IntentId, order.Id);
      if (cancelled.IsFailure())
        return cancelled.FailureOrDefault()!;
      view = cancelled.Get();
    }
    if (view.State == PayNowIntentState.Succeeded)
    {
      var settled = await this.Settle(order with { IntentId = intent.IntentId }, view);
      if (settled.IsFailure())
        return settled.FailureOrDefault()!;
    }
    else if (view.State != PayNowIntentState.Cancelled)
      return new InvalidOperationException("The orphan PayNow intent is still open at the gateway");
    var cleared = await orders.ClearOrphan(order.Id, intent.IntentId);
    if (cleared.IsFailure())
      return cleared.FailureOrDefault()!;
    return await this.Read(order.Id);
  }

  // Closes an unpaid order: cancel at the gateway FIRST, then (under the order's row lock) cancel the bookings. The
  // close only commits for the intent it actually cancelled: when a QR was saved meanwhile (a create that landed
  // after this close looked), it starts again for that intent. A create that lands after the commit cannot save its
  // QR (SetQr needs an open order) and cancels its own intent (Orphan).
  internal async Task<Result<PayNowOrder>> Close(PayNowOrder order, PayNowOrderStatus to, int round = 0)
  {
    if (!order.IsOpen)
      return order;
    var intentId = order.IntentId;
    if (intentId == null)
    {
      // a crash between create and save leaves an intent we never stored: find it by our order id
      var found = await gateway.FindByOrder(order.Id);
      if (found.IsFailure())
        return found.FailureOrDefault()!;
      if (found.Get() is { State: PayNowIntentState.Succeeded } paidView)
        return await this.Settle(order with { IntentId = paidView.IntentId }, paidView);
      intentId = found.Get() is { State: PayNowIntentState.Open } openView ? openView.IntentId : null;
    }
    if (intentId != null)
    {
      var cancelled = await gateway.Cancel(intentId, order.Id);
      if (cancelled.IsFailure())
        return cancelled.FailureOrDefault()!;
      var view = cancelled.Get();
      if (view.State == PayNowIntentState.Succeeded)
        return await this.Settle(order with { IntentId = intentId }, view);
      if (view.State != PayNowIntentState.Cancelled)
        return new InvalidOperationException("The PayNow intent is still open at the gateway");
    }

    var now = this.Now;
    PayNowOrder? moved = null;
    var result = await transaction.StartReadCommitted<PayNowOrder>(async () =>
    {
      moved = null;
      var locked = await orders.Lock(order.Id);
      if (locked.IsFailure())
        return locked.FailureOrDefault()!;
      if (locked.Get() is not { } current)
        return new NotFoundException(typeof(PayNowOrder), order.Id.ToString());
      if (!current.IsOpen)
        return current;
      if (current.IntentId != null && current.IntentId != intentId)
      {
        moved = current;
        return current;
      }
      var set = await orders.SetStatus(current.Id, to, now);
      if (set.IsFailure())
        return set.FailureOrDefault()!;
      var bookings = await orders.CancelBookings(current.Id, now);
      return bookings.IsFailure() ? bookings.FailureOrDefault()! : current;
    });
    if (result.IsFailure())
      return result;
    if (moved != null)
      return round < 2
        ? await this.Close(moved, to, round + 1)
        : new InvalidOperationException("The PayNow order kept changing while it was closed: retried by the sweep");
    // the unpaid bookings held their passenger's place and priority slot: tell tin the slot counts changed
    await cdc.Add("update");
    return await this.Read(order.Id);
  }

  private async Task SendReceipt(Guid orderId)
  {
    try
    {
      var read = await orders.Get(orderId);
      if (read.IsFailure() || read.Get() is not { Status: PayNowOrderStatus.Paid, ReceiptEmailSentAt: null } order)
        return;
      // one sender at a time; a sender that dies mid-send lets the claim run out and the sweep sends it again
      var claimed = await orders.ClaimReceipt(orderId, this.Now, this.Now + TimeSpan.FromMinutes(5));
      if (claimed.IsFailure() || !claimed.Get())
        return;
      var sent = await notifier.Receipt(order);
      if (sent.IsSuccess())
        await orders.MarkReceiptSent(orderId, this.Now);
      else
        logger.LogWarning("PayNow receipt for order {OrderId} not sent ({Type})", orderId,
          sent.FailureOrDefault()?.GetType().Name);
    }
    catch (Exception e)
    {
      logger.LogWarning("PayNow receipt for order {OrderId} not sent ({Type})", orderId, e.GetType().Name);
    }
  }

  private async Task<Result<PayNowOrder>> Read(Guid id)
  {
    var read = await orders.Get(id);
    if (read.IsFailure())
      return read.FailureOrDefault()!;
    return read.Get() is { } order ? order : new NotFoundException(typeof(PayNowOrder), id.ToString());
  }
}

public static class PayNowExpiry
{
  // a QR may not outlive the earliest purchase cutoff of its lines (one minute of margin)
  public static DateTime For(DateTime now, TimeSpan ttl, IEnumerable<BookingRecord> lines)
  {
    var expires = now + ttl;
    foreach (var l in lines)
    {
      var cutoff = BookingPurchaseTiming.DepartureUtc(l.Date, l.Time) - BookingPurchaseTiming.MinimumLeadTime
        - TimeSpan.FromMinutes(1);
      if (cutoff < expires)
        expires = cutoff;
    }
    return expires < now ? now : expires;
  }
}
