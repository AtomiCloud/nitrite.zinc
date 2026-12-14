using CSharp_Result;
using Domain.Exceptions;

namespace Domain.Withdrawal;

// Manual settlement money-safety: before an admin requeues or hand-completes
// a parked withdrawal, prove at the gateway that no money of that withdrawal
// is still moving. Extracted from the withdrawal workflow so each guard can
// be exercised on its own; the workflow decides WHEN to ask, these decide
// whether it is safe.
public interface IManualSettlementGuard
{
  // Requeueing a card-refund withdrawal. Read-only — returns the non-settled
  // fragments to release (mark Failed) so they stop claiming the pool.
  Task<Result<List<WithdrawalRefundFragment>>> VetCardRequeue(Withdrawal w);

  // Manually completing a parked card-refund withdrawal. Read-only — returns
  // the open (Created) fragments to release.
  Task<Result<List<WithdrawalRefundFragment>>> VetCardComplete(Withdrawal w);

  // Manually completing a parked PayNow withdrawal: the current attempt's
  // transfer must be provably not moving money.
  Task<Result<int>> VetPayNowComplete(Withdrawal w);

  // Inside the Complete transaction: mark the fragments VetCardComplete
  // proved dead as Failed (see the implementation for the stale-read rule).
  Task<Result<int>> ReleaseVetted(Withdrawal w, List<WithdrawalRefundFragment>? vetted);
}

