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
  IRefundGateway refundGateway,
  IWithdrawalSettingsRepository settingsRepo,
  IRefundablePoolReader refundablePool,
  IWithdrawalMethodPolicy methodPolicy,
  ICardRefundApprover cardRefundApprover,
  IWithdrawalReserve reserve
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
          .DoAwait(DoType.MapErrors, w => GuardStatus(w, WithdrawalOperations.Cancel))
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
              GuardStatus(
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
  // GuardCardManualComplete, which runs before anything is written.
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
    if (IsParkedCardRefund(current))
    {
      var guard = await this.GuardCardManualComplete(current);
      if (guard.IsFailure())
        return guard.FailureOrDefault();
      release = guard.SuccessOrDefault();
    }
    else if (current.Principal.Status.Status == WithdrawStatus.RequireManualIntervention)
    {
      var guard = await this.GuardPayNowManualComplete(current);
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
              GuardStatus(
                w,
                WithdrawalOperations.Complete,
                WithdrawStatus.Pending,
                WithdrawStatus.RequireManualIntervention
              )
          )
          .DoAwait(DoType.MapErrors, w => this.ReleaseVettedFragments(w, release))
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
              return await Stale(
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
              return await Stale(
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
              return await Stale(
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
      gatewayStatus.ToUpperInvariant(),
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
              return Stale($"refund failure event for withdrawal '{id}' in '{status}': {reason}");

            // a failure of a superseded attempt must not park the attempt
            // currently in flight
            if (payout != null && attempt != null && attempt != payout.Attempt)
              return Stale(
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
              return Stale(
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
              return Stale(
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

  // The number of inconclusive reconciliation sweeps tolerated before a
  // Processing withdrawal is parked for a human (8 sweeps at 6h ≈ 2 days)
  public const int MaxReconcileAttempts = 8;

  // How long a card refund may sit HEALTHILY in flight — the gateway answers
  // and says RECEIVED / ACCEPTED — before reconciliation stops treating the
  // wait as normal. Card networks settle refunds on their own clock: across
  // our history the median is ~5 days and the slowest ~15, far past the
  // sweep cap above. Inside this window a confirmed in-flight answer is NOT
  // an inconclusive sweep and never counts toward parking; past it the old
  // counting resumes so a refund the network sat on for a month still
  // reaches a human.
  public static readonly TimeSpan MaxCardRefundInFlight = TimeSpan.FromDays(30);

  // The gateway states that positively confirm a refund is alive and moving.
  // Only these earn the healthy-wait exemption: a blank or unrecognized
  // status also classifies as in flight, but it is not a confirmation, so it
  // keeps counting toward the cap like any other inconclusive answer.
  private static readonly string[] ConfirmedInFlightStatuses = ["RECEIVED", "ACCEPTED"];

  // Reconciliation: asks the gateway what actually happened to a Processing
  // withdrawal's payout — the PayNow transfer, or each still-pending refund
  // fragment of a card withdrawal. Settled/failed outcomes are delegated to
  // the same guarded transitions the webhooks use; anything inconclusive
  // (still in flight, not found, or the lookup itself failing) increments
  // the attempt counter and parks the withdrawal at the cap. Never moves
  // money itself.
  public async Task<Result<WithdrawalPrincipal>> Reconcile(Guid id)
  {
    var read = await repo.Get(id, null).NullToError(id.ToString());
    if (read.IsFailure())
      return read.FailureOrDefault();
    var w = read.SuccessOrDefault();
    var payout = w.Principal.Payout;
    if (w.Principal.Status.Status != WithdrawStatus.Processing || payout == null)
      return new InvalidWithdrawalOperationException(
        "Reconcile requires a 'Processing' withdrawal with payout bookkeeping",
        w.Principal.Status.Status,
        WithdrawalOperations.Reconcile
      );

    if (w.Principal.Record.Method == WithdrawalMethod.CardRefund)
    {
      var (resolved, healthyWait) = await this.ReconcileCardRefund(id, payout);
      if (resolved != null)
        return resolved.Value;
      // the gateway confirmed every pending refund is alive and on its way:
      // that is a known, healthy state, not an inconclusive sweep — counting
      // it would park perfectly normal refunds after ~8 looks
      // A confirmed-alive answer also clears earlier strikes (e.g. a lookup
      // that timed out last week): the cap is meant to catch CONSECUTIVE
      // inconclusive sweeps, not scattered blips across a long, healthy wait.
      if (healthyWait)
        return payout.ReconcileAttempts == 0
          ? w.Principal
          : await this.ResetReconcileAttempts(id, payout);
      // fall through: inconclusive, count the sweep below
    }
    else
    {
      var lookup = await payoutGateway.GetPayoutStatus(
        $"{id}-{payout.Attempt}",
        payout.ConfirmationNumber
      );

      if (lookup.IsSuccess())
      {
        var gateway = lookup.SuccessOrDefault();
        switch (gateway.Outcome)
        {
          case PayoutOutcome.Settled:
            return await this.CompletePayout(id, gateway.ConfirmationNumber!, payout.Attempt);
          case PayoutOutcome.Failed:
            return await this.FailPayout(
              id,
              "reconciliation: gateway reports the transfer terminally failed",
              payout.Attempt
            );
        }
      }
    }

    // Inconclusive: count the sweep; at the cap, park for a human. The write
    // is conditional on the state being unchanged so a concurrent webhook or
    // admin action is never clobbered.
    return await transactionManager.Start(
      () =>
        repo.Get(id, null)
          .NullToError(id.ToString())
          .ThenAwait(w2 =>
          {
            var p2 = w2.Principal.Payout;
            if (
              w2.Principal.Status.Status != WithdrawStatus.Processing
              || p2 == null
              || p2.Attempt != payout.Attempt
            )
              return Task.FromResult((Result<WithdrawalPrincipal>)w2.Principal);
            var attempts = p2.ReconcileAttempts + 1;
            return repo.Update(
                null,
                id,
                null,
                attempts >= MaxReconcileAttempts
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

  // Clear the strike counter after a confirmed-healthy sweep. Delegated to
  // one conditional single-column UPDATE (still Processing, same attempt) so
  // a webhook that completed or failed the withdrawal during this sweep's
  // gateway lookups is never overwritten by a stale whole-row save; never
  // changes the withdrawal's status.
  private async Task<Result<WithdrawalPrincipal>> ResetReconcileAttempts(
    Guid id,
    WithdrawalPayout payout
  )
  {
    var cleared = await repo.ClearReconcileAttempts(id, payout.Attempt);
    if (cleared.IsFailure())
      return cleared.FailureOrDefault();
    return await repo.Get(id, null).NullToError(id.ToString()).Then(w => w.Principal, Errors.MapNone);
  }

  // Card-refund reconciliation: poll each undecided fragment of the current
  // attempt at the gateway. Settlements/failures are delegated to the same
  // guarded webhook transitions (idempotent). Returns the resulting
  // principal when a decisive transition fired; otherwise null plus
  // HealthyWait — true only when EVERY undecided fragment was looked up and
  // the gateway confirmed it in flight within MaxCardRefundInFlight (caller
  // does not count the sweep), false when anything is genuinely unknown
  // (lookup failed, not found, no refund id, or in flight too long — caller
  // counts the sweep). In-flight answers are recorded on the fragment (raw
  // status, ARN) for the admin page.
  private async Task<(
    Result<WithdrawalPrincipal>? Decisive,
    bool HealthyWait
  )> ReconcileCardRefund(Guid id, WithdrawalPayout payout)
  {
    var allR = await refundRepo.ListByWithdrawal(id);
    if (allR.IsFailure())
      return (allR.FailureOrDefault(), false);
    var prefix = $"{id}-{payout.Attempt}-";
    var fragments = allR
      .SuccessOrDefault()
      .Where(f => f.RequestId.StartsWith(prefix, StringComparison.Ordinal))
      .OrderBy(f => f.RequestId, StringComparer.Ordinal)
      .ToList();

    Result<WithdrawalPrincipal>? decisive = null;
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
            && now - fragment.CreatedAt <= MaxCardRefundInFlight
          )
            healthy++;
          break;
        case PayoutOutcome.Settled:
          // the same lookup that proves settlement also carries the ARN, so
          // the sweep captures it in one call rather than costing a second
          decisive = await this.SettleRefundFragment(
            id,
            fragment.RequestId,
            fragment.AirwallexRefundId,
            payout.Attempt,
            status.AcquirerReferenceNumber
          );
          break;
        case PayoutOutcome.Failed:
          // parking is terminal for this sweep: the remaining fragments'
          // evidence keeps flowing in via webhooks or later sweeps
          return (
            await this.FailRefundFragment(
              id,
              fragment.RequestId,
              fragment.AirwallexRefundId,
              "reconciliation: gateway reports the refund terminally failed",
              payout.Attempt
            ),
            false
          );
      }
    }

    return (decisive, decisive == null && pending > 0 && healthy == pending);
  }

  // Admin only: return a parked withdrawal to Pending for another automated
  // attempt. The admin must have verified at the gateway that no live
  // transfer exists — the next approve mints a fresh request id, so
  // requeueing a withdrawal whose transfer is actually alive would double-pay.
  // For the card rail that verification is not left to the admin alone: see
  // GuardCardRequeue, which asks the gateway before anything is written.
  public async Task<Result<WithdrawalPrincipal>> Requeue(Guid id)
  {
    var read = await repo.Get(id, null).NullToError(id.ToString());
    if (read.IsFailure())
      return read.FailureOrDefault();
    var current = read.SuccessOrDefault();
    // fail fast on the wrong status before any gateway call; re-checked
    // inside the transaction below against a concurrent change
    var early = await GuardStatus(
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
      var guard = await this.GuardCardRequeue(current);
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
              GuardStatus(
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
  private async Task<Result<List<WithdrawalRefundFragment>>> GuardCardRequeue(Withdrawal w)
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

  private static bool IsParkedCardRefund(Withdrawal w) =>
    w.Principal.Record.Method == WithdrawalMethod.CardRefund
    && w.Principal.Status.Status == WithdrawStatus.RequireManualIntervention;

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
  // Unlike GuardCardRequeue, a hand refund on the dashboard is no reason to
  // refuse — it is usually exactly how the admin paid this withdrawal out.
  private async Task<Result<List<WithdrawalRefundFragment>>> GuardCardManualComplete(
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
  private async Task<Result<int>> GuardPayNowManualComplete(Withdrawal w)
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

  // Inside the Complete transaction: mark the fragments GuardCardManualComplete
  // proved dead as Failed. The guard ran outside the transaction, so the
  // fresh read must still be the parked card withdrawal it vetted, with no
  // open fragment the guard did not see — otherwise refuse and let the admin
  // retry against the new state.
  private async Task<Result<int>> ReleaseVettedFragments(
    Withdrawal w,
    List<WithdrawalRefundFragment>? vetted
  )
  {
    var parked = IsParkedCardRefund(w);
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
              return Stale($"failure event for withdrawal '{id}' in '{status}': {reason}");

            // a failure event for a superseded attempt must not release the
            // claim of the attempt currently in flight
            if (payout != null && attempt != null && attempt != payout.Attempt)
              return Stale(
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

  private static Task<Result<WithdrawalPrincipal>> Stale(string message) =>
    Task.FromResult((Result<WithdrawalPrincipal>)new StalePayoutEventException(message));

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

  // Withdrawal state machine guard: the operation may only fire from the
  // given statuses (defaults to Pending). Runs inside the surrounding
  // RepeatableRead transaction so the read cannot go stale.
  private static Task<Result<int>> GuardStatus(
    Withdrawal w,
    string operation,
    params WithdrawStatus[] allowed
  )
  {
    if (allowed.Length == 0)
      allowed = [WithdrawStatus.Pending];
    if (allowed.Contains(w.Principal.Status.Status))
      return Task.FromResult((Result<int>)0);
    var r = new InvalidWithdrawalOperationException(
      $"{operation} requires the withdrawal to be in status(es): {string.Join(", ", allowed)}",
      w.Principal.Status.Status,
      operation
    );
    return Task.FromResult((Result<int>)r);
  }
}
