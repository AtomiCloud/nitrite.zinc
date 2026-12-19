using CSharp_Result;
using Domain.Booking;
using Domain.Withdrawal;
using Microsoft.Extensions.Logging;

namespace Domain.PayNow;

// Sending what a PayNow booking is owed, by PayNow transfer (an Airwallex payout to the payee snapshotted on the refund):
//
//   Due --claim--> Sending --create ok / read: found--> InFlight --read: paid--> Settled (+ refund email)
//                          --read: not found (within the de-duplication window)--> Due (SAME request id, backing off)
//                          --read: not found after it--> RequireManualIntervention (outcome unknown: never re-sent)
//   Sending / InFlight --read: failed--> Failed (a human decides: Retry mints the next request id)
//   Settled --a later read says failed / returned--> RequireManualIntervention (never re-sent automatically)
//   Due / Failed / RequireManualIntervention --admin reserve--> ManualPending --admin paid--> ManuallyPaid (+ email)
//
// Rules that keep a refund from being paid twice:
//  - every create of a generation uses ONE deterministic request id (ssp_<refundId>[_<generation>]); a new id is only
//    minted by an admin Retry, after the gateway AUTHORITATIVELY failed the current one;
//  - a create is only made by the sender that CLAIMED the row (Due -> Sending, atomic); the payload is the row's own
//    snapshot, which is only ever changed together with minting a new id (or before the first create);
//  - an unknown outcome is resolved by READING the gateway by request id, never by guessing; the gateway only
//    de-duplicates a request id for 7 days, so a create is never re-sent past DedupeWindow after the first attempt;
//  - money state only ever comes from a gateway READ (a webhook body is a poke);
//  - the sender never touches a refund an admin reserved to pay by hand.
public record PayNowRefundSettings
{
  // off = refunds wait as Due for an admin (retry, or pay by hand); payouts already made are still followed
  public bool AutoSend { get; init; }

  // first back-off after an attempt; doubles per attempt up to MaxRetryAfter
  public TimeSpan RetryAfter { get; init; } = TimeSpan.FromMinutes(5);

  public TimeSpan MaxRetryAfter { get; init; } = TimeSpan.FromHours(1);

  // the gateway de-duplicates a payout request id for 7 days: a create is only ever repeated inside this window
  public TimeSpan DedupeWindow { get; init; } = TimeSpan.FromDays(6);

  // a payout lookup by request id covers the last 30 days: "not found" is only proof inside this window
  public TimeSpan LookupWindow { get; init; } = TimeSpan.FromDays(25);
}

public interface IPayNowRefundRepository
{
  Task<Result<PayNowRefund?>> Get(Guid id);

  // Due, payable now, not backing off
  Task<Result<IReadOnlyList<PayNowRefund>>> ListSendable(DateTime now, int limit);

  // in `status` (Sending / InFlight), not looked at since `before`, least recently looked at first
  Task<Result<IReadOnlyList<PayNowRefund>>> ListStale(PayNowRefundStatus status, DateTime before, int limit);

  // Settled / ManuallyPaid, refund email not sent and not claimed by another sender
  Task<Result<IReadOnlyList<PayNowRefund>>> ListEmailDue(DateTime now, int limit);

  // Due -> Sending for ONE sender (guarded on Due + generation + payable + not backing off): counts the attempt,
  // stamps the generation's first attempt and backs off until `next`. false = not this sender's to send.
  Task<Result<bool>> Claim(Guid id, int generation, DateTime now, DateTime next);

  // guarded transition: only from `from` at `generation` (and `attempts`, when given); false = someone else moved it.
  // nextGeneration mints the next request id (attempts and first-attempt time start again); payee replaces the
  // snapshot and is only ever passed together with a new generation or before the first create.
  Task<Result<bool>> Move(Guid id, PayNowRefundStatus from, int generation, PayNowRefundStatus to,
    string? transferId = null, string? failure = null, bool nextGeneration = false, DateTime? nextAttemptAt = null,
    string? manualReference = null, PayNowPayee? payee = null, int? attempts = null);

  Task<Result<bool>> ClaimEmail(Guid id, DateTime now, DateTime until);

  Task<Result<Unit>> MarkEmailSent(Guid id, DateTime at);

  // a Terminated booking's refund becomes payable once KTMB confirmed the cancellation
  Task<Result<PayNowRefund?>> MakePayable(Guid bookingId, DateTime at);