public class ManualSettlementGuard(
  IWithdrawalRefundRepository refundRepo,
  IRefundablePoolReader refundablePool,
  IPayoutGateway payoutGateway,
  IWithdrawalStateGuard stateGuard
) : IManualSettlementGuard
{
  // Money safety for requeueing a card-refund withdrawal. The next approve
  // re-plans the FULL net from scratch, so requeue is only safe when provably
  // no money of this withdrawal has reached (or is on its way to) the user's
  // card. Read-only — it decides, and returns the non-settled fragments to
  // release (mark Failed) so they stop claiming the pool. Refused when:
  //   - the gateway cannot be asked (never guess on money);
  //   - a fragment is Settled in zinc: money partially reached the card, but
  //     the reserve was never collected (that only happens when ALL settle) —
  //     partial-settlement bookkeeping is a human decision;
  //   - a fragment is live at the gateway (a non-failed refund carries its
  //     refund id or request id): its money is moving, a re-plan pays twice;
  //   - a fragment holds a refund id the gateway does not list at all: zinc
  //     cannot prove it dead;
  //   - one of the withdrawal's cards carries a non-failed refund that is NOT
  //     a zinc fragment and was created after the withdrawal: almost
  //     certainly an admin paying this withdrawal out by hand on the
  //     dashboard, and a re-plan would take the full net again from the
  //     user's OTHER cards.
  public async Task<Result<List<WithdrawalRefundFragment>>> VetCardRequeue(Withdrawal w)
  {
    var id = w.Principal.Id;
    var status = w.Principal.Status.Status;
    Result<List<WithdrawalRefundFragment>> Refuse(string message) =>
      new InvalidWithdrawalOperationException(message, status, WithdrawalOperations.Requeue);

    var fragmentsR = await refundRepo.ListByWithdrawal(id);
    if (fragmentsR.IsFailure())
      return fragmentsR.FailureOrDefault();
    var fragments = fragmentsR.SuccessOrDefault();
    if (fragments.Any(f => f.Status == RefundFragmentStatus.Settled))
      return Refuse(
        "This card-refund withdrawal has settled refund fragments — money has partially reached the user's card, so it cannot be requeued for another automated attempt; resolve it manually"
      );

    var pending = fragments.Where(f => f.Status != RefundFragmentStatus.Failed).ToList();
    var intents = fragments
      .Select(f => f.PaymentIntentId)
      .Distinct(StringComparer.Ordinal)
      .ToList();
    var gatewayR = await refundablePool.GatewayRefundsByIntent(intents);
    if (gatewayR.IsFailure())
      return gatewayR.FailureOrDefault();
    var gateway = gatewayR.SuccessOrDefault().Values.SelectMany(x => x).ToList();

    foreach (var f in pending)
    {
      var atGateway = gateway
        .Where(r =>
          (f.AirwallexRefundId != null && r.Id == f.AirwallexRefundId) || r.RequestId == f.RequestId
        )
        .ToList();
      if (atGateway.Any(r => r.Outcome != PayoutOutcome.Failed))
        return Refuse(
          $"Refund fragment '{f.RequestId}' (SGD {f.Amount:0.00} to payment intent '{f.PaymentIntentId}') exists at Airwallex and has not failed — requeueing would refund it a second time; resolve it manually"
        );
      if (f.AirwallexRefundId != null && atGateway.Count == 0)
        return Refuse(
          $"Refund fragment '{f.RequestId}' holds Airwallex refund '{f.AirwallexRefundId}', which Airwallex does not list — zinc cannot prove it dead; resolve it manually"
        );
    }

    // gateway refunds on these cards that no zinc fragment (of ANY
    // withdrawal) accounts for, by refund id or request id
    var live = gateway.Where(r => r.Outcome != PayoutOutcome.Failed).ToList();
    var knownR = await refundRepo.ListByAirwallexRefundIds(live.Select(r => r.Id));
    if (knownR.IsFailure())
      return knownR.FailureOrDefault();
    var knownIds = knownR
      .SuccessOrDefault()
      .Select(f => f.AirwallexRefundId!)
      .ToHashSet(StringComparer.Ordinal);
    foreach (var r in live.Where(r => !knownIds.Contains(r.Id)))
    {
      if (r.RequestId != null)
      {
        var byRequestR = await refundRepo.GetByRequestId(r.RequestId);
        if (byRequestR.IsFailure())
          return byRequestR.FailureOrDefault();
        if (byRequestR.SuccessOrDefault() != null)
          continue;
      }
      // a refund with no creation time cannot be placed before the
      // withdrawal, so it is treated as after it
      if (r.CreatedAt == null || r.CreatedAt >= w.Principal.CreatedAt)
        return Refuse(
          $"Payment intent '{r.PaymentIntentId}' carries Airwallex refund '{r.Id}' (SGD {r.Amount:0.00}) that zinc did not issue, created after this withdrawal — it was most likely paid out by hand on the dashboard, and requeueing would pay it again from the user's other cards; resolve it manually"
        );
    }

    return pending;
  }

  // Money safety for manually completing a parked card-refund withdrawal.
  // The admin attests the full net reached the user by hand; zinc must not
  // let a refund of this withdrawal still be moving at the gateway, or the
  // user is paid twice. Read-only — returns the open (Created) fragments to
  // release. Settled fragments stay Settled: that money genuinely went back
  // to the card and is part of what the admin attests to. Refused when:
  //   - the gateway cannot be asked (never guess on money);
  //   - an open fragment is live at the gateway (a non-failed refund carries
  //     its refund id or request id): its money is moving;
  //   - an open fragment holds a refund id the gateway does not list at all:
  //     zinc cannot prove it dead.
  // Unlike VetCardRequeue, a hand refund on the dashboard is no reason to
  // refuse — it is usually exactly how the admin paid this withdrawal out.
  public async Task<Result<List<WithdrawalRefundFragment>>> VetCardComplete(
    Withdrawal w
  )
  {
    var status = w.Principal.Status.Status;
    Result<List<WithdrawalRefundFragment>> Refuse(string message) =>
      new InvalidWithdrawalOperationException(message, status, WithdrawalOperations.Complete);

    var fragmentsR = await refundRepo.ListByWithdrawal(w.Principal.Id);
    if (fragmentsR.IsFailure())
      return fragmentsR.FailureOrDefault();
    var open = fragmentsR
      .SuccessOrDefault()
      .Where(f => f.Status == RefundFragmentStatus.Created)
      .ToList();
    if (open.Count == 0)
      return open;

    var intents = open.Select(f => f.PaymentIntentId).Distinct(StringComparer.Ordinal).ToList();
    var gatewayR = await refundablePool.GatewayRefundsByIntent(intents);
    if (gatewayR.IsFailure())
      return gatewayR.FailureOrDefault();
    var gateway = gatewayR.SuccessOrDefault().Values.SelectMany(x => x).ToList();

    foreach (var f in open)
    {
      var atGateway = gateway
        .Where(r =>
          (f.AirwallexRefundId != null && r.Id == f.AirwallexRefundId) || r.RequestId == f.RequestId
        )
        .ToList();
      if (atGateway.Any(r => r.Outcome != PayoutOutcome.Failed))
        return Refuse(
          $"Refund fragment '{f.RequestId}' (SGD {f.Amount:0.00} to payment intent '{f.PaymentIntentId}') exists at Airwallex and has not failed — its money may still be moving, so completing by hand could pay the user twice; wait for it to settle or fail"
        );
      if (f.AirwallexRefundId != null && atGateway.Count == 0)
        return Refuse(
          $"Refund fragment '{f.RequestId}' holds Airwallex refund '{f.AirwallexRefundId}', which Airwallex does not list — zinc cannot prove it dead; resolve it on the Airwallex dashboard first"
        );
    }
    return open;
  }

  // Money safety for manually completing a parked PayNow withdrawal: the
  // current attempt's transfer must be provably not moving money. Settled
  // means it already paid — that is Force complete, not a second payout by
  // hand; in flight means it still may. Refused too when the gateway cannot
  // be asked. NotFound / Failed are dead, so the admin's own payout is the
  // only one.
  public async Task<Result<int>> VetPayNowComplete(Withdrawal w)
  {
    var payout = w.Principal.Payout;
    if (payout == null)
      return 0;
    var lookup = await payoutGateway.GetPayoutStatus(
      $"{w.Principal.Id}-{payout.Attempt}",
      payout.ConfirmationNumber
    );
    if (lookup.IsFailure())
      return new InvalidWithdrawalOperationException(
        "Could not read this withdrawal's PayNow transfer from Airwallex, so zinc cannot prove it is not moving money — try again later",
        w.Principal.Status.Status,
        WithdrawalOperations.Complete
      );
    var outcome = lookup.SuccessOrDefault().Outcome;
    if (outcome is PayoutOutcome.Failed or PayoutOutcome.NotFound)
      return 0;
    return new InvalidWithdrawalOperationException(
      outcome == PayoutOutcome.Settled
        ? "Airwallex reports this withdrawal's PayNow transfer as settled — the user was already paid; use Force complete instead"
        : "This withdrawal's PayNow transfer is still in flight at Airwallex — completing by hand could pay the user twice; wait for it to settle or fail",
      w.Principal.Status.Status,
      WithdrawalOperations.Complete
    );
  }

  // Inside the Complete transaction: mark the fragments VetCardComplete
  // proved dead as Failed. The guard ran outside the transaction, so the
  // fresh read must still be the parked card withdrawal it vetted, with no
  // open fragment the guard did not see — otherwise refuse and let the admin
  // retry against the new state.
  public async Task<Result<int>> ReleaseVetted(
    Withdrawal w,
    List<WithdrawalRefundFragment>? vetted
  )
  {
    var parked = stateGuard.IsParkedCardRefund(w);
    if (!parked && vetted == null)
      return 0;
    Result<int> Changed() =>
      new InvalidWithdrawalOperationException(
        "The withdrawal changed while it was being completed — reload it and try again",
        w.Principal.Status.Status,
        WithdrawalOperations.Complete
      );
    if (!parked || vetted == null)
      return Changed();

    var fragmentsR = await refundRepo.ListByWithdrawal(w.Principal.Id);
    if (fragmentsR.IsFailure())
      return fragmentsR.FailureOrDefault();
    var vettedIds = vetted.Select(f => f.Id).ToHashSet();
    var open = fragmentsR
      .SuccessOrDefault()
      .Where(f => f.Status == RefundFragmentStatus.Created)
      .ToList();
    if (open.Any(f => !vettedIds.Contains(f.Id)))
      return Changed();

    foreach (var fragment in open)
    {
      var failed = await refundRepo.Update(
        fragment.Id,
        RefundFragmentStatus.Failed,
        null,
        null,
        null
      );
      if (failed.IsFailure())
        return failed.FailureOrDefault();
    }
    return open.Count;
  }
}
