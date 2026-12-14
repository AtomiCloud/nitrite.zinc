using CSharp_Result;
using Domain.Transaction;

namespace Domain.Withdrawal;

// What a reconciliation sweep concluded about a Processing withdrawal.
public enum ReconcileVerdict
{
  // nothing conclusive (still in flight, not found, lookup failed): the
  // caller counts the sweep
  Inconclusive = 0,

  // every pending card-refund fragment was confirmed alive and on its way
  // within MaxCardRefundInFlight: a known, healthy state, not a strike
  HealthyWait = 1,

  // the PayNow transfer settled at the gateway
  PayoutSettled = 2,

  // the PayNow transfer terminally failed at the gateway
  PayoutFailed = 3,

  // one or more card-refund fragments settled or terminally failed
  RefundsDecided = 4,
}

// A card-refund fragment the gateway reports settled.
public record SettledFragment
{
  public required string RequestId { get; init; }

  public required string AirwallexRefundId { get; init; }

  public required string? AcquirerReferenceNumber { get; init; }
}

// A card-refund fragment the gateway reports terminally failed.
public record FailedFragment
{
  public required string RequestId { get; init; }

  public required string AirwallexRefundId { get; init; }
}

// The gateway's evidence for one sweep. The sweep itself never writes a
// withdrawal transition: the workflow applies the verdict through the same
// guarded transitions the webhooks use.
public record ReconcileFinding
{
  public required ReconcileVerdict Verdict { get; init; }

  // PayoutSettled: the gateway's confirmation number
  public string? ConfirmationNumber { get; init; }

  // RefundsDecided: the settled fragments, oldest request id first
  public IReadOnlyList<SettledFragment> Settled { get; init; } = [];

  // RefundsDecided: the first terminally failed fragment, if any — parking is
  // terminal for the sweep, so no later fragment was looked up
  public FailedFragment? Failed { get; init; }
}

// Reconciliation of a Processing withdrawal against the gateway: asks what
// actually happened to its payout (the PayNow transfer, or each undecided
// refund fragment of a card withdrawal) and keeps the strike counter. Never
// moves money itself. Extracted from the withdrawal workflow so the sweep
// rules can be exercised on their own.
public interface IPayoutReconciler
{
  // The number of inconclusive reconciliation sweeps tolerated before a
  // Processing withdrawal is parked for a human (8 sweeps at 6h ≈ 2 days)
  const int MaxReconcileAttempts = 8;

  // How long a card refund may sit HEALTHILY in flight — the gateway answers
  // and says RECEIVED / ACCEPTED — before reconciliation stops treating the
  // wait as normal. Card networks settle refunds on their own clock: across
  // our history the median is ~5 days and the slowest ~15, far past the
  // sweep cap above. Inside this window a confirmed in-flight answer is NOT
  // an inconclusive sweep and never counts toward parking; past it the old
  // counting resumes so a refund the network sat on for a month still
  // reaches a human.
  static readonly TimeSpan MaxCardRefundInFlight = TimeSpan.FromDays(30);

  // Looks the payout up at the gateway. A failure is a failed read of OUR
  // data (the fragment list); a failed gateway lookup is only inconclusive.
  Task<Result<ReconcileFinding>> Sweep(Withdrawal w);

  // Clear the strike counter after a confirmed-healthy sweep. Delegated to
  // one conditional single-column UPDATE (still Processing, same attempt) so
  // a webhook that completed or failed the withdrawal during this sweep's
  // gateway lookups is never overwritten by a stale whole-row save; never
  // changes the withdrawal's status.
  Task<Result<WithdrawalPrincipal>> ResetStrikes(Guid id, WithdrawalPayout payout);

  // Inconclusive: count the sweep; at the cap, park for a human. The write
  // is conditional on the state being unchanged so a concurrent webhook or
  // admin action is never clobbered.
  Task<Result<WithdrawalPrincipal>> CountInconclusive(Guid id, int attempt);
}

