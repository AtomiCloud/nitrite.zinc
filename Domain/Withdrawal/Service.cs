using CSharp_Result;
using Domain.Exceptions;
using Domain.Transaction;
using Domain.Wallet;
using WalletAggregate = Domain.Wallet.Wallet;

namespace Domain.Withdrawal;

public class WithdrawalService(
  IWithdrawalRepository repo,
  IWalletRepository walletRepo,
  ITransactionRepository transactionRepository,
  ITransactionGenerator generator,
  IWithdrawalStorage withdrawalStorage,
  ITransactionManager transactionManager,
  IFeeCalculator feeCalculator,
  IPayoutGateway payoutGateway,
  IWithdrawalRefundRepository refundRepo,
  IWithdrawalSettingsRepository settingsRepo,
  IRefundablePoolReader refundablePool,
  IWithdrawalMethodPolicy methodPolicy,
  ICardRefundApprover cardRefundApprover,
  IWithdrawalReserve reserve,
  IWithdrawalStateGuard stateGuard,
  IManualSettlementGuard manualSettlement,
  IPayoutReconciler reconciler
) : IWithdrawalService
{
  private const int DefaultRefundWindowDays = IWithdrawalService.DefaultRefundWindowDays;

  public Task<Result<IEnumerable<WithdrawalPrincipal>>> Search(WithdrawalSearch search)
  {
    return repo.Search(search);
  }

  public Task<Result<Withdrawal?>> Get(Guid id, string? userId)
  {
    return repo.Get(id, userId);
  }

  public Task<Result<decimal>> RefundablePool(
    string userId,
    int refundWindowDays = DefaultRefundWindowDays
  )
  {
    return walletRepo
      .GetByUserId(userId)
      .NullToError(userId)
      .ThenAwait(w => refundablePool.Compute(w.Principal.Id, refundWindowDays))
      .Then(pool => pool.Sum(x => x.Refundable), Errors.MapNone);
  }

  public Task<Result<WithdrawalPrincipal>> Create(
    string userId,
    WithdrawalRecord record,
    int refundWindowDays = DefaultRefundWindowDays
  )
  {
    return transactionManager.Start(
      () =>
        walletRepo
          .GetByUserId(userId)
          .NullToError(userId)
          // method policy: the admin-configured withdrawal settings decide
          // which rails accept NEW withdrawals right now (existing
          // withdrawals are unaffected — approve/webhooks run regardless)
          .ThenAwait(w => methodPolicy.Guard(w, record, refundWindowDays))
          // a card-refund withdrawal is only accepted when the refundable
          // pool covers the net amount — checked BEFORE the reserve moves so
          // a hopeless request never locks the user's funds. The pool is
          // re-checked at approval; this uses the fee rate current now.
          .ThenAwait(async w =>
          {
            if (record.Method != WithdrawalMethod.CardRefund)
              return (Result<WalletAggregate>)w;
            var feeR = await feeCalculator.Compute(FeeType.Withdrawal, record.Amount);
            if (feeR.IsFailure())
              return (Result<WalletAggregate>)feeR.FailureOrDefault();
            var net = record.Amount - feeR.SuccessOrDefault();
            var poolR = await refundablePool.Compute(w.Principal.Id, refundWindowDays);
            if (poolR.IsFailure())
              return (Result<WalletAggregate>)poolR.FailureOrDefault();
            var pool = poolR.SuccessOrDefault().Sum(x => x.Refundable);
            if (pool < net)
              return (Result<WalletAggregate>)
                new InsufficientRefundablePoolException(
                  $"The refundable pool (SGD {pool:0.00}) does not cover the net withdrawal amount (SGD {net:0.00})",
                  net,
                  pool
                );
            return (Result<WalletAggregate>)w;
          })
          .DoAwait(DoType.MapErrors, w => walletRepo.PrepareWithdraw(w.Principal.Id, record.Amount))
          .DoAwait(
            DoType.MapErrors,
            w =>
              transactionRepository.Create(
                w.Principal.Id,
                generator.CreateWithdrawalRequest(record)
              )
          )
          .ThenAwait(w => repo.Create(w.Principal.Id, record))
    );
  }

  public Task<Result<WithdrawalPrincipal>> Cancel(Guid id, string userId, string note)
  {
    return transactionManager.Start(
      () =>
        repo.Get(id, userId)
          .NullToError(id.ToString())
          .DoAwait(DoType.MapErrors, w => stateGuard.Require(w, WithdrawalOperations.Cancel))
          // update wallet
          .DoAwait(
            DoType.MapErrors,
            w =>
              walletRepo
                .CancelWithdraw(w.Wallet.Id, w.Principal.Record.Amount)
                .NullToError(w.Wallet.Id.ToString())
          )
          // update transaction
          .DoAwait(
            DoType.MapErrors,
            w =>
              transactionRepository.Create(
                w.Wallet.Id,
                generator.CancelWithdrawalRequest(w.Principal.Record)
              )
          )
          .ThenAwait(_ =>
            repo.Update(
                userId,
                id,
                null,
                new WithdrawalStatus { Status = WithdrawStatus.Cancel },
                new WithdrawalComplete
                {
                  Note = note,
                  Receipt = null,
                  CompletedAt = DateTime.UtcNow,
                  CompleterId = userId,
                }
              )
              .NullToError(id.ToString())
          )
    );
  }

  // only admin. Also allowed from RequireManualIntervention: the admin has
  // verified at the gateway that no money left, so refunding is safe.
  public Task<Result<WithdrawalPrincipal>> Reject(Guid id, string completerId, string note)
  {
    return transactionManager.Start(
      () =>
        repo.Get(id, null)
          .NullToError(id.ToString())
          .DoAwait(
            DoType.MapErrors,
            w =>
              stateGuard.Require(
                w,
                WithdrawalOperations.Reject,
                WithdrawStatus.Pending,
                WithdrawStatus.RequireManualIntervention
              )
          )
          // update wallet
          .DoAwait(
            DoType.MapErrors,
            w =>
              walletRepo
                .CancelWithdraw(w.Wallet.Id, w.Principal.Record.Amount)
                .NullToError(w.Wallet.Id.ToString())
          )
          // update transaction
          .DoAwait(
            DoType.MapErrors,
            w =>
              transactionRepository.Create(
                w.Wallet.Id,
                generator.RejectWithdrawalRequest(w.Principal.Record)
              )
          )
          // reject the withdrawal request
          .ThenAwait(_ =>
            repo.Update(
                null,
                id,
                null,
                new WithdrawalStatus { Status = WithdrawStatus.Rejected },
                new WithdrawalComplete
                {
                  Note = note,
                  Receipt = null,
                  CompletedAt = DateTime.UtcNow,
                  CompleterId = completerId,
                }
              )
              .NullToError(id.ToString())
          )
    );
  }

  // Admin only: the admin paid the net amount out by hand and uploads the
  // receipt as evidence. From Pending as always; also from
  // RequireManualIntervention, where the automated payout is dead or
  // unresolvable and the admin finished it by hand (e.g. a card refund
  // partly refunded on the Airwallex dashboard, the rest sent by PayNow).
  // A parked card-refund withdrawal must not keep phantom claims on the
  // refundable pool, so its open fragments are released (marked Failed) in
  // the same transaction — but only after the gateway proved them dead: see
  // IManualSettlementGuard.VetCardComplete, which runs before anything is written.
  public async Task<Result<WithdrawalPrincipal>> Complete(
    Guid id,
    string completerId,
    string note,
    Stream receipt
  )
  {
    var read = await repo.Get(id, null).NullToError(id.ToString());
    if (read.IsFailure())
      return read.FailureOrDefault();
    var current = read.SuccessOrDefault();

    // null = no card fragments were vetted (not a parked card withdrawal)
    List<WithdrawalRefundFragment>? release = null;
    if (stateGuard.IsParkedCardRefund(current))
    {
      var guard = await manualSettlement.VetCardComplete(current);
      if (guard.IsFailure())
        return guard.FailureOrDefault();
      release = guard.SuccessOrDefault();
    }
    else if (current.Principal.Status.Status == WithdrawStatus.RequireManualIntervention)
    {
      var guard = await manualSettlement.VetPayNowComplete(current);
      if (guard.IsFailure())
        return guard.FailureOrDefault();
    }

    return await transactionManager.Start(
      () =>
        repo.Get(id, null)
          .NullToError(id.ToString())
          .DoAwait(
            DoType.MapErrors,
            w =>
              stateGuard.Require(
                w,
                WithdrawalOperations.Complete,
                WithdrawStatus.Pending,
                WithdrawStatus.RequireManualIntervention
              )
          )
          .DoAwait(DoType.MapErrors, w => manualSettlement.ReleaseVetted(w, release))
          .ThenAwait(async w =>
          {
            // manual completion charges the same fee as the automated payout:
            // the admin pays out the net amount and the fee is collected into
            // the fee account, so both paths produce an identical ledger
            var feeR =
              w.Principal.Payout != null
                ? (Result<decimal>)w.Principal.Payout.Fee
                : await feeCalculator.Compute(FeeType.Withdrawal, w.Principal.Record.Amount);
            if (feeR.IsFailure())
              return (Result<WithdrawalPrincipal>)feeR.FailureOrDefault();
            var fee = feeR.SuccessOrDefault();
            // a flat fee can swallow a small withdrawal whole; paying out
            // SGD 0 while collecting the full amount as fee is never right —
            // the admin should reject the withdrawal instead
            if (w.Principal.Payout == null && fee >= w.Principal.Record.Amount)
              return (Result<WithdrawalPrincipal>)
                new InvalidWithdrawalOperationException(
                  $"The fee (SGD {fee:0.00}) equals or exceeds the withdrawal amount, leaving nothing to pay out — reject the withdrawal instead",
                  w.Principal.Status.Status,
                  WithdrawalOperations.Complete
                );
            return await (reserve.Collect(w, fee)
              .ThenAwait(_ => withdrawalStorage.Save(receipt))
              .ThenAwait(link =>
                repo.Update(
                    null,
                    id,
                    null,
                    new WithdrawalStatus { Status = WithdrawStatus.Completed },
                    new WithdrawalComplete
                    {
                      Note = note,
                      Receipt = link,
                      CompletedAt = DateTime.UtcNow,
                      CompleterId = completerId,
                    },
                    new WithdrawalPayout
                    {
                      ConfirmationNumber = w.Principal.Payout?.ConfirmationNumber,
                      Fee = fee,
                      Attempt = w.Principal.Payout?.Attempt ?? 0,
                    }
                  )
                  .NullToError(id.ToString())
              ));
          })
    );
  }

  public async Task<Result<WithdrawalPrincipal>> Approve(
    Guid id,
    int refundWindowDays = DefaultRefundWindowDays
  )
  {
    // Phase 1 (claim): Pending -> Processing with a fresh attempt number, in
    // ONE transaction so two concurrent approves can never both claim the
    // withdrawal. A withdrawal already Processing WITHOUT a confirmation
    // number may be re-driven: it keeps its attempt — and therefore its
    // gateway request id — so the gateway's idempotency collapses the retry
    // into the original transfer instead of paying twice. No money moves
    // here; the reserve is collected only when the gateway confirms via
    // webhook.
    var claim = await transactionManager.Start(
      () =>
        repo.Get(id, null)
          .NullToError(id.ToString())
          .ThenAwait(w =>
          {
            var status = w.Principal.Status.Status;
            var redrive =
              status == WithdrawStatus.Processing
              && w.Principal.Payout is { ConfirmationNumber: null };
            if (status != WithdrawStatus.Pending && !redrive)
            {
              var r = new InvalidWithdrawalOperationException(
                "Approve requires the withdrawal to be 'Pending', or 'Processing' without a confirmation number (re-drive)",
                status,
                WithdrawalOperations.Approve
              );
              return Task.FromResult((Result<(Withdrawal, WithdrawalPayout, bool)>)r);
            }
            var payoutR = redrive
              ? Task.FromResult((Result<WithdrawalPayout>)w.Principal.Payout!)
              : feeCalculator
                .Compute(FeeType.Withdrawal, w.Principal.Record.Amount)
                .ThenAwait(fee =>
                {
                  // a flat fee can swallow a small withdrawal whole; never
                  // send a zero-net transfer to the gateway — the admin
                  // should reject the withdrawal instead
                  if (fee >= w.Principal.Record.Amount)
                    return Task.FromResult<Result<WithdrawalPayout>>(
                      new InvalidWithdrawalOperationException(
                        $"The fee (SGD {fee:0.00}) equals or exceeds the withdrawal amount, leaving nothing to pay out — reject the withdrawal instead",
                        status,
                        WithdrawalOperations.Approve
                      )
                    );
                  return Task.FromResult<Result<WithdrawalPayout>>(
                    new WithdrawalPayout
                    {
                      ConfirmationNumber = null,
                      Fee = fee,
                      Attempt = (w.Principal.Payout?.Attempt ?? 0) + 1,
                    }
                  );
                });
            return payoutR.ThenAwait(payout =>
              repo.Update(
                  null,
                  id,
                  null,
                  new WithdrawalStatus { Status = WithdrawStatus.Processing },
                  null,
                  payout
                )
                .NullToError(id.ToString())
                .Then(_ => (w, payout, redrive), Errors.MapNone)
            );
          })
    );
    if (claim.IsFailure())
      return claim.FailureOrDefault();

    var (withdrawal, claimed, redrive) = claim.SuccessOrDefault();

    // Phase 2 branches on the withdrawal method: PayNow creates a single
    // transfer, CardRefund fans out into refund fragments against the
    // payments that funded the wallet
    if (withdrawal.Principal.Record.Method == WithdrawalMethod.CardRefund)
      return await cardRefundApprover.Approve(id, withdrawal, claimed, refundWindowDays);

    // PayNow: create the payout at the gateway, outside any DB transaction.
    // The request id is deterministic per attempt, so a re-send of the same
    // attempt can never create a second payout.
    var created = await payoutGateway.CreatePayout(
      new PayoutRequest
      {
        RequestId = $"{id}-{claimed.Attempt}",
        Amount = withdrawal.Principal.Record.Amount - claimed.Fee,
        PayNowNumber = withdrawal.Principal.Record.PayNowNumber
          ?? throw new InvalidOperationException(
            $"PayNow withdrawal '{id}' has no PayNow number — inconsistent state"
          ),
      }
    );

    if (created.IsFailure())
    {
      var failure = created.FailureOrDefault();
      // Only a definitive gateway rejection of a FIRST send proves no
      // transfer exists — that alone may return the withdrawal to Pending
      // (whose next approve mints a fresh attempt). Everything else is
      // ambiguous — timeout, 5xx, or any failure of a re-send (a 4xx there
      // may just be the gateway deduplicating the original request id) — so
      // the withdrawal stays Processing and is re-driven later with the SAME
      // request id, or resolved by the original transfer's webhook.
      if (!redrive && failure is PayoutRejectedException)
      {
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
      }
      return failure;
    }

    // Phase 3: persist the confirmation number — conditionally. The claim may
    // have been legitimately released or superseded while the gateway call
    // was in flight (e.g. a fast transfer.failed webhook already returned the
    // withdrawal to Pending, or a re-approve minted a newer attempt); writing
    // the stale phase-1 snapshot over that state would resurrect a dead
    // confirmation or strand the live attempt. If the write is skipped or
    // lost (e.g. the pod dies), the webhook normally resolves the withdrawal
    // via the request id; should the webhook ALSO be lost permanently, the
    // admin force-complete endpoint is the escape hatch (ForceCompletePayout).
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
                  ConfirmationNumber = created.SuccessOrDefault().Id,
                }
              )
              .NullToError(id.ToString());
          })
    );
  }

  public async Task<Result<WithdrawalPrincipal>> SettleRefundFragment(
    Guid id,
    string requestId,
    string refundId,
    int? attempt,
    string? acquirerReferenceNumber = null
  )
  {
    // Step 1 (own transaction): record the evidence. The settlement is real
    // money regardless of any staleness fencing below — committing it first
    // means a stale event's rollback can never erase what actually happened,
    // and the fragment keeps counting against the refundable pool.
    var recorded = await transactionManager.Start(
      () =>
        refundRepo
          .GetByRequestId(requestId)
          .ThenAwait(fragment =>
          {
            if (fragment == null)
              return Task.FromResult(
                (Result<WithdrawalRefundFragment?>)(WithdrawalRefundFragment?)null
              );
            if (fragment.Status == RefundFragmentStatus.Settled)
            {
              // Redelivery is otherwise a no-op, but NOT for the ARN: the
              // network publishes it after settlement, so a later event (or
              // a reconcile sweep) is often the first carrier of it. Fill an
              // empty slot; never overwrite a captured value.
              if (acquirerReferenceNumber == null || fragment.AcquirerReferenceNumber != null)
                return Task.FromResult((Result<WithdrawalRefundFragment?>)fragment);
              return refundRepo.Update(fragment.Id, null, null, null, acquirerReferenceNumber);
            }
            return refundRepo.Update(
              fragment.Id,
              RefundFragmentStatus.Settled,
              refundId,
              DateTime.UtcNow,
              acquirerReferenceNumber
            );
          })
    );
    if (recorded.IsFailure())
      return recorded.FailureOrDefault();
    if (recorded.SuccessOrDefault() == null)
      return new StalePayoutEventException(
        $"settled event for unknown refund fragment '{requestId}' of withdrawal '{id}'"
      );

    // Step 2 (guarded transition): when ALL fragments of the current attempt
    // are settled, collect the reserve exactly once and complete — identical
    // ledger to the PayNow rail. Concurrent last-fragment webhooks are safe:
    // both may see all-settled, but the RepeatableRead write on the
    // withdrawal row aborts one of them.
    return await transactionManager.Start(
      () =>
        repo.Get(id, null)
          .NullToError(id.ToString())
          .ThenAwait(async w =>
          {
            var status = w.Principal.Status.Status;
            var payout = w.Principal.Payout;

            // idempotent redelivery: the withdrawal already completed
            if (status == WithdrawStatus.Completed)
              return (Result<WithdrawalPrincipal>)w.Principal;

            if (status != WithdrawStatus.Processing)
              return await stateGuard.Stale(
                $"settled refund event for fragment '{requestId}' but withdrawal '{id}' is '{status}'"
              );

            if (payout == null)
              return (Result<WithdrawalPrincipal>)
                new InvalidWithdrawalOperationException(
                  "Refund settlement requires an approved withdrawal with payout bookkeeping",
                  status,
                  WithdrawalOperations.SettleRefund
                );

            // an event for a superseded attempt must never settle the
            // current one — its refunds are not the money in flight now (the
            // evidence recorded above stands either way)
            if (attempt != null && attempt != payout.Attempt)
              return await stateGuard.Stale(
                $"settled refund event for attempt {attempt} of withdrawal '{id}', current attempt is {payout.Attempt}"
              );

            var allR = await refundRepo.ListByWithdrawal(id);
            if (allR.IsFailure())
              return (Result<WithdrawalPrincipal>)allR.FailureOrDefault();
            var prefix = $"{id}-{payout.Attempt}-";
            var siblings = allR
              .SuccessOrDefault()
              .Where(f => f.RequestId.StartsWith(prefix, StringComparison.Ordinal))
              .OrderBy(f => f.RequestId, StringComparer.Ordinal)
              .ToList();
            if (siblings.Count == 0)
              return await stateGuard.Stale(
                $"settled refund event for withdrawal '{id}' with no fragments for attempt {payout.Attempt}"
              );
            if (siblings.Any(f => f.Status != RefundFragmentStatus.Settled))
              // partial settlement: acknowledge and wait for the remaining
              // fragments' events
              return (Result<WithdrawalPrincipal>)w.Principal;

            var confirmation = payout.ConfirmationNumber ?? siblings[0].AirwallexRefundId!;
            return await reserve.Collect(w, payout.Fee)
              .ThenAwait(_ =>
                repo.Update(
                    null,
                    id,
                    null,
                    new WithdrawalStatus { Status = WithdrawStatus.Completed },
                    new WithdrawalComplete
                    {
                      Note =
                        $"Automatically paid out via {siblings.Count} Airwallex card refund(s), first refund '{confirmation}'",
                      Receipt = null,
                      CompletedAt = DateTime.UtcNow,
                      CompleterId = null,
                    },
                    payout with
                    {
                      ConfirmationNumber = confirmation,
                    }
                  )
                  .NullToError(id.ToString())
              );
          })
    );
  }

  public async Task<Result<Unit>> RecordRefundProgress(
    string requestId,
    string refundId,
    string gatewayStatus,
    string? acquirerReferenceNumber
  )
  {
    var read = await refundRepo.GetByRequestId(requestId);
    if (read.IsFailure())
      return read.FailureOrDefault();
    var fragment = read.SuccessOrDefault();
    // only an undecided fragment of OUR refund: a late "accepted" must never
    // overwrite what a settled/failed fragment already says
    if (
      fragment == null
      || fragment.Status != RefundFragmentStatus.Created
      || (fragment.AirwallexRefundId != null && fragment.AirwallexRefundId != refundId)
    )
      return new Unit();
    var recorded = await refundRepo.RecordGatewayProgress(
      fragment.Id,
      RefundProgress.Normalize(gatewayStatus),
      DateTime.UtcNow,
      acquirerReferenceNumber
    );
    if (recorded.IsFailure())
      return recorded.FailureOrDefault();
    return new Unit();
  }

  public async Task<Result<WithdrawalPrincipal>> FailRefundFragment(
    Guid id,
    string requestId,
    string refundId,
    string reason,
    int? attempt
  )
  {
    // Step 1 (own transaction): record the terminal failure. The fragment
    // releases its claim on the funding payment's refundable amount, and the
    // evidence survives any staleness fencing below.
    var recorded = await transactionManager.Start(
      () =>
        refundRepo
          .GetByRequestId(requestId)
          .ThenAwait(fragment =>
          {
            if (fragment == null)
              return Task.FromResult(
                (Result<WithdrawalRefundFragment?>)(WithdrawalRefundFragment?)null
              );
            if (fragment.Status == RefundFragmentStatus.Failed)
              return Task.FromResult((Result<WithdrawalRefundFragment?>)fragment);
            // a failed refund never reaches the card network, so no ARN
            return refundRepo.Update(
              fragment.Id,
              RefundFragmentStatus.Failed,
              refundId,
              null,
              null
            );
          })
    );
    if (recorded.IsFailure())
      return recorded.FailureOrDefault();
    if (recorded.SuccessOrDefault() == null)
      return new StalePayoutEventException(
        $"failure event for unknown refund fragment '{requestId}' of withdrawal '{id}': {reason}"
      );

    // Step 2: park the withdrawal. Unlike a failed PayNow transfer, a failed
    // fragment can NOT bounce the withdrawal back to Pending: sibling
    // fragments may already be settled — money has partially left — and a
    // fresh attempt would refund it again. A human resolves it with the
    // fragment evidence showing exactly which refunds settled, failed, or
    // are still in flight.
    return await transactionManager.Start(
      () =>
        repo.Get(id, null)
          .NullToError(id.ToString())
          .ThenAwait(w =>
          {
            var status = w.Principal.Status.Status;
            var payout = w.Principal.Payout;

            // idempotent redelivery: an earlier failure event already parked it
            if (status == WithdrawStatus.RequireManualIntervention)
              return Task.FromResult((Result<WithdrawalPrincipal>)w.Principal);

            if (status != WithdrawStatus.Processing)
              return stateGuard.Stale($"refund failure event for withdrawal '{id}' in '{status}': {reason}");

            // a failure of a superseded attempt must not park the attempt
            // currently in flight
            if (payout != null && attempt != null && attempt != payout.Attempt)
              return stateGuard.Stale(
                $"refund failure event for attempt {attempt} of withdrawal '{id}', current attempt is {payout.Attempt}"
              );

            return repo.Update(
                null,
                id,
                null,
                new WithdrawalStatus { Status = WithdrawStatus.RequireManualIntervention },
                null,
                null
              )
              .NullToError(id.ToString());
          })
    );
  }

  public Task<Result<WithdrawalPrincipal>> CompletePayout(
    Guid id,
    string confirmationNumber,
    int? attempt,
    string? completerId = null
  )
  {
    return transactionManager.Start(
      () =>
        repo.Get(id, null)
          .NullToError(id.ToString())
          .ThenAwait(w =>
          {
            var payout = w.Principal.Payout;
            var status = w.Principal.Status.Status;

            // idempotent redelivery: this exact transfer already completed
            // the withdrawal, acknowledge without moving money again
            if (
              status == WithdrawStatus.Completed
              && payout?.ConfirmationNumber == confirmationNumber
            )
              return Task.FromResult((Result<WithdrawalPrincipal>)w.Principal);

            // the webhook may only settle Processing; an admin force-complete
            // (completerId set) may also settle a parked withdrawal
            var allowed =
              status == WithdrawStatus.Processing
              || (completerId != null && status == WithdrawStatus.RequireManualIntervention);
            if (!allowed)
              return stateGuard.Stale(
                $"settled event for transfer '{confirmationNumber}' but withdrawal '{id}' is '{status}'"
              );

            if (payout == null)
              return Task.FromResult(
                (Result<WithdrawalPrincipal>)
                  new InvalidWithdrawalOperationException(
                    "Payout completion requires an approved withdrawal with payout bookkeeping",
                    status,
                    WithdrawalOperations.CompletePayout
                  )
              );

            // an event for a superseded attempt must never settle the current
            // one — its transfer is not the money that is in flight now
            if (attempt != null && attempt != payout.Attempt)
              return stateGuard.Stale(
                $"settled event for attempt {attempt} of withdrawal '{id}', current attempt is {payout.Attempt}"
              );

            return reserve.Collect(w, payout.Fee)
              .ThenAwait(_ =>
                repo.Update(
                    null,
                    id,
                    null,
                    new WithdrawalStatus { Status = WithdrawStatus.Completed },
                    new WithdrawalComplete
                    {
                      Note =
                        completerId == null
                          ? $"Automatically paid out via Airwallex transfer '{confirmationNumber}'"
                          : $"Force-completed against Airwallex transfer '{confirmationNumber}' after webhook loss",
                      Receipt = null,
                      CompletedAt = DateTime.UtcNow,
                      CompleterId = completerId,
                    },
                    payout with
                    {
                      ConfirmationNumber = confirmationNumber,
                    }
                  )
                  .NullToError(id.ToString())
              );
          })
    );
  }

  // Admin escape hatch for a confirmed Processing (or parked) withdrawal
  // whose settled webhook was permanently lost: after verifying the transfer
  // on the Airwallex dashboard, an admin finalizes it through the same
  // idempotent path the webhook would have taken (the transactional guard
  // still prevents any race with a late webhook).
  public Task<Result<WithdrawalPrincipal>> ForceCompletePayout(Guid id, string completerId)
  {
    return repo.Get(id, null)
      .NullToError(id.ToString())
      .ThenAwait(w =>
      {
        var status = w.Principal.Status.Status;
        var payout = w.Principal.Payout;
        var allowed =
          status is WithdrawStatus.Processing or WithdrawStatus.RequireManualIntervention;
        if (!allowed || payout?.ConfirmationNumber == null)
          return Task.FromResult(
            (Result<WithdrawalPrincipal>)
              new InvalidWithdrawalOperationException(
                "Force-completion requires a 'Processing' or 'RequireManualIntervention' withdrawal with a confirmed transfer",
                status,
                WithdrawalOperations.CompletePayout
              )
          );
        return this.CompletePayout(id, payout.ConfirmationNumber, payout.Attempt, completerId);
      });
  }

  // Reconciliation: asks the gateway what actually happened to a Processing
  // withdrawal's payout — the PayNow transfer, or each still-pending refund
  // fragment of a card withdrawal (IPayoutReconciler). Settled/failed
  // outcomes are delegated to the same guarded transitions the webhooks use;
  // anything inconclusive (still in flight, not found, or the lookup itself
  // failing) increments the attempt counter and parks the withdrawal at the
  // cap. Never moves money itself.
  public Task<Result<WithdrawalPrincipal>> Reconcile(Guid id) => this.ReconcileCore(id, true, false);

  // PayNow only: a missing withdrawal, or any other method (a card refund), is NotAPayNowPayoutException and nothing is
  // reconciled, so a webhook can never drive card-refund reconciliation
  public Task<Result<WithdrawalPrincipal>> Poke(Guid id) => this.ReconcileCore(id, false, true);

  private async Task<Result<WithdrawalPrincipal>> ReconcileCore(Guid id, bool countInconclusive, bool payNowOnly)
  {
    var read = payNowOnly
      ? await repo.Get(id, null)
      : await repo.Get(id, null).NullToError(id.ToString());
    if (read.IsFailure())
      return read.FailureOrDefault();
    var w = read.SuccessOrDefault();
    if (payNowOnly && w?.Principal.Record.Method != WithdrawalMethod.PayNow)
      return new NotAPayNowPayoutException();
    var payout = w!.Principal.Payout;
    if (w.Principal.Status.Status != WithdrawStatus.Processing || payout == null)
      return new InvalidWithdrawalOperationException(
        "Reconcile requires a 'Processing' withdrawal with payout bookkeeping",
        w.Principal.Status.Status,
        WithdrawalOperations.Reconcile
      );

    var swept = await reconciler.Sweep(w);
    if (swept.IsFailure())
      return swept.FailureOrDefault();
    var finding = swept.SuccessOrDefault();

    switch (finding.Verdict)
    {
      case ReconcileVerdict.PayoutSettled:
        return await this.CompletePayout(id, finding.ConfirmationNumber!, payout.Attempt);
      case ReconcileVerdict.PayoutFailed:
        return await this.FailPayout(
          id,
          "reconciliation: gateway reports the transfer terminally failed",
          payout.Attempt
        );
      case ReconcileVerdict.RefundsDecided:
        Result<WithdrawalPrincipal>? decisive = null;
        foreach (var settled in finding.Settled)
          decisive = await this.SettleRefundFragment(
            id,
            settled.RequestId,
            settled.AirwallexRefundId,
            payout.Attempt,
            settled.AcquirerReferenceNumber
          );
        if (finding.Failed != null)
          return await this.FailRefundFragment(
            id,
            finding.Failed.RequestId,
            finding.Failed.AirwallexRefundId,
            "reconciliation: gateway reports the refund terminally failed",
            payout.Attempt
          );
        return decisive!.Value;
      case ReconcileVerdict.HealthyWait:
        // the gateway confirmed every pending refund is alive and on its way:
        // that is a known, healthy state, not an inconclusive sweep — counting
        // it would park perfectly normal refunds after ~8 looks
        // A confirmed-alive answer also clears earlier strikes (e.g. a lookup
        // that timed out last week): the cap is meant to catch CONSECUTIVE
        // inconclusive sweeps, not scattered blips across a long, healthy wait.
        return payout.ReconcileAttempts == 0
          ? w.Principal
          : await reconciler.ResetStrikes(id, payout);
      default:
        // inconclusive: count the sweep (a webhook poke is not a sweep)
        return countInconclusive ? await reconciler.CountInconclusive(id, payout.Attempt) : w.Principal;
    }
  }

  // Admin only: return a parked withdrawal to Pending for another automated
  // attempt. The admin must have verified at the gateway that no live
  // transfer exists — the next approve mints a fresh request id, so
  // requeueing a withdrawal whose transfer is actually alive would double-pay.
  // For the card rail that verification is not left to the admin alone: see
  // IManualSettlementGuard.VetCardRequeue, which asks the gateway before anything is written.
  public async Task<Result<WithdrawalPrincipal>> Requeue(Guid id)
  {
    var read = await repo.Get(id, null).NullToError(id.ToString());
    if (read.IsFailure())
      return read.FailureOrDefault();
    var current = read.SuccessOrDefault();
    // fail fast on the wrong status before any gateway call; re-checked
    // inside the transaction below against a concurrent change
    var early = await stateGuard.Require(
      current,
      WithdrawalOperations.Requeue,
      WithdrawStatus.RequireManualIntervention
    );
    if (early.IsFailure())
      return early.FailureOrDefault();

    // the dead slices of the failed attempt(s), released below so the next
    // approve re-plans against a pool they no longer shrink
    List<WithdrawalRefundFragment> release = [];
    if (current.Principal.Record.Method == WithdrawalMethod.CardRefund)
    {
      var guard = await manualSettlement.VetCardRequeue(current);
      if (guard.IsFailure())
        return guard.FailureOrDefault();
      release = guard.SuccessOrDefault();
    }

    return await transactionManager.Start(
      () =>
        repo.Get(id, null)
          .NullToError(id.ToString())
          .DoAwait(
            DoType.MapErrors,
            w =>
              stateGuard.Require(
                w,
                WithdrawalOperations.Requeue,
                WithdrawStatus.RequireManualIntervention
              )
          )
          .DoAwait(
            DoType.MapErrors,
            async _ =>
            {
              foreach (var fragment in release)
              {
                var failed = await refundRepo.Update(
                  fragment.Id,
                  RefundFragmentStatus.Failed,
                  null,
                  null,
                  null
                );
                if (failed.IsFailure())
                  return (Result<int>)failed.FailureOrDefault();
              }
              return (Result<int>)release.Count;
            }
          )
          .ThenAwait(w =>
            repo.Update(
                null,
                id,
                null,
                new WithdrawalStatus { Status = WithdrawStatus.Pending },
                null,
                w.Principal.Payout == null
                  ? null
                  : w.Principal.Payout with
                  {
                    ConfirmationNumber = null,
                    ReconcileAttempts = 0,
                  }
              )
              .NullToError(id.ToString())
          )
    );
  }

  public Task<Result<WithdrawalPrincipal>> FailPayout(Guid id, string reason, int? attempt)
  {
    // Status-only: the reserve was never collected, so returning to Pending
    // makes the withdrawal eligible for another approve attempt (which mints
    // a fresh gateway request id — safe, because the gateway reported this
    // attempt's transfer as terminally failed)
    return transactionManager.Start(
      () =>
        repo.Get(id, null)
          .NullToError(id.ToString())
          .ThenAwait(w =>
          {
            var status = w.Principal.Status.Status;
            var payout = w.Principal.Payout;

            // idempotent redelivery: an earlier failure event already
            // returned it to Pending
            if (status == WithdrawStatus.Pending)
              return Task.FromResult((Result<WithdrawalPrincipal>)w.Principal);

            if (status != WithdrawStatus.Processing)
              return stateGuard.Stale($"failure event for withdrawal '{id}' in '{status}': {reason}");

            // a failure event for a superseded attempt must not release the
            // claim of the attempt currently in flight
            if (payout != null && attempt != null && attempt != payout.Attempt)
              return stateGuard.Stale(
                $"failure event for attempt {attempt} of withdrawal '{id}', current attempt is {payout.Attempt}"
              );

            // the confirmation number belongs to the transfer that just
            // failed; clear it so later flows can never present a dead
            // transfer as proof of payment (attempt and fee are kept — the
            // attempt counter guarantees request-id uniqueness)
            return repo.Update(
                null,
                id,
                null,
                new WithdrawalStatus { Status = WithdrawStatus.Pending },
                null,
                payout == null ? null : payout with { ConfirmationNumber = null }
              )
              .NullToError(id.ToString());
          })
    );
  }

  public Task<Result<Unit?>> Delete(Guid id)
  {
    return repo.Delete(id);
  }

  public Task<Result<WithdrawalSettingsRecord>> GetCurrentSettings()
  {
    return settingsRepo
      .GetCurrent()
      .Then(s => s?.Record ?? WithdrawalSettingsRecord.Default, Errors.MapNone);
  }

  public Task<Result<WithdrawalSettingsPrincipal>> CreateSettings(
    WithdrawalSettingsRecord record
  )
  {
    return settingsRepo.Create(record);
  }
}
