using CSharp_Result;
using Domain.Booking;
using Domain.Withdrawal;
using Microsoft.Extensions.Logging;

namespace Domain.PayNow;

// Sending what a PayNow booking is owed, by PayNow transfer (an Airwallex payout to the payee snapshotted on the refund):
//
//   Due --claim (lease)--> Sending --create ok / read: found--> InFlight --read: paid--> Settled (+ refund email)
//                                  --read: not found, lease over, inside the de-dup window--> Due (SAME request id)
//                                  --read: not found past the de-dup window--> RequireManualIntervention
//   Sending / InFlight --read: failed--> Failed (a human decides: Retry mints the next request id)
//   Due / Failed / RequireManualIntervention --admin reserve--> ManualPending --admin paid--> ManuallyPaid (+ email)
//                                                                            --admin release--> RequireManualIntervention
//
// Rules that keep a refund from being paid twice:
//  - FENCING: every change is one UPDATE guarded on the row's Version (bumped by every change), so a decision taken
//    on an old snapshot (a stale read, a stale payee, a stalled worker) can never be applied;
//  - one request id per generation (ssp_<refundId>[_<generation>]); a new one is only minted by an admin Retry once
//    EVERY earlier generation reads failed at the gateway;
//  - a create is only POSTed by the worker that CLAIMED the row (Due -> Sending) and only within its lease; nobody
//    else may decide "not found" until that lease is over; the payload is the row as claimed;
//  - a create is never repeated past DedupeWindow after the generation's first attempt (the gateway de-duplicates a
//    request id for 7 days): such a row goes to a human without another POST;
//  - money state only ever comes from a gateway READ that names OUR request id (a webhook body is a poke);
//  - a refund reserved to pay by hand is exclusive: only "paid" or an explicit "release" moves it;
//  - an earlier payout found alive / paid, or a paid one later failed, escalates to a human and blocks retry and
//    manual payment until resolved outside the app.
public record PayNowRefundSettings
{
  // off = refunds wait as Due for an admin (retry, or pay by hand); payouts already made are still followed
  public bool AutoSend { get; init; }

  // first back-off after an attempt; doubles per attempt up to MaxRetryAfter
  public TimeSpan RetryAfter { get; init; } = TimeSpan.FromMinutes(5);

  public TimeSpan MaxRetryAfter { get; init; } = TimeSpan.FromHours(1);

  // how long a claimed worker owns its create (well above the HTTP timeout); nobody resolves the row before it ends
  public TimeSpan Lease { get; init; } = TimeSpan.FromMinutes(5);

  // the gateway de-duplicates a payout request id for 7 days: a create is only ever repeated inside this window
  public TimeSpan DedupeWindow { get; init; } = TimeSpan.FromDays(6);

  // a payout lookup by request id covers the last 30 days: "not found" is only proof inside this window
  public TimeSpan LookupWindow { get; init; } = TimeSpan.FromDays(25);

  // attempted refunds that are not in flight are re-read at most this often (late-landing creates)
  public TimeSpan MonitorEvery { get; init; } = TimeSpan.FromMinutes(10);

  // the create must START this long before its lease ends (it is cancelled at that point)
  public TimeSpan DispatchMargin { get; init; } = TimeSpan.FromMinutes(1);

  // after an ambiguous create's lease, wait this much longer before a human may pay by hand
  public TimeSpan SettleAfter { get; init; } = TimeSpan.FromMinutes(5);

  // a payout the gateway once had and now cannot find, for this long: a human looks
  public TimeSpan VanishedAfter { get; init; } = TimeSpan.FromDays(1);
}

public interface IPayNowRefundRepository
{
  Task<Result<PayNowRefund?>> Get(Guid id);

  // self-healing payability: a refund written without PayableAt (an older writer) becomes payable at once, or for a
  // Terminated booking once its KTMB cancellation is confirmed. Returns rows healed.
  Task<Result<int>> HealPayable(DateTime now);

  // Due, payable, not backing off, still inside the de-dup window (or never attempted)
  Task<Result<IReadOnlyList<PayNowRefund>>> ListSendable(DateTime now, DateTime dedupeCutoff, int limit);

  // in `status`, not changed since `before`, least recently changed first
  Task<Result<IReadOnlyList<PayNowRefund>>> ListStale(PayNowRefundStatus status, DateTime before, int limit);

  // to reconcile, not changed since `before`: Due / Failed / RequireManualIntervention / ManualPending / ManuallyPaid /
  // Settled refunds whose current request id was attempted after `since`, every attempted Due refund (however old:
  // it must be parked), and every refund with an earlier generation created after `since`
  Task<Result<IReadOnlyList<PayNowRefund>>> ListAttempted(DateTime before, DateTime since, int limit);

