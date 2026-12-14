using CSharp_Result;
using Domain.Exceptions;
using Domain.Transaction;

namespace Domain.Withdrawal;

// Card-refund approval: plans the refund fragments, persists the evidence and
// creates the gateway refunds. Extracted from the withdrawal workflow so the
// gateway-refund contract can be exercised on its own.
public interface ICardRefundApprover
{
  Task<Result<WithdrawalPrincipal>> Approve(
    Guid id,
    Withdrawal withdrawal,
    WithdrawalPayout claimed,
    int refundWindowDays
  );
}

public class CardRefundApprover(
  IWithdrawalRepository repo,
  IWithdrawalRefundRepository refundRepo,
  IRefundGateway refundGateway,
  IRefundablePoolReader pool,
  ITransactionManager transactionManager
) : ICardRefundApprover
{
  // Card-refund phase 2: plan the net amount into refund fragments against
  // the wallet's funding payments (oldest first), persist the evidence rows,
  // then create one gateway refund per fragment. Request ids are
  // deterministic ("{id}-{attempt}-{index}"), so a partial failure leaves the
  // withdrawal Processing and a re-drive re-sends the SAME ids — the
  // gateway's idempotency collapses them into the original refunds.
  // (No redrive flag needed here, unlike the PayNow rail: the fragment rows
  // themselves distinguish a first send from a re-drive.)
  public async Task<Result<WithdrawalPrincipal>> Approve(
    Guid id,
    Withdrawal withdrawal,
    WithdrawalPayout claimed,
    int refundWindowDays
  )
  {
    var prefix = $"{id}-{claimed.Attempt}-";

    // A re-drive may already own fragment rows for this attempt — reuse them
    // verbatim. Re-planning would double-subtract them from the pool, and the
    // rows are the source of truth for the request ids already (possibly)
    // sent to the gateway: rows are committed BEFORE any gateway call, so
    // no rows means no refunds exist for this attempt.
    var existingR = await refundRepo.ListByWithdrawal(id);
    if (existingR.IsFailure())
      return existingR.FailureOrDefault();
    var fragments = existingR
      .SuccessOrDefault()
      .Where(f => f.RequestId.StartsWith(prefix, StringComparison.Ordinal))
      .OrderBy(f => f.RequestId, StringComparer.Ordinal)
      .ToList();

    if (fragments.Count == 0)
    {
      // plan fresh: the pool may have shrunk since creation (other card
      // withdrawals settled against the same payments), so re-check before
      // any money-adjacent action
      var net = withdrawal.Principal.Record.Amount - claimed.Fee;
      var poolR = await pool.Compute(withdrawal.Wallet.Id, refundWindowDays);
      var planR = poolR.Then(p => RefundPlanner.Plan(net, p));
      if (planR.IsFailure())
      {
        // Insufficient pool, or a pool that could not be computed (e.g. the
        // gateway could not list the intents' existing refunds): no refund
        // was created (rows precede gateway calls), so releasing the claim
        // back to Pending is safe — mirrors the PayoutRejectedException
        // bounce. Left in Processing it would sit with no fragments for the
        // reconcile sweep to look at and park silently. The distinguishable
        // error tells the admin why; a sweep sees a failure and moves on
        // instead of hot-looping.
        var release = await transactionManager.Start(
          () =>
            repo.Update(
                null,
                id,
                null,
                new WithdrawalStatus { Status = WithdrawStatus.Pending },
                null,
                null
              )
              .NullToError(id.ToString())
        );
        if (release.IsFailure())
          return release.FailureOrDefault();
        return planR.FailureOrDefault();
      }

      var now = DateTime.UtcNow;
      var planned = planR
        .SuccessOrDefault()
        .Select(
          (x, idx) =>
            new WithdrawalRefundFragment
            {
              Id = Guid.NewGuid(),
              WithdrawalId = id,
              PaymentId = x.Payment.PaymentId,
              PaymentIntentId = x.Payment.PaymentIntentId,
              AirwallexRefundId = null,
              RequestId = $"{prefix}{idx}",
              Amount = x.Amount,
              Status = RefundFragmentStatus.Created,
              CreatedAt = now,
              SettledAt = null,
            }
        )
        .ToList();
      var createdR = await transactionManager.Start(() => refundRepo.CreateMany(planned));
      if (createdR.IsFailure())
        return createdR.FailureOrDefault();
      fragments = createdR.SuccessOrDefault();
    }

    // create the refunds at the gateway, outside any DB transaction; refunds
    // already created (re-drive) are skipped by their stored refund id
    foreach (var fragment in fragments)
    {
      if (fragment.AirwallexRefundId != null || fragment.Status == RefundFragmentStatus.Failed)
        continue;
      var created = await refundGateway.CreateRefund(
        new RefundRequest
        {
          RequestId = fragment.RequestId,
          PaymentIntentId = fragment.PaymentIntentId,
          Amount = fragment.Amount,
        }
      );
      if (created.IsFailure())
      {
        // ANY failure mid-fragmenting is treated as ambiguous: fragments
        // already created at the gateway stand, so the withdrawal must stay
        // Processing and be re-driven with the same request ids (or resolved
        // by webhooks/reconciliation) — never bounced to Pending, which
        // would mint a fresh attempt and double-refund.
        // The gateway's answer is kept on the fragment: reconciliation skips
        // fragments without a refund id, so without it the withdrawal would
        // sit silently in Processing until the reconcile cap parks it, with
        // the reason only in the API logs. Only a controlled diagnostic is
        // stored (the user can read their own withdrawal), never a raw
        // gateway body or arbitrary exception text. Best-effort — failing to
        // record the reason must not mask the gateway failure itself.
        var failure = created.FailureOrDefault();
        var diagnostic =
          failure is RefundCreateFailedException rcfe
            ? rcfe.Diagnostic
            : "Airwallex refund creation failed (see API logs)";
        await refundRepo.RecordCreateError(fragment.Id, diagnostic);
        return failure;
      }
      // no ARN at create time: the network issues one only on settlement
      var stored = await refundRepo.Update(
        fragment.Id,
        null,
        created.SuccessOrDefault().Id,
        null,
        null
      );
      if (stored.IsFailure())
        return stored.FailureOrDefault();
    }

    // Phase 3 (conditional, like the PayNow rail): the confirmation number of
    // a card withdrawal is the FIRST fragment's gateway refund id — the
    // remaining ids live on the fragment evidence rows. Written only once all
    // fragments hold a refund id, so Approve's re-drive (which keys on a null
    // confirmation) stays available until fragmenting genuinely finished.
    var confirmationsR = await refundRepo.ListByWithdrawal(id);
    if (confirmationsR.IsFailure())
      return confirmationsR.FailureOrDefault();
    var confirmed = confirmationsR
      .SuccessOrDefault()
      .Where(f => f.RequestId.StartsWith(prefix, StringComparison.Ordinal))
      .OrderBy(f => f.RequestId, StringComparer.Ordinal)
      .ToList();
    if (confirmed.Count == 0 || confirmed.Any(f => f.AirwallexRefundId == null))
      return await repo.Get(id, null).NullToError(id.ToString()).Then(w => w.Principal, Errors.MapNone);
    var confirmation = confirmed[0].AirwallexRefundId!;

    return await transactionManager.Start(
      () =>
        repo.Get(id, null)
          .NullToError(id.ToString())
          .ThenAwait(w =>
          {
            var payout = w.Principal.Payout;
            if (
              w.Principal.Status.Status != WithdrawStatus.Processing
              || payout == null
              || payout.Attempt != claimed.Attempt
              || payout.ConfirmationNumber != null
            )
              return Task.FromResult((Result<WithdrawalPrincipal>)w.Principal);
            return repo.Update(
                null,
                id,
                null,
                null,
                null,
                payout with
                {
                  ConfirmationNumber = confirmation,
                }
              )
              .NullToError(id.ToString());
          })
    );
  }
}
