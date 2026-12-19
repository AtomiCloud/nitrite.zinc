using CSharp_Result;
using Domain.Booking;
using Domain.Withdrawal;
using Microsoft.Extensions.Logging;

namespace Domain.PayNow;

// Sending what a PayNow booking is owed, by PayNow transfer (an Airwallex payout to the order's payee):
//
//   Due (payable) --create payout--> InFlight --gateway says paid--> Settled (+ refund email)
//                                            --gateway says failed--> Due again with the NEXT request id
//                                                                     (after MaxGenerations: RequireManualIntervention)
//   any open state --admin--> ManuallyPaid (+ refund email)
//
// The payout is created with a deterministic request id (ssp_<refundId>[_<generation>]), so a retried create can never
// pay twice; a new generation (new id) is only ever minted after the gateway AUTHORITATIVELY failed the previous one.
// Money state is only ever taken from a gateway READ, never from a webhook body.
public record PayNowRefundSettings
{
  // off = refunds wait as Due for an admin (manual payout + mark paid)
  public bool AutoSend { get; init; }

  // authoritative failures before a human takes over
  public int MaxGenerations { get; init; } = 3;

  // create attempts whose outcome stayed unknown before a human takes over
  public int MaxAttempts { get; init; } = 10;

  public TimeSpan RetryAfter { get; init; } = TimeSpan.FromMinutes(5);
}

public interface IPayNowRefundRepository
{
  Task<Result<PayNowRefund?>> Get(Guid id);

  // due and payable now, not backing off
  Task<Result<IReadOnlyList<PayNowRefund>>> ListSendable(DateTime now, int limit);

  // InFlight, not looked at since `before`
  Task<Result<IReadOnlyList<PayNowRefund>>> ListInFlight(DateTime before, int limit);

  // settled / paid by hand, refund email not sent yet
  Task<Result<IReadOnlyList<PayNowRefund>>> ListEmailDue(DateTime before, int limit);

  // count an attempt and back off until `next` (guarded on status + generation); false = someone else moved it
  Task<Result<bool>> BeginAttempt(Guid id, int generation, DateTime next);

  // guarded transition: only from `from` at `generation`; false = someone else moved it
  Task<Result<bool>> Move(Guid id, PayNowRefundStatus from, int generation, PayNowRefundStatus to,
    string? transferId = null, string? failure = null, bool nextGeneration = false, DateTime? nextAttemptAt = null,
    string? manualReference = null);

  Task<Result<Unit>> MarkEmailSent(Guid id, DateTime at);

  // a Terminated booking's refund becomes payable once KTMB confirmed the cancellation
  Task<Result<PayNowRefund?>> MakePayable(Guid bookingId, DateTime at);

  Task<Result<IReadOnlyList<PayNowRefund>>> Search(PayNowRefundStatus? status, string? userId, int limit, int skip);

  // the user's CURRENT payout profile replaces the snapshot (admin retry after a bad number); only while not in flight
  Task<Result<bool>> RetargetPayee(Guid id, PayNowPayee payee);
}

public interface IPayNowRefundNotifier
{
  Task<Result<Unit>> RefundSent(PayNowRefund refund);
}

public interface IPayNowRefundService
{
  // the worker: send what is due, look at what is in flight, send refund emails that did not go out
  Task<int> Sweep(int limit);

  // a payout.transfer.* webhook naming one of our request ids (a POKE: the gateway is read)
  Task<Result<Unit>> OnPayoutEvent(string requestId);

  // admin: try again (a Failed / parked refund gets a fresh request id; the payee is re-read from the profile)
  Task<Result<PayNowRefund>> Retry(Guid id);

  // admin: paid outside the gateway
  Task<Result<PayNowRefund>> MarkManuallyPaid(Guid id, string reference);

  Task<Result<IReadOnlyList<PayNowRefund>>> Search(PayNowRefundStatus? status, string? userId, int limit, int skip);
}