public class PayoutReconciler(
  IWithdrawalRepository repo,
  IWithdrawalRefundRepository refundRepo,
  IRefundGateway refundGateway,
  IPayoutGateway payoutGateway,
  ITransactionManager transactionManager
) : IPayoutReconciler
{
  // The gateway states that positively confirm a refund is alive and moving.
  // Only these earn the healthy-wait exemption: a blank or unrecognized
  // status also classifies as in flight, but it is not a confirmation, so it
  // keeps counting toward the cap like any other inconclusive answer.
  private static readonly string[] ConfirmedInFlightStatuses = ["RECEIVED", "ACCEPTED"];

  // Card refund: poll each undecided fragment of the current attempt at the
  // gateway. Returns a decisive verdict when a fragment settled or failed;
  // otherwise HealthyWait — true only when EVERY undecided fragment was
  // looked up and the gateway confirmed it in flight within
  // MaxCardRefundInFlight (the caller does not count the sweep) — or
  // Inconclusive when anything is genuinely unknown (lookup failed, not
  // found, no refund id, or in flight too long: the caller counts the
  // sweep). In-flight answers are recorded on the fragment (raw status, ARN)
  // for the admin page.
  // PayNow: ask the gateway about the transfer.
  public async Task<Result<ReconcileFinding>> Sweep(Withdrawal w)
  {
    var id = w.Principal.Id;
    var payout = w.Principal.Payout!;

    if (w.Principal.Record.Method != WithdrawalMethod.CardRefund)
    {
      var payNow = await payoutGateway.GetPayoutStatus(
        $"{id}-{payout.Attempt}",
        payout.ConfirmationNumber
      );
      if (payNow.IsSuccess())
      {
        var gateway = payNow.SuccessOrDefault();
        switch (gateway.Outcome)
        {
          case PayoutOutcome.Settled:
            return new ReconcileFinding
            {
              Verdict = ReconcileVerdict.PayoutSettled,
              ConfirmationNumber = gateway.ConfirmationNumber,
            };
          case PayoutOutcome.Failed:
            return new ReconcileFinding { Verdict = ReconcileVerdict.PayoutFailed };
        }
      }
      return new ReconcileFinding { Verdict = ReconcileVerdict.Inconclusive };
    }

    var allR = await refundRepo.ListByWithdrawal(id);
    if (allR.IsFailure())
      return allR.FailureOrDefault();
    var prefix = $"{id}-{payout.Attempt}-";
    var fragments = allR
      .SuccessOrDefault()
      .Where(f => f.RequestId.StartsWith(prefix, StringComparison.Ordinal))
      .OrderBy(f => f.RequestId, StringComparer.Ordinal)
      .ToList();

    var settled = new List<SettledFragment>();
    var now = DateTime.UtcNow;
    var pending = 0;
    var healthy = 0;
    foreach (var fragment in fragments)
    {
      if (fragment.Status != RefundFragmentStatus.Created)
        continue;
      pending++;
      // a fragment without a refund id was never confirmed at the gateway;
      // the approve re-drive path owns it, not reconciliation
      if (fragment.AirwallexRefundId == null)
        continue;
      var lookup = await refundGateway.GetRefundStatus(fragment.AirwallexRefundId);
      if (lookup.IsFailure())
        continue;
      var status = lookup.SuccessOrDefault();
      switch (status.Outcome)
      {
        case PayoutOutcome.InFlight:
          // display-only bookkeeping; a failed write must not change the
          // decision, the next look records it again
          if (status.GatewayStatus != null || status.AcquirerReferenceNumber != null)
            await refundRepo.RecordGatewayProgress(
              fragment.Id,
              status.GatewayStatus ?? "IN_FLIGHT",
              now,
              status.AcquirerReferenceNumber
            );
          if (
            status.GatewayStatus != null
            && ConfirmedInFlightStatuses.Contains(status.GatewayStatus)
            && now - fragment.CreatedAt <= IPayoutReconciler.MaxCardRefundInFlight
          )
            healthy++;
          break;
        case PayoutOutcome.Settled:
          // the same lookup that proves settlement also carries the ARN, so
          // the sweep captures it in one call rather than costing a second
          settled.Add(
            new SettledFragment
            {
              RequestId = fragment.RequestId,
              AirwallexRefundId = fragment.AirwallexRefundId,
              AcquirerReferenceNumber = status.AcquirerReferenceNumber,
            }
          );
          break;
        case PayoutOutcome.Failed:
          // parking is terminal for this sweep: the remaining fragments'
          // evidence keeps flowing in via webhooks or later sweeps
          return new ReconcileFinding
          {
            Verdict = ReconcileVerdict.RefundsDecided,
            Settled = settled,
            Failed = new FailedFragment
            {
              RequestId = fragment.RequestId,
              AirwallexRefundId = fragment.AirwallexRefundId,
            },
          };
      }
    }

    if (settled.Count > 0)
      return new ReconcileFinding
      {
        Verdict = ReconcileVerdict.RefundsDecided,
        Settled = settled,
      };
    return new ReconcileFinding
    {
      Verdict =
        pending > 0 && healthy == pending
          ? ReconcileVerdict.HealthyWait
          : ReconcileVerdict.Inconclusive,
    };
  }

  public async Task<Result<WithdrawalPrincipal>> ResetStrikes(Guid id, WithdrawalPayout payout)
  {
    var cleared = await repo.ClearReconcileAttempts(id, payout.Attempt);
    if (cleared.IsFailure())
      return cleared.FailureOrDefault();
    return await repo.Get(id, null).NullToError(id.ToString()).Then(w => w.Principal, Errors.MapNone);
  }

  public Task<Result<WithdrawalPrincipal>> CountInconclusive(Guid id, int attempt)
  {
    return transactionManager.Start(
      () =>
        repo.Get(id, null)
          .NullToError(id.ToString())
          .ThenAwait(w2 =>
          {
            var p2 = w2.Principal.Payout;
            if (
              w2.Principal.Status.Status != WithdrawStatus.Processing
              || p2 == null
              || p2.Attempt != attempt
            )
              return Task.FromResult((Result<WithdrawalPrincipal>)w2.Principal);
            var attempts = p2.ReconcileAttempts + 1;
            return repo.Update(
                null,
                id,
                null,
                attempts >= IPayoutReconciler.MaxReconcileAttempts
                  ? new WithdrawalStatus { Status = WithdrawStatus.RequireManualIntervention }
                  : null,
                null,
                p2 with
                {
                  ReconcileAttempts = attempts,
                }
              )
              .NullToError(id.ToString());
          })
    );
  }
}