  // Settled / ManuallyPaid, refund email not sent and not claimed by another sender
  Task<Result<IReadOnlyList<PayNowRefund>>> ListEmailDue(DateTime now, int limit);

  // Due -> Sending for ONE worker: guarded on Due + Version + payable + not backing off + inside the de-dup window.
  // Counts the attempt, stamps the generation's first attempt, sets the lease, bumps Version.
  Task<Result<bool>> Claim(Guid id, int version, DateTime now, DateTime leaseUntil, DateTime next, DateTime dedupeCutoff);

  // guarded transition: only from `from` at `version` (bumps Version); false = the row changed meanwhile.
  // nextGeneration mints the next request id (attempts, first attempt and lease start again); payee replaces the
  // snapshot (callers only pass it with a new generation or before the first create).
  Task<Result<bool>> Move(Guid id, PayNowRefundStatus from, int version, PayNowRefundStatus to,
    string? transferId = null, string? failure = null, bool nextGeneration = false, DateTime? nextAttemptAt = null,
    string? manualReference = null, PayNowPayee? payee = null);

  // durable evidence: records a transfer the gateway confirmed for `generation` if none is recorded yet, whatever the
  // row's version (bumps it). Never attaches an id to another generation. true = recorded now.
  Task<Result<bool>> RecordTransfer(Guid id, int generation, string transferId);

  // only for a Settled / ManuallyPaid refund at `version` whose email was not sent and is not held by another sender;
  // `until` is the claim token
  Task<Result<bool>> ClaimEmail(Guid id, int version, DateTime now, DateTime until);

  // only by the holder of the claim `until`
  Task<Result<bool>> MarkEmailSent(Guid id, DateTime at, DateTime until);

  // the email claim `until` is still held, unexpired, and the refund is still paid at `version`
  Task<Result<bool>> EmailClaimHeld(Guid id, int version, DateTime until, DateTime now);

  // a Terminated booking's refund becomes payable once KTMB confirmed the cancellation
  Task<Result<PayNowRefund?>> MakePayable(Guid bookingId, DateTime at);

  Task<Result<IReadOnlyList<PayNowRefund>>> Search(PayNowRefundStatus? status, string? userId, int limit, int skip);
}

public interface IPayNowRefundNotifier
{
  // stillValid is asked right before the mail is handed to the transport; false = not sent (an error)
  Task<Result<Unit>> RefundSent(PayNowRefund refund, Func<Task<bool>>? stillValid = null);
}

public interface IPayNowRefundService
{
  // the worker: send what is due (AutoSend only); resolve, follow and monitor what was sent (always); emails
  Task<int> Sweep(int limit);

  // a payout.transfer.* webhook naming one of our request ids (a POKE: the gateway is read)
  Task<Result<Unit>> OnPayoutEvent(string requestId);

  // admin: send again (an explicit admin action: it is not gated by AutoSend)
  Task<Result<PayNowRefund>> Retry(Guid id);

  // admin: take the refund out of the sender's hands BEFORE paying it from the bank (exclusive)
  Task<Result<PayNowRefund>> ReserveManual(Guid id);

  // admin: the reserved refund was paid outside the gateway
  Task<Result<PayNowRefund>> MarkManuallyPaid(Guid id, string reference);

  // admin: the reserved refund was NOT paid by hand after all (back to a human-held state; Retry may follow)
  Task<Result<PayNowRefund>> ReleaseManual(Guid id);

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
  // escalations a human must clear outside the app: nothing is retried or reserved while one stands
  public static readonly string[] Escalations =
  [
    "earlier_payout_alive", "earlier_payout_unknown", "paid_then_failed", "double_paid", "payout_alive_while_reserved",
    "payout_vanished",
  ];

  private TimeProvider Clock { get; } = timeProvider ?? TimeProvider.System;

  private DateTime Now => this.Clock.GetUtcNow().UtcDateTime;

  public static string Reference => $"{Brand.Name} Refund";