public class PayNowRefundService(
  IPayNowRefundRepository refunds,
  IPayoutGateway gateway,
  IPayNowRefundNotifier notifier,
  IPayNowPayeeSource payees,
  PayNowRefundSettings settings,
  ILogger<PayNowRefundService> logger,
  TimeProvider? timeProvider = null
) : IPayNowRefundService
{
  private TimeProvider Clock { get; } = timeProvider ?? TimeProvider.System;

  private DateTime Now => this.Clock.GetUtcNow().UtcDateTime;

  public static string Reference => $"{Brand.Name} Refund";

  public async Task<int> Sweep(int limit)
  {
    var n = 0;
    if (settings.AutoSend)
    {
      var due = await refunds.ListSendable(this.Now, limit);
      if (due.IsSuccess())
        foreach (var r in due.Get())
          if ((await this.Send(r)).IsSuccess())
            n++;
    }
    // in flight: whatever AutoSend says now, a payout that left must be followed to its end
    var open = await refunds.ListInFlight(this.Now - TimeSpan.FromMinutes(1), limit);
    if (open.IsSuccess())
      foreach (var r in open.Get())
        if ((await this.Follow(r)).IsSuccess())
          n++;
    var emails = await refunds.ListEmailDue(this.Now - TimeSpan.FromMinutes(1), limit);
    if (emails.IsSuccess())
      foreach (var r in emails.Get())
        await this.Email(r);
    return n;
  }

  public async Task<Result<Unit>> OnPayoutEvent(string requestId)
  {
    var id = RefundId(requestId);
    if (id == null)
      return new Unit();
    var read = await refunds.Get(id.Value);
    if (read.IsFailure())
      return read.FailureOrDefault()!;
    if (read.Get() is not { Status: PayNowRefundStatus.InFlight } r)
      return new Unit();
    var followed = await this.Follow(r);
    return followed.IsFailure() ? followed.FailureOrDefault()! : new Unit();
  }

  // "ssp_<32 hex>" with any generation suffix -> the refund id
  public static Guid? RefundId(string? requestId)
  {
    if (string.IsNullOrEmpty(requestId) || !requestId.StartsWith(PayNowRefund.Prefix, StringComparison.Ordinal))
      return null;
    var rest = requestId[PayNowRefund.Prefix.Length..];
    return rest.Length >= 32 && Guid.TryParseExact(rest[..32], "N", out var g) ? g : null;
  }

  // Due -> InFlight. Idempotent at the gateway (same request id); an unknown outcome is resolved by a READ.
  internal async Task<Result<PayNowRefund>> Send(PayNowRefund r)
  {
    if (r.Status != PayNowRefundStatus.Due)
      return r;
    if (string.IsNullOrEmpty(r.PayeePhone))
      return await this.Park(r, "no_payee");
    if (r.Attempts >= settings.MaxAttempts)
      return await this.Park(r, "attempts_exhausted");
    var begun = await refunds.BeginAttempt(r.Id, r.Generation, this.Now + settings.RetryAfter);
    if (begun.IsFailure())
      return begun.FailureOrDefault()!;
    if (!begun.Get())
      return r;

    var created = await gateway.CreatePayout(
      new PayoutRequest
      {
        RequestId = r.RequestId,
        Amount = r.Amount,
        PayNowNumber = r.PayeePhone,
        LegalName = r.PayeeLegalName,
        Reference = Reference,
      }
    );
    if (created.IsSuccess())
    {
      var moved = await refunds.Move(r.Id, PayNowRefundStatus.Due, r.Generation, PayNowRefundStatus.InFlight,
        transferId: created.Get().Id);
      logger.LogInformation("PayNow refund {RefundId} sent to the gateway", r.Id);
      return moved.IsFailure() ? moved.FailureOrDefault()! : await this.Reread(r.Id);
    }

    // the create failed or timed out: did it land? Read by our request id; never mint a new one on a guess
    logger.LogWarning("PayNow refund {RefundId}: payout create failed ({Type}); reading the gateway", r.Id,
      created.FailureOrDefault()?.GetType().Name);
    var status = await gateway.GetPayoutStatus(r.RequestId, null);
    if (status.IsFailure())
      return status.FailureOrDefault()!;
    return status.Get().Outcome switch
    {
      // never landed: stays Due, retried with the SAME request id after the back-off
      PayoutOutcome.NotFound => r,
      PayoutOutcome.Failed => await this.FailedAtGateway(r with { Status = PayNowRefundStatus.Due },
        PayNowRefundStatus.Due, "payout_refused"),
      _ => await this.MoveAndFollow(r, status.Get()),
    };
  }

  private async Task<Result<PayNowRefund>> MoveAndFollow(PayNowRefund r, PayoutStatus status)
  {
    var moved = await refunds.Move(r.Id, PayNowRefundStatus.Due, r.Generation, PayNowRefundStatus.InFlight,
      transferId: status.ConfirmationNumber);
    if (moved.IsFailure())
      return moved.FailureOrDefault()!;
    return status.Outcome == PayoutOutcome.Settled
      ? await this.Settle(r with { Status = PayNowRefundStatus.InFlight, TransferId = status.ConfirmationNumber })
      : await this.Reread(r.Id);
  }

  // InFlight: read the gateway, and settle / fail / keep waiting
  internal async Task<Result<PayNowRefund>> Follow(PayNowRefund r)
  {
    if (r.Status != PayNowRefundStatus.InFlight)
      return r;
    var status = await gateway.GetPayoutStatus(r.RequestId, r.TransferId);
    if (status.IsFailure())
      return status.FailureOrDefault()!;
    switch (status.Get().Outcome)
    {
      case PayoutOutcome.Settled:
        return await this.Settle(r);
      case PayoutOutcome.Failed:
        return await this.FailedAtGateway(r, PayNowRefundStatus.InFlight, "payout_failed");
      case PayoutOutcome.NotFound when r.TransferId == null:
        // the create never landed after all: back to Due, same request id
        var back = await refunds.Move(r.Id, PayNowRefundStatus.InFlight, r.Generation, PayNowRefundStatus.Due);
        return back.IsFailure() ? back.FailureOrDefault()! : await this.Reread(r.Id);
      default:
        // still moving (or a known transfer the read cannot see yet): touch it so the sweep spaces its reads
        var touched = await refunds.Move(r.Id, PayNowRefundStatus.InFlight, r.Generation, PayNowRefundStatus.InFlight);
        return touched.IsFailure() ? touched.FailureOrDefault()! : r;
    }
  }

  private async Task<Result<PayNowRefund>> Settle(PayNowRefund r)
  {
    var moved = await refunds.Move(r.Id, PayNowRefundStatus.InFlight, r.Generation, PayNowRefundStatus.Settled);
    if (moved.IsFailure())
      return moved.FailureOrDefault()!;
    var now = await this.Reread(r.Id);
    if (moved.Get() && now.IsSuccess())
    {
      logger.LogInformation("PayNow refund {RefundId} settled", r.Id);
      await this.Email(now.Get());
    }
    return now;
  }

  // the gateway AUTHORITATIVELY failed this request id: the next generation (a new id) is due, or a human takes over
  private async Task<Result<PayNowRefund>> FailedAtGateway(PayNowRefund r, PayNowRefundStatus from, string reason)
  {
    logger.LogWarning("PayNow refund {RefundId}: the gateway failed generation {Generation}", r.Id, r.Generation);
    var last = r.Generation + 1 >= settings.MaxGenerations;
    var moved = await refunds.Move(r.Id, from, r.Generation,
      last ? PayNowRefundStatus.RequireManualIntervention : PayNowRefundStatus.Due,
      failure: reason, nextGeneration: true, nextAttemptAt: this.Now + settings.RetryAfter);
    return moved.IsFailure() ? moved.FailureOrDefault()! : await this.Reread(r.Id);
  }

  private async Task<Result<PayNowRefund>> Park(PayNowRefund r, string reason)
  {
    logger.LogError("PayNow refund {RefundId} needs a human ({Reason})", r.Id, reason);
    var moved = await refunds.Move(r.Id, r.Status, r.Generation, PayNowRefundStatus.RequireManualIntervention,
      failure: reason);
    return moved.IsFailure() ? moved.FailureOrDefault()! : await this.Reread(r.Id);
  }

  public async Task<Result<PayNowRefund>> Retry(Guid id)
  {
    var read = await this.Reread(id);
    if (read.IsFailure())
      return read;
    var r = read.Get();
    if (r.Status is not (PayNowRefundStatus.Failed or PayNowRefundStatus.RequireManualIntervention or PayNowRefundStatus.Due))
      return new BookingSubmitException(409, "refund_not_retryable",
        "Only a due, failed or parked PayNow refund can be retried");
    // the customer may have fixed their PayNow details since: send to the current profile
    var profile = await payees.Get(r.UserId);
    if (profile.IsFailure())
      return profile.FailureOrDefault()!;
    if (profile.Get() is { } payee)
    {
      var retargeted = await refunds.RetargetPayee(r.Id, payee);
      if (retargeted.IsFailure())
        return retargeted.FailureOrDefault()!;
    }
    // a parked refund whose last request id may still be alive at the gateway is never re-minted blindly: a request id
    // that never landed is reused as is; one that failed gets the next generation
    var status = await gateway.GetPayoutStatus(r.RequestId, r.TransferId);
    if (status.IsFailure())
      return status.FailureOrDefault()!;
    var moved = status.Get().Outcome switch
    {
      PayoutOutcome.Settled or PayoutOutcome.InFlight => await refunds.Move(r.Id, r.Status, r.Generation,
        PayNowRefundStatus.InFlight, transferId: status.Get().ConfirmationNumber),
      PayoutOutcome.Failed => await refunds.Move(r.Id, r.Status, r.Generation, PayNowRefundStatus.Due,
        nextGeneration: true, nextAttemptAt: this.Now),
      _ => await refunds.Move(r.Id, r.Status, r.Generation, PayNowRefundStatus.Due, nextAttemptAt: this.Now),
    };
    if (moved.IsFailure())
      return moved.FailureOrDefault()!;
    var now = await this.Reread(id);
    if (now.IsFailure())
      return now;
    return now.Get().Status switch
    {
      PayNowRefundStatus.Due => await this.Send(now.Get() with { Attempts = 0 }),
      PayNowRefundStatus.InFlight => await this.Follow(now.Get()),
      _ => now,
    };
  }

  public async Task<Result<PayNowRefund>> MarkManuallyPaid(Guid id, string reference)
  {
    if (string.IsNullOrWhiteSpace(reference) || reference.Length > 128)
      return new BookingSubmitException(400, "invalid_reference", "Give the payment reference (1 to 128 characters)");
    var read = await this.Reread(id);
    if (read.IsFailure())
      return read;
    var r = read.Get();
    if (r.Status is not (PayNowRefundStatus.Due or PayNowRefundStatus.Failed or PayNowRefundStatus.RequireManualIntervention))
      return new BookingSubmitException(409, "refund_not_open",
        "Only a due, failed or parked PayNow refund can be marked paid by hand (an in-flight payout must settle first)");
    // a payout of ours may still be alive: refuse rather than risk paying twice
    if (r.Attempts > 0 || r.Generation > 0)
    {
      var status = await gateway.GetPayoutStatus(r.RequestId, r.TransferId);
      if (status.IsFailure())
        return status.FailureOrDefault()!;
      if (status.Get().Outcome is PayoutOutcome.InFlight or PayoutOutcome.Settled)
        return new BookingSubmitException(409, "payout_alive",
          "A payout for this refund exists at the gateway: retry it instead of paying by hand");
    }
    var moved = await refunds.Move(r.Id, r.Status, r.Generation, PayNowRefundStatus.ManuallyPaid,
      manualReference: reference.Trim());
    if (moved.IsFailure())
      return moved.FailureOrDefault()!;
    if (!moved.Get())
      return new BookingSubmitException(409, "refund_moved", "The refund moved meanwhile: reload it");
    var now = await this.Reread(id);
    if (now.IsSuccess())
      await this.Email(now.Get());
    return now;
  }

  public Task<Result<IReadOnlyList<PayNowRefund>>> Search(PayNowRefundStatus? status, string? userId, int limit, int skip) =>
    refunds.Search(status, userId, limit, skip);

  private async Task Email(PayNowRefund r)
  {
    if (r.EmailSentAt != null || r.Status is not (PayNowRefundStatus.Settled or PayNowRefundStatus.ManuallyPaid))
      return;
    try
    {
      var sent = await notifier.RefundSent(r);
      if (sent.IsSuccess())
        await refunds.MarkEmailSent(r.Id, this.Now);
      else
        logger.LogWarning("PayNow refund email for {RefundId} not sent ({Type})", r.Id, sent.FailureOrDefault()?.GetType().Name);
    }
    catch (Exception e)
    {
      logger.LogWarning("PayNow refund email for {RefundId} not sent ({Type})", r.Id, e.GetType().Name);
    }
  }

  private async Task<Result<PayNowRefund>> Reread(Guid id)
  {
    var read = await refunds.Get(id);
    if (read.IsFailure())
      return read.FailureOrDefault()!;
    return read.Get() is { } r ? r : new Exceptions.NotFoundException(typeof(PayNowRefund), id.ToString());
  }
}

public static class PayNowRefundReasons
{
  // the first sentence of the refund email
  public static string Sentence(PayNowRefundReason reason) =>
    reason switch
    {
      PayNowRefundReason.Cancelled => "Your booking was cancelled before we got the ticket.",
      PayNowRefundReason.Refunded => "We could not get your ticket before the cut-off.",
      PayNowRefundReason.Duplicate => "This passenger already holds a ticket for this train, so we did not buy another.",
      PayNowRefundReason.Terminated => "KTMB confirmed the cancellation of your ticket. The cancellation fee is kept.",
      PayNowRefundReason.LatePaid => "Your PayNow payment arrived after the QR had expired, so the booking was not made.",
      _ => "Your booking did not go ahead.",
    };
}