  Task<Result<IReadOnlyList<PayNowRefund>>> Search(PayNowRefundStatus? status, string? userId, int limit, int skip);
}

public interface IPayNowRefundNotifier
{
  Task<Result<Unit>> RefundSent(PayNowRefund refund);
}

public interface IPayNowRefundService
{
  // the worker: send what is due (AutoSend only), resolve and follow what was sent (always), send refund emails
  Task<int> Sweep(int limit);

  // a payout.transfer.* webhook naming one of our request ids (a POKE: the gateway is read)
  Task<Result<Unit>> OnPayoutEvent(string requestId);

  // admin: send again (an explicit admin action: it is not gated by AutoSend)
  Task<Result<PayNowRefund>> Retry(Guid id);

  // admin: take the refund out of the sender's hands BEFORE paying it from the bank
  Task<Result<PayNowRefund>> ReserveManual(Guid id);

  // admin: the reserved refund was paid outside the gateway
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
    // whatever AutoSend says: a create whose outcome is unknown, and a payout that left, are followed to the end
    var sending = await refunds.ListStale(PayNowRefundStatus.Sending, this.Now - TimeSpan.FromMinutes(1), limit);
    if (sending.IsSuccess())
      foreach (var r in sending.Get())
        if ((await this.Resolve(r)).IsSuccess())
          n++;
    var open = await refunds.ListStale(PayNowRefundStatus.InFlight, this.Now - TimeSpan.FromMinutes(1), limit);
    if (open.IsSuccess())
      foreach (var r in open.Get())
        if ((await this.Follow(r)).IsSuccess())
          n++;
    var emails = await refunds.ListEmailDue(this.Now, limit);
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
    if (read.Get() is not { } r)
      return new Unit();
    // an event for an OLDER generation: that payout was failed by the gateway before a new id was minted; if it
    // turns out paid after all, a second payout may exist: a human must look
    if (requestId != r.RequestId)
      return await this.CheckOldGeneration(r, requestId);
    var result = r.Status switch
    {
      PayNowRefundStatus.Sending => await this.Resolve(r),
      PayNowRefundStatus.InFlight => await this.Follow(r),
      PayNowRefundStatus.Settled => await this.Recheck(r),
      _ => r.ToResult(),
    };
    return result.IsFailure() ? result.FailureOrDefault()! : new Unit();
  }

  // "ssp_<32 hex>" with any generation suffix -> the refund id
  public static Guid? RefundId(string? requestId)
  {
    if (string.IsNullOrEmpty(requestId) || !requestId.StartsWith(PayNowRefund.Prefix, StringComparison.Ordinal))
      return null;
    var rest = requestId[PayNowRefund.Prefix.Length..];
    return rest.Length >= 32 && Guid.TryParseExact(rest[..32], "N", out var g) ? g : null;
  }

  private TimeSpan Backoff(int attempts)
  {
    var factor = Math.Pow(2, Math.Min(attempts, 10));
    var wait = TimeSpan.FromTicks((long)Math.Min(settings.RetryAfter.Ticks * factor, settings.MaxRetryAfter.Ticks));
    return wait < settings.RetryAfter ? settings.RetryAfter : wait;
  }

  // Due -> Sending -> create. Only the sender that claimed the row creates; the payload is the row's snapshot.
  internal async Task<Result<PayNowRefund>> Send(PayNowRefund r)
  {
    if (r.Status != PayNowRefundStatus.Due || r.PayableAt == null || r.PayableAt > this.Now)
      return r;
    if (string.IsNullOrEmpty(r.PayeePhone))
      return await this.Park(r, "no_payee");
    var claimed = await refunds.Claim(r.Id, r.Generation, this.Now, this.Now + this.Backoff(r.Attempts));
    if (claimed.IsFailure())
      return claimed.FailureOrDefault()!;
    if (!claimed.Get())
      return r;
    var sending = r with { Status = PayNowRefundStatus.Sending, Attempts = r.Attempts + 1, SendingSince = r.SendingSince ?? this.Now };

    var created = await gateway.CreatePayout(
      new PayoutRequest
      {
        RequestId = sending.RequestId,
        Amount = sending.Amount,
        PayNowNumber = sending.PayeePhone,
        LegalName = sending.PayeeLegalName,
        Reference = Reference,
      }
    );
    if (created.IsSuccess())
    {
      logger.LogInformation("PayNow refund {RefundId} sent to the gateway", r.Id);
      var moved = await refunds.Move(r.Id, PayNowRefundStatus.Sending, r.Generation, PayNowRefundStatus.InFlight,
        transferId: created.Get().Id);
      return moved.IsFailure() ? moved.FailureOrDefault()! : await this.Reread(r.Id);
    }
    // the create failed or timed out: did it land? Only a READ by our request id decides
    logger.LogWarning("PayNow refund {RefundId}: payout create failed ({Type}); reading the gateway", r.Id,
      created.FailureOrDefault()?.GetType().Name);
    return await this.Resolve(sending);
  }

  // Sending: the outcome of the create is unknown until the gateway is read
  internal async Task<Result<PayNowRefund>> Resolve(PayNowRefund r)
  {
    if (r.Status != PayNowRefundStatus.Sending)
      return r;
    var status = await this.Read(r, null);
    if (status.IsFailure())
    {
      await this.Touch(r);
      return status.FailureOrDefault()!;
    }
    switch (status.Get().Outcome)
    {
      case PayoutOutcome.Settled:
      case PayoutOutcome.InFlight:
        var moved = await refunds.Move(r.Id, PayNowRefundStatus.Sending, r.Generation, PayNowRefundStatus.InFlight,
          transferId: status.Get().ConfirmationNumber);
        if (moved.IsFailure())
          return moved.FailureOrDefault()!;
        var now = await this.Reread(r.Id);
        return status.Get().Outcome == PayoutOutcome.Settled && now.IsSuccess() ? await this.Settle(now.Get()) : now;
      case PayoutOutcome.Failed:
        return await this.FailedAtGateway(r, "payout_failed");
      default:
        // never landed. Inside the de-duplication window the SAME request id may be sent again; past it, a late
        // duplicate could not be told apart: a human decides
        if (r.SendingSince is { } since && this.Now - since >= settings.DedupeWindow)
          return await this.Park(r, "outcome_unknown");
        var back = await refunds.Move(r.Id, PayNowRefundStatus.Sending, r.Generation, PayNowRefundStatus.Due);
        return back.IsFailure() ? back.FailureOrDefault()! : await this.Reread(r.Id);
    }
  }

  // InFlight: read the gateway, and settle / fail / keep waiting
  internal async Task<Result<PayNowRefund>> Follow(PayNowRefund r)
  {
    if (r.Status != PayNowRefundStatus.InFlight)
      return r;
    var status = await this.Read(r, r.TransferId);
    if (status.IsFailure())
    {
      await this.Touch(r);
      return status.FailureOrDefault()!;
    }
    switch (status.Get().Outcome)
    {
      case PayoutOutcome.Settled:
        return await this.Settle(r);
      case PayoutOutcome.Failed:
        return await this.FailedAtGateway(r, "payout_failed");
      default:
        // still moving (or a transfer the read cannot see yet): look again later
        await this.Touch(r);
        return r;
    }
  }

  // a Settled refund the gateway later reports failed / returned: never re-sent automatically
  private async Task<Result<PayNowRefund>> Recheck(PayNowRefund r)
  {
    var status = await this.Read(r, r.TransferId);
    if (status.IsFailure())
      return status.FailureOrDefault()!;
    if (status.Get().Outcome != PayoutOutcome.Failed)
      return r;
    logger.LogError("PayNow refund {RefundId}: a paid payout was later failed / returned by the gateway", r.Id);
    var moved = await refunds.Move(r.Id, PayNowRefundStatus.Settled, r.Generation,
      PayNowRefundStatus.RequireManualIntervention, failure: "paid_then_failed");
    return moved.IsFailure() ? moved.FailureOrDefault()! : await this.Reread(r.Id);
  }

  private async Task<Result<Unit>> CheckOldGeneration(PayNowRefund r, string oldRequestId)
  {
    var status = await gateway.GetPayoutStatus(oldRequestId, null);
    if (status.IsFailure())
      return status.FailureOrDefault()!;
    if (status.Get().Outcome is not (PayoutOutcome.Settled or PayoutOutcome.InFlight)
      || status.Get().RequestId is { } got && got != oldRequestId)
      return new Unit();
    logger.LogError("PayNow refund {RefundId}: an earlier payout (failed before) is alive or paid at the gateway", r.Id);
    if (r.Status is PayNowRefundStatus.RequireManualIntervention or PayNowRefundStatus.ManuallyPaid)
      return new Unit();
    var moved = await refunds.Move(r.Id, r.Status, r.Generation, PayNowRefundStatus.RequireManualIntervention,
      failure: "earlier_payout_alive");
    return moved.IsFailure() ? moved.FailureOrDefault()! : new Unit();
  }

  // reads the current request id; an answer about ANOTHER transfer is not an answer (fail closed)
  private async Task<Result<PayoutStatus>> Read(PayNowRefund r, string? transferId)
  {
    var status = await gateway.GetPayoutStatus(r.RequestId, transferId);
    if (status.IsFailure())
      return status;
    if (status.Get().Outcome != PayoutOutcome.NotFound && status.Get().RequestId is { } got && got != r.RequestId)
    {
      logger.LogError("PayNow refund {RefundId}: the gateway answered with another transfer", r.Id);
      return new InvalidOperationException("The gateway answered a payout lookup with another transfer");
    }
    return status;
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

  // the gateway AUTHORITATIVELY failed this request id: a human decides (a wrong PayNow number is the usual cause)
  private async Task<Result<PayNowRefund>> FailedAtGateway(PayNowRefund r, string reason)
  {
    logger.LogError("PayNow refund {RefundId}: the gateway failed generation {Generation}", r.Id, r.Generation);
    var moved = await refunds.Move(r.Id, r.Status, r.Generation, PayNowRefundStatus.Failed, failure: reason);
    return moved.IsFailure() ? moved.FailureOrDefault()! : await this.Reread(r.Id);
  }

  private async Task<Result<PayNowRefund>> Park(PayNowRefund r, string reason)
  {
    logger.LogError("PayNow refund {RefundId} needs a human ({Reason})", r.Id, reason);
    var moved = await refunds.Move(r.Id, r.Status, r.Generation, PayNowRefundStatus.RequireManualIntervention,
      failure: reason);
    return moved.IsFailure() ? moved.FailureOrDefault()! : await this.Reread(r.Id);
  }

  // a read that failed: the row goes to the back of the stale list (a broken one never starves the others)
  private async Task Touch(PayNowRefund r) =>
    await refunds.Move(r.Id, r.Status, r.Generation, r.Status);

  private bool NeverAttempted(PayNowRefund r) => r.Attempts == 0 && r.SendingSince == null;

  public async Task<Result<PayNowRefund>> Retry(Guid id)
  {
    var read = await this.Reread(id);
    if (read.IsFailure())
      return read;
    var r = read.Get();
    if (r.Status is not (PayNowRefundStatus.Due or PayNowRefundStatus.Failed or PayNowRefundStatus.RequireManualIntervention
        or PayNowRefundStatus.ManualPending))
      return new BookingSubmitException(409, "refund_not_retryable",
        "Only a due, failed, parked or reserved PayNow refund can be retried");
    if (r.PayableAt == null)
      return new BookingSubmitException(409, "refund_not_payable",
        "This refund is payable only once KTMB confirmed the ticket's cancellation");
    var profile = await payees.Get(r.UserId);
    if (profile.IsFailure())
      return profile.FailureOrDefault()!;
    var current = profile.Get();

    Result<bool> moved;
    if (this.NeverAttempted(r))
      // nothing was ever sent for this request id: the customer's CURRENT PayNow details may replace the snapshot
      moved = await refunds.Move(r.Id, r.Status, r.Generation, PayNowRefundStatus.Due, nextAttemptAt: this.Now,
        payee: current, attempts: r.Attempts);
    else
    {
      var status = await this.Read(r, r.TransferId);
      if (status.IsFailure())
        return status.FailureOrDefault()!;
      switch (status.Get().Outcome)
      {
        case PayoutOutcome.Settled:
        case PayoutOutcome.InFlight:
          moved = await refunds.Move(r.Id, r.Status, r.Generation, PayNowRefundStatus.InFlight,
            transferId: status.Get().ConfirmationNumber, attempts: r.Attempts);
          break;
        case PayoutOutcome.Failed:
          // the gateway failed it: the next request id, to the customer's current details
          moved = await refunds.Move(r.Id, r.Status, r.Generation, PayNowRefundStatus.Due, nextGeneration: true,
            nextAttemptAt: this.Now, payee: current, attempts: r.Attempts);
          break;
        default:
          if (r.SendingSince is { } since && this.Now - since >= settings.DedupeWindow)
            return new BookingSubmitException(409, "outcome_unknown",
              "The first payout attempt is too old to repeat safely: check it in Airwallex before paying by hand");
          // never landed, inside the de-duplication window: the SAME request id (and payee) again
          moved = await refunds.Move(r.Id, r.Status, r.Generation, PayNowRefundStatus.Due, nextAttemptAt: this.Now,
            attempts: r.Attempts);
          break;
      }
    }
    if (moved.IsFailure())
      return moved.FailureOrDefault()!;
    if (!moved.Get())
      return new BookingSubmitException(409, "refund_moved", "The refund moved meanwhile: reload it");
    var now = await this.Reread(id);
    if (now.IsFailure())
      return now;
    return now.Get().Status switch
    {
      PayNowRefundStatus.Due => await this.Send(now.Get()),
      PayNowRefundStatus.InFlight => await this.Follow(now.Get()),
      _ => now,
    };
  }

  public async Task<Result<PayNowRefund>> ReserveManual(Guid id)
  {
    var read = await this.Reread(id);
    if (read.IsFailure())
      return read;
    var r = read.Get();
    if (r.Status is not (PayNowRefundStatus.Due or PayNowRefundStatus.Failed or PayNowRefundStatus.RequireManualIntervention))
      return new BookingSubmitException(409, "refund_not_open",
        "Only a due, failed or parked PayNow refund can be reserved to pay by hand");
    if (r.PayableAt == null)
      return new BookingSubmitException(409, "refund_not_payable",
        "This refund is payable only once KTMB confirmed the ticket's cancellation");
    if (!this.NeverAttempted(r) || r.Generation > 0)
    {
      // a payout of ours may exist: it must be authoritatively dead (or provably never made) first
      var status = await this.Read(r, r.TransferId);
      if (status.IsFailure())
        return status.FailureOrDefault()!;
      if (status.Get().Outcome is PayoutOutcome.InFlight or PayoutOutcome.Settled)
        return new BookingSubmitException(409, "payout_alive",
          "A payout for this refund exists at the gateway: follow it (retry) instead of paying by hand");
      if (status.Get().Outcome == PayoutOutcome.NotFound && r.SendingSince is { } since
        && this.Now - since >= settings.LookupWindow)
        return new BookingSubmitException(409, "outcome_unknown",
          "The payout attempt is too old for the gateway lookup: check it in Airwallex first");
    }
    // atomic against the sender: it only ever claims Due at this generation and attempt count
    var moved = await refunds.Move(r.Id, r.Status, r.Generation, PayNowRefundStatus.ManualPending, attempts: r.Attempts);
    if (moved.IsFailure())
      return moved.FailureOrDefault()!;
    if (!moved.Get())
      return new BookingSubmitException(409, "refund_moved", "The refund moved meanwhile: reload it");
    return await this.Reread(id);
  }

  public async Task<Result<PayNowRefund>> MarkManuallyPaid(Guid id, string reference)
  {
    if (string.IsNullOrWhiteSpace(reference) || reference.Trim().Length > 128)
      return new BookingSubmitException(400, "invalid_reference", "Give the payment reference (1 to 128 characters)");
    var read = await this.Reread(id);
    if (read.IsFailure())
      return read;
    var r = read.Get();
    if (r.Status != PayNowRefundStatus.ManualPending)
      return new BookingSubmitException(409, "refund_not_reserved",
        "Reserve the refund (manual-reserve) BEFORE paying it by hand, then mark it paid");
    var moved = await refunds.Move(r.Id, PayNowRefundStatus.ManualPending, r.Generation, PayNowRefundStatus.ManuallyPaid,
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

  // one sender per email (claimed for 5 minutes). A customer without a verified address is skipped by the mail
  // policy: that counts as done (nothing is ever sent to an unverified address, now or later).
  private async Task Email(PayNowRefund r)
  {
    if (r.EmailSentAt != null || r.Status is not (PayNowRefundStatus.Settled or PayNowRefundStatus.ManuallyPaid))
      return;
    try
    {
      var claimed = await refunds.ClaimEmail(r.Id, this.Now, this.Now + TimeSpan.FromMinutes(5));
      if (claimed.IsFailure() || !claimed.Get())
        return;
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