  public async Task<int> Sweep(int limit)
  {
    var n = 0;
    await refunds.HealPayable(this.Now);
    if (settings.AutoSend)
    {
      var due = await refunds.ListSendable(this.Now, this.Now - settings.DedupeWindow, limit);
      if (due.IsSuccess())
        foreach (var r in due.Get())
          if ((await this.Send(r)).IsSuccess())
            n++;
    }
    // whatever AutoSend says: a create whose outcome is unknown, a payout that left, and an attempt that may still
    // land are followed to the end
    var sending = await refunds.ListStale(PayNowRefundStatus.Sending, this.Now - TimeSpan.FromMinutes(1), limit);
    if (sending.IsSuccess())
      foreach (var r in sending.Get())
        if ((await this.Resolve(r, own: false)).IsSuccess())
          n++;
    var open = await refunds.ListStale(PayNowRefundStatus.InFlight, this.Now - TimeSpan.FromMinutes(1), limit);
    if (open.IsSuccess())
      foreach (var r in open.Get())
        if ((await this.Follow(r)).IsSuccess())
          n++;
    var attempted = await refunds.ListAttempted(this.Now - settings.MonitorEvery, this.Now - settings.LookupWindow, limit);
    if (attempted.IsSuccess())
      foreach (var r in attempted.Get())
        await this.Reconcile(r);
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
    if (requestId != r.RequestId)
      return await this.CheckOldGeneration(r, requestId);
    var result = r.Status switch
    {
      PayNowRefundStatus.Sending => await this.Resolve(r, own: false),
      PayNowRefundStatus.InFlight => await this.Follow(r),
      PayNowRefundStatus.Settled => await this.Recheck(r),
      PayNowRefundStatus.Due or PayNowRefundStatus.Failed or PayNowRefundStatus.RequireManualIntervention => await this.Monitor(r),
      PayNowRefundStatus.ManualPending or PayNowRefundStatus.ManuallyPaid => await this.CheckManual(r),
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

  public static string RequestIdOf(Guid id, int generation) =>
    generation == 0 ? $"{PayNowRefund.Prefix}{id:N}" : $"{PayNowRefund.Prefix}{id:N}_{generation}";

  private TimeSpan Backoff(int attempts)
  {
    var factor = Math.Pow(2, Math.Min(attempts, 10));
    var wait = TimeSpan.FromTicks((long)Math.Min(settings.RetryAfter.Ticks * factor, settings.MaxRetryAfter.Ticks));
    return wait < settings.RetryAfter ? settings.RetryAfter : wait;
  }

  private bool PastDedupe(PayNowRefund r) => r.SendingSince is { } since && this.Now - since >= settings.DedupeWindow;

  private static bool Attempted(PayNowRefund r) => r.Attempts > 0 || r.SendingSince != null;

  // Due -> Sending -> create, by the worker that claimed the row, with the row as claimed
  public async Task<Result<PayNowRefund>> Send(PayNowRefund r)
  {
    if (r.Status != PayNowRefundStatus.Due || r.PayableAt == null || r.PayableAt > this.Now)
      return r;
    if (string.IsNullOrEmpty(r.PayeePhone))
      return await this.Park(r, "no_payee");
    // never re-POST a request id the gateway may no longer de-duplicate
    if (this.PastDedupe(r))
      return await this.Park(r, "outcome_unknown");
    // a later generation is only ever sent while every earlier one reads failed at the gateway
    if (r.Generation > 0)
    {
      var earlier = await this.EarlierGenerationsDead(r);
      if (earlier.IsFailure())
      {
        if (earlier.FailureOrDefault() is BookingSubmitException { Code: "outcome_unknown" })
          await this.Escalate(r.Id, "earlier_payout_unknown");
        return earlier.FailureOrDefault()!;
      }
    }
    var now = this.Now;
    var lease = now + settings.Lease;
    var claimed = await refunds.Claim(r.Id, r.Version, now, lease, now + this.Backoff(r.Attempts), now - settings.DedupeWindow);
    if (claimed.IsFailure())
      return claimed.FailureOrDefault()!;
    if (!claimed.Get())
      return r;
    var sending = r with
    {
      Status = PayNowRefundStatus.Sending,
      Version = r.Version + 1,
      Attempts = r.Attempts + 1,
      SendingSince = r.SendingSince ?? now,
      SendingUntil = lease,
    };
    // still ours, right before the dispatch
    var mine = await refunds.Get(r.Id);
    if (mine.IsFailure() || mine.Get() is not { Status: PayNowRefundStatus.Sending } held || held.Version != sending.Version)
      return await this.Reread(r.Id);
    // the lease bounds the POST: the gateway never starts it (token wait included) past NotAfter, and cancels it there
    var created = await gateway.CreatePayout(
      new PayoutRequest
      {
        RequestId = sending.RequestId,
        Amount = sending.Amount,
        PayNowNumber = sending.PayeePhone,
        LegalName = sending.PayeeLegalName,
        Reference = Reference,
        NotAfter = lease - settings.DispatchMargin,
        // asked again after the gateway login, right before the HTTP dispatch
        StillOwned = async () =>
          (await refunds.Get(r.Id)).SuccessOrDefault() is { Status: PayNowRefundStatus.Sending } x && x.Version == sending.Version,
      }
    );
    if (created.IsSuccess())
    {
      logger.LogInformation("PayNow refund {RefundId} sent to the gateway", r.Id);
      var moved = await refunds.Move(r.Id, PayNowRefundStatus.Sending, sending.Version, PayNowRefundStatus.InFlight,
        transferId: created.Get().Id);
      if (moved.IsFailure())
        return moved.FailureOrDefault()!;
      if (!moved.Get())
        logger.LogWarning("PayNow refund {RefundId}: the row moved while its create ran; the sweep reconciles it", r.Id);
      return await this.Reread(r.Id);
    }
    // the create failed or timed out: did it land? Only a READ by our request id decides
    logger.LogWarning("PayNow refund {RefundId}: payout create failed ({Type}); reading the gateway", r.Id,
      created.FailureOrDefault()?.GetType().Name);
    return await this.Resolve(sending, own: true);
  }

  // Sending: the outcome of the create is unknown until the gateway is read. Only the claiming worker (own) may
  // decide before its lease is over.
  public async Task<Result<PayNowRefund>> Resolve(PayNowRefund r, bool own)
  {
    if (r.Status != PayNowRefundStatus.Sending)
      return r;
    if (!own && r.SendingUntil is { } until && this.Now < until)
      return r;
    var status = await this.Read(r.RequestId, r.TransferId);
    if (status.IsFailure())
    {
      await this.Touch(r);
      return status.FailureOrDefault()!;
    }
    // not found = never landed. Inside the de-dup window the SAME request id may be POSTed again (by a later claim);
    // past it, a late duplicate could not be told apart: a human decides
    return status.Get().Outcome switch
    {
      PayoutOutcome.Settled or PayoutOutcome.InFlight => await this.Found(r, status.Get()),
      PayoutOutcome.Failed => await this.To(r, PayNowRefundStatus.Failed, failure: "payout_failed", log: LogLevel.Error,
        transferId: status.Get().ConfirmationNumber),
      _ when this.PastDedupe(r) => await this.Park(r, "outcome_unknown"),
      _ => await this.To(r, PayNowRefundStatus.Due),
    };
  }

  // the gateway has our current payout: record it on EXACTLY this row version, then settle if it is paid
  private async Task<Result<PayNowRefund>> Found(PayNowRefund r, PayoutStatus status)
  {
    var moved = await refunds.Move(r.Id, r.Status, r.Version, PayNowRefundStatus.InFlight,
      transferId: status.ConfirmationNumber);
    if (moved.IsFailure())
      return moved.FailureOrDefault()!;
    if (!moved.Get())
    {
      var kept = await this.Remember(r, status.ConfirmationNumber);
      return kept.IsFailure() ? kept.FailureOrDefault()! : await this.Reread(r.Id);
    }
    var inFlight = r with
    {
      Status = PayNowRefundStatus.InFlight,
      Version = r.Version + 1,
      TransferId = status.ConfirmationNumber ?? r.TransferId,
    };
    return status.Outcome == PayoutOutcome.Settled ? await this.Settle(inFlight) : await this.Reread(r.Id);
  }

  // InFlight: read the gateway, and settle / fail / keep waiting
  public async Task<Result<PayNowRefund>> Follow(PayNowRefund r)
  {
    if (r.Status != PayNowRefundStatus.InFlight)
      return r;
    if (r.Generation > 0)
    {
      await this.CheckOldGenerations(r);
      var again = await this.Reread(r.Id);
      if (again.IsFailure() || again.Get().Status != PayNowRefundStatus.InFlight || again.Get().Version != r.Version)
        return again;
    }
    var status = await this.Read(r.RequestId, r.TransferId);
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
        return await this.To(r, PayNowRefundStatus.Failed, failure: "payout_failed", log: LogLevel.Error,
          transferId: status.Get().ConfirmationNumber);
      case PayoutOutcome.NotFound when r.SendingSince is { } since && this.Now - since >= settings.VanishedAfter:
        return await this.Park(r, "payout_vanished");
      default:
        await this.Touch(r);
        return r;
    }
  }

  // the sweep's reconciliation of one refund: its earlier generations, then its current request id
  private async Task Reconcile(PayNowRefund r)
  {
    if (r.Generation > 0)
    {
      await this.CheckOldGenerations(r);
      var now = await this.Reread(r.Id);
      if (now.IsFailure())
        return;
      r = now.Get();
    }
    _ = r.Status switch
    {
      PayNowRefundStatus.ManualPending or PayNowRefundStatus.ManuallyPaid => await this.CheckManual(r),
      PayNowRefundStatus.Settled => await this.Recheck(r),
      _ => await this.Monitor(r),
    };
  }

  // An attempted refund believed NOT sent (Due / Failed / parked): a create may have landed late, or a failed payout
  // may have been retried by the gateway. Positive evidence for the current request id is recorded; an escalated row
  // is only re-checked, never moved.
  private async Task<Result<PayNowRefund>> Monitor(PayNowRefund r)
  {
    if (r.Status is not (PayNowRefundStatus.Due or PayNowRefundStatus.Failed or PayNowRefundStatus.RequireManualIntervention))
      return r;
    if (!Attempted(r))
    {
      await this.Touch(r);
      return r;
    }
    // a Due refund attempted so long ago that the lookup cannot answer: never POSTed again, a human decides
    if (r.Status == PayNowRefundStatus.Due && r.SendingSince is { } first && this.Now - first >= settings.LookupWindow)
      return await this.Park(r, "outcome_unknown");
    var status = await this.Read(r.RequestId, r.TransferId);
    if (status.IsFailure())
    {
      await this.Touch(r);
      return status.FailureOrDefault()!;
    }
    if (status.Get().Outcome is not (PayoutOutcome.Settled or PayoutOutcome.InFlight))
    {
      // a Due row that can no longer be sent (past the de-dup window): a human decides, nothing is POSTed
      if (r.Status == PayNowRefundStatus.Due && this.PastDedupe(r))
        return await this.To(r, PayNowRefundStatus.RequireManualIntervention, failure: "outcome_unknown",
          log: LogLevel.Error, transferId: status.Get().ConfirmationNumber);
      // a failed transfer's id is kept: once Airwallex confirmed a payout, its later absence proves nothing
      var kept = await this.Observe(r, status.Get().ConfirmationNumber);
      return kept.IsFailure() ? kept.FailureOrDefault()! : r;
    }
    logger.LogWarning("PayNow refund {RefundId}: a payout believed not sent is alive at the gateway", r.Id);
    if (r.FailureReason is { } reason && Escalations.Contains(reason))
    {
      await this.Touch(r);
      return r;
    }
    return await this.Found(r, status.Get());
  }

  // a Settled refund the gateway later reports failed / returned: never re-sent automatically
  private async Task<Result<PayNowRefund>> Recheck(PayNowRefund r)
  {
    if (r.Status != PayNowRefundStatus.Settled)
      return r;
    var status = await this.Read(r.RequestId, r.TransferId);
    if (status.IsFailure())
    {
      await this.Touch(r);
      return status.FailureOrDefault()!;
    }
    if (status.Get().Outcome != PayoutOutcome.Failed)
    {
      var kept = await this.Observe(r, status.Get().ConfirmationNumber);
      return kept.IsFailure() ? kept.FailureOrDefault()! : r;
    }
    return await this.Escalate(r.Id, "paid_then_failed");
  }

  // a payout of ours alive while the refund is reserved / paid by hand (a create that landed late): two payments may
  // exist
  private async Task<Result<PayNowRefund>> CheckManual(PayNowRefund r)
  {
    if (!Attempted(r) && r.Generation == 0)
      return r;
    var status = await this.Read(r.RequestId, r.TransferId);
    if (status.IsFailure())
    {
      await this.Touch(r);
      return status.FailureOrDefault()!;
    }
    if (status.Get().Outcome is not (PayoutOutcome.Settled or PayoutOutcome.InFlight))
    {
      var kept = await this.Observe(r, status.Get().ConfirmationNumber);
      return kept.IsFailure() ? kept.FailureOrDefault()! : r;
    }
    return await this.Escalate(r.Id, r.Status == PayNowRefundStatus.ManuallyPaid ? "double_paid" : "payout_alive_while_reserved");
  }

  // every earlier generation, each read on its own (one failed read never hides the others)
  private async Task CheckOldGenerations(PayNowRefund r)
  {
    for (var g = 0; g < r.Generation; g++)
      await this.CheckOldGeneration(r, RequestIdOf(r.Id, g));
  }

  private async Task<Result<Unit>> CheckOldGeneration(PayNowRefund r, string oldRequestId)
  {
    var status = await this.Read(oldRequestId, null);
    if (status.IsFailure())
      return status.FailureOrDefault()!;
    if (status.Get().Outcome is not (PayoutOutcome.Settled or PayoutOutcome.InFlight))
      return new Unit();
    var moved = await this.Escalate(r.Id,
      r.Status is PayNowRefundStatus.Settled or PayNowRefundStatus.ManuallyPaid ? "double_paid" : "earlier_payout_alive");
    return moved.IsFailure() ? moved.FailureOrDefault()! : new Unit();
  }

  // a human must look: moves the refund to RequireManualIntervention with the reason, against whatever state it is in
  // NOW (re-read on a lost race); fails if it could not be recorded, so a webhook is redelivered and a sweep retries
  private async Task<Result<PayNowRefund>> Escalate(Guid id, string reason)
  {
    for (var i = 0; i < 5; i++)
    {
      var read = await this.Reread(id);
      if (read.IsFailure())
        return read;
      var r = read.Get();
      if (r.FailureReason is { } had && Escalations.Contains(had))
        return r;
      logger.LogError("PayNow refund {RefundId}: {From} -> RequireManualIntervention ({Reason})", id, r.Status, reason);
      var moved = await refunds.Move(r.Id, r.Status, r.Version, PayNowRefundStatus.RequireManualIntervention, failure: reason);
      if (moved.IsFailure())
        return moved.FailureOrDefault()!;
      if (moved.Get())
        return await this.Reread(id);
    }
    return new InvalidOperationException("Could not record a PayNow refund escalation: the row kept changing");
  }

  // reads one request id; any answer but "not found" must name exactly that request id (fail closed)
  private async Task<Result<PayoutStatus>> Read(string requestId, string? transferId)
  {
    var status = await gateway.GetPayoutStatus(requestId, transferId);
    if (status.IsFailure())
      return status;
    if (status.Get().Outcome != PayoutOutcome.NotFound && status.Get().RequestId != requestId)
    {
      logger.LogError("PayNow refund payout lookup answered with another (or an unnamed) transfer");
      return new InvalidOperationException("The gateway answered a payout lookup with another transfer");
    }
    return status;
  }

  private async Task<Result<PayNowRefund>> Settle(PayNowRefund r)
  {
    var moved = await refunds.Move(r.Id, PayNowRefundStatus.InFlight, r.Version, PayNowRefundStatus.Settled);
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

  private async Task<Result<PayNowRefund>> Park(PayNowRefund r, string reason) =>
    await this.To(r, PayNowRefundStatus.RequireManualIntervention, failure: reason, log: LogLevel.Error);

  // transferId: a transfer the gateway confirmed (failed ones included) is always recorded
  private async Task<Result<PayNowRefund>> To(PayNowRefund r, PayNowRefundStatus to, string? failure = null,
    LogLevel log = LogLevel.Information, string? transferId = null)
  {
    logger.Log(log, "PayNow refund {RefundId}: {From} -> {To} ({Reason})", r.Id, r.Status, to, failure ?? "-");
    var moved = await refunds.Move(r.Id, r.Status, r.Version, to, failure: failure, transferId: transferId);
    if (moved.IsFailure())
      return moved.FailureOrDefault()!;
    // the move may have lost its version fence: the evidence is recorded regardless
    var kept = await this.Remember(r, transferId);
    return kept.IsFailure() ? kept.FailureOrDefault()! : await this.Reread(r.Id);
  }

  // records a confirmed transfer for r's generation if none is recorded (not version-fenced: evidence is never lost)
  private async Task<Result<bool>> Remember(PayNowRefund r, string? transferId) =>
    transferId == null || r.TransferId != null ? false : await refunds.RecordTransfer(r.Id, r.Generation, transferId);

  // a read that answered: keep its transfer (that also rotates the row), else just rotate the row
  private async Task<Result<Unit>> Observe(PayNowRefund r, string? transferId)
  {
    var kept = await this.Remember(r, transferId);
    if (kept.IsFailure())
      return kept.FailureOrDefault()!;
    if (!kept.Get())
      await this.Touch(r);
    return new Unit();
  }

  // a read that failed / found nothing new: the row goes to the back of its queue (one broken refund never starves
  // the others)
  private async Task Touch(PayNowRefund r) => await refunds.Move(r.Id, r.Status, r.Version, r.Status);

  // every EARLIER generation must read failed at the gateway before a new id is minted or a bank payment made
  private async Task<Result<Unit>> EarlierGenerationsDead(PayNowRefund r)
  {
    for (var g = 0; g < r.Generation; g++)
    {
      var id = RequestIdOf(r.Id, g);
      var status = await this.Read(id, null);
      if (status.IsFailure())
        return status.FailureOrDefault()!;
      if (status.Get().Outcome is PayoutOutcome.Settled or PayoutOutcome.InFlight)
      {
        await this.Escalate(r.Id, "earlier_payout_alive");
        return new BookingSubmitException(409, "payout_alive", "An earlier payout for this refund is alive or paid: check Airwallex");
      }
      if (status.Get().Outcome == PayoutOutcome.NotFound)
        return new BookingSubmitException(409, "outcome_unknown",
          "An earlier payout for this refund cannot be found any more: check Airwallex before paying again");
    }
    return new Unit();
  }

  private Result<Unit> Actionable(PayNowRefund r, string action)
  {
    if (r.FailureReason is { } reason && Escalations.Contains(reason))
      return new BookingSubmitException(409, "refund_escalated",
        $"This refund needs a human ({reason}): resolve it in Airwallex first; it cannot be {action} here");
    if (r.PayableAt == null)
      return new BookingSubmitException(409, "refund_not_payable",
        "This refund is payable only once KTMB confirmed the ticket's cancellation");
    return new Unit();
  }

  public async Task<Result<PayNowRefund>> Retry(Guid id)
  {
    await refunds.HealPayable(this.Now);
    var read = await this.Reread(id);
    if (read.IsFailure())
      return read;
    var r = read.Get();
    if (r.Status is not (PayNowRefundStatus.Due or PayNowRefundStatus.Failed or PayNowRefundStatus.RequireManualIntervention))
      return new BookingSubmitException(409, "refund_not_retryable",
        "Only a due, failed or parked PayNow refund can be retried (a reserved one: mark it paid or release it first)");
    var ok = this.Actionable(r, "retried");
    if (ok.IsFailure())
      return ok.FailureOrDefault()!;
    var earlier = await this.EarlierGenerationsDead(r);
    if (earlier.IsFailure())
      return earlier.FailureOrDefault()!;
    var profile = await payees.Get(r.UserId);
    if (profile.IsFailure())
      return profile.FailureOrDefault()!;
    var current = profile.Get();

    Result<bool> moved;
    if (!Attempted(r))
      // nothing was ever POSTed for this request id: the customer's CURRENT PayNow details may replace the snapshot
      moved = await refunds.Move(r.Id, r.Status, r.Version, PayNowRefundStatus.Due, nextAttemptAt: this.Now, payee: current);
    else
    {
      if (r.SendingUntil is { } until && this.Now < until)
        return new BookingSubmitException(409, "refund_busy", "A payout create for this refund may still be running: try again in a few minutes");
      var status = await this.Read(r.RequestId, r.TransferId);
      if (status.IsFailure())
        return status.FailureOrDefault()!;
      switch (status.Get().Outcome)
      {
        case PayoutOutcome.Settled:
        case PayoutOutcome.InFlight:
          return await this.Found(r, status.Get());
        case PayoutOutcome.Failed:
          // the gateway failed it: the next request id, to the customer's current details
          moved = await refunds.Move(r.Id, r.Status, r.Version, PayNowRefundStatus.Due, nextGeneration: true,
            nextAttemptAt: this.Now, payee: current);
          break;
        default:
          if (this.PastDedupe(r))
            return new BookingSubmitException(409, "outcome_unknown",
              "The first payout attempt is too old to repeat safely: check it in Airwallex before paying by hand");
          // never landed, inside the de-dup window: the SAME request id (and payee) again
          moved = await refunds.Move(r.Id, r.Status, r.Version, PayNowRefundStatus.Due, nextAttemptAt: this.Now);
          break;
      }
    }
    if (moved.IsFailure())
      return moved.FailureOrDefault()!;
    if (!moved.Get())
      return new BookingSubmitException(409, "refund_moved", "The refund moved meanwhile: reload it");
    var now = await this.Reread(id);
    return now.IsFailure() ? now : await this.Send(now.Get());
  }

  public async Task<Result<PayNowRefund>> ReserveManual(Guid id)
  {
    await refunds.HealPayable(this.Now);
    var read = await this.Reread(id);
    if (read.IsFailure())
      return read;
    var r = read.Get();
    if (r.Status is not (PayNowRefundStatus.Due or PayNowRefundStatus.Failed or PayNowRefundStatus.RequireManualIntervention))
      return new BookingSubmitException(409, "refund_not_open",
        "Only a due, failed or parked PayNow refund can be reserved to pay by hand");
    var ok = this.Actionable(r, "paid by hand");
    if (ok.IsFailure())
      return ok.FailureOrDefault()!;
    var earlier = await this.EarlierGenerationsDead(r);
    if (earlier.IsFailure())
      return earlier.FailureOrDefault()!;
    string? seen = null;
    if (Attempted(r))
    {
      // a bank payment waits past the last create's lease AND a settle margin (a create cancelled at its deadline
      // may still have reached the gateway)
      if (r.SendingUntil is { } until && this.Now < until + settings.SettleAfter)
        return new BookingSubmitException(409, "refund_busy", "A payout create for this refund may still be running: try again in a few minutes");
      // the current payout must be authoritatively dead, or provably never made
      var status = await this.Read(r.RequestId, r.TransferId);
      if (status.IsFailure())
        return status.FailureOrDefault()!;
      seen = status.Get().ConfirmationNumber;
      if (status.Get().Outcome is PayoutOutcome.InFlight or PayoutOutcome.Settled)
      {
        // the evidence is kept before refusing
        var kept = await this.Remember(r, seen);
        if (kept.IsFailure())
          return kept.FailureOrDefault()!;
        return new BookingSubmitException(409, "payout_alive",
          "A payout for this refund exists at the gateway: follow it (retry) instead of paying by hand");
      }
      // Airwallex once confirmed this transfer: its absence now proves nothing
      if (status.Get().Outcome == PayoutOutcome.NotFound && r.TransferId != null)
        return new BookingSubmitException(409, "outcome_unknown",
          "Airwallex once had this payout and cannot find it now: check it in Airwallex before paying by hand");
      if (status.Get().Outcome == PayoutOutcome.NotFound && r.SendingSince is { } since
        && this.Now - since >= settings.LookupWindow)
        return new BookingSubmitException(409, "outcome_unknown",
          "The payout attempt is too old for the gateway lookup: check it in Airwallex first");
    }
    // a failed transfer seen on the way is recorded first (durably), then the reservation is taken on the row as it
    // is now, as long as it did not move on
    var recorded = await this.Remember(r, seen);
    if (recorded.IsFailure())
      return recorded.FailureOrDefault()!;
    if (recorded.Get())
    {
      var again = await this.Reread(id);
      if (again.IsFailure())
        return again;
      if (again.Get().Status != r.Status || again.Get().Generation != r.Generation)
        return new BookingSubmitException(409, "refund_moved", "The refund moved meanwhile: reload it");
      r = again.Get();
    }
    // fenced: the sender only ever claims Due at the version it read, so it can never claim this reserved row
    var moved = await refunds.Move(r.Id, r.Status, r.Version, PayNowRefundStatus.ManualPending, transferId: seen);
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
    var moved = await refunds.Move(r.Id, PayNowRefundStatus.ManualPending, r.Version, PayNowRefundStatus.ManuallyPaid,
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

  public async Task<Result<PayNowRefund>> ReleaseManual(Guid id)
  {
    var read = await this.Reread(id);
    if (read.IsFailure())
      return read;
    var r = read.Get();
    if (r.Status != PayNowRefundStatus.ManualPending)
      return new BookingSubmitException(409, "refund_not_reserved", "Only a reserved refund can be released");
    var moved = await refunds.Move(r.Id, PayNowRefundStatus.ManualPending, r.Version,
      PayNowRefundStatus.RequireManualIntervention, failure: "manual_released");
    if (moved.IsFailure())
      return moved.FailureOrDefault()!;
    if (!moved.Get())
      return new BookingSubmitException(409, "refund_moved", "The refund moved meanwhile: reload it");
    return await this.Reread(id);
  }

  public Task<Result<IReadOnlyList<PayNowRefund>>> Search(PayNowRefundStatus? status, string? userId, int limit, int skip) =>
    refunds.Search(status, userId, limit, skip);

  // At-least-once: one sender per email (a 5-minute claim, only while the refund is Settled / ManuallyPaid). A crash
  // after the mail server accepted it but before it is marked can send it once more after the claim runs out (the
  // transport has no idempotency key). A customer without a verified address is skipped by the mail policy: that
  // counts as done (nothing is ever sent to an unverified address, now or later).
  private async Task Email(PayNowRefund r)
  {
    if (r.EmailSentAt != null || r.Status is not (PayNowRefundStatus.Settled or PayNowRefundStatus.ManuallyPaid))
      return;
    try
    {
      // the claim is bound to the paid version the email describes; the claim time is its token
      var until = this.Now + TimeSpan.FromMinutes(5);
      var claimed = await refunds.ClaimEmail(r.Id, r.Version, this.Now, until);
      if (claimed.IsFailure() || !claimed.Get())
        return;
      var sent = await notifier.RefundSent(r, async () =>
        (await refunds.EmailClaimHeld(r.Id, r.Version, until, this.Now)).SuccessOrDefault());
      if (sent.IsSuccess())
        await refunds.MarkEmailSent(r.Id, this.Now, until);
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
