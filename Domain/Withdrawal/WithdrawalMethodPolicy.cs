using CSharp_Result;
using Domain.Exceptions;
using WalletAggregate = Domain.Wallet.Wallet;

namespace Domain.Withdrawal;

// Decides whether a NEW withdrawal may use the requested rail, from the
// admin-configured withdrawal settings.
public interface IWithdrawalMethodPolicy
{
  Task<Result<WalletAggregate>> Guard(
    WalletAggregate w,
    WithdrawalRecord record,
    int refundWindowDays
  );
}

public class WithdrawalMethodPolicy(
  IWithdrawalSettingsRepository settingsRepo,
  IRefundablePoolReader pool
) : IWithdrawalMethodPolicy
{
  // Method policy for NEW withdrawals, from the admin-configured settings
  // (defaults when never configured): CardRefund requires the rail to be
  // enabled; PayNow is accepted when Enabled, or under FallbackOnly only
  // when the refundable pool cannot cover the requested amount (the pool is
  // computed once, only when FallbackOnly makes it relevant). Rejections are
  // distinguishable invalid-operation errors so the UI can explain why.
  public async Task<Result<WalletAggregate>> Guard(
    WalletAggregate w,
    WithdrawalRecord record,
    int refundWindowDays
  )
  {
    var settingsR = await settingsRepo.GetCurrent();
    if (settingsR.IsFailure())
      return settingsR.FailureOrDefault();
    var settings = settingsR.SuccessOrDefault()?.Record ?? WithdrawalSettingsRecord.Default;

    if (record.Method == WithdrawalMethod.CardRefund)
    {
      if (!settings.CardRefundEnabled)
        return new InvalidWithdrawalOperationException(
          "Card-refund withdrawals are currently disabled — use PayNow instead",
          WithdrawStatus.Pending,
          WithdrawalOperations.Create
        );
      return w;
    }

    switch (settings.PayNowMode)
    {
      case PayNowMode.Enabled:
        return w;
      case PayNowMode.Disabled:
        return new InvalidWithdrawalOperationException(
          "PayNow withdrawals are currently disabled — use a card refund instead",
          WithdrawStatus.Pending,
          WithdrawalOperations.Create
        );
      default:
        // FallbackOnly: PayNow only carries what the card rail cannot cover
        var poolR = await pool.Compute(w.Principal.Id, refundWindowDays);
        if (poolR.IsFailure())
          return poolR.FailureOrDefault();
        var available = poolR.SuccessOrDefault().Sum(x => x.Refundable);
        if (available < record.Amount)
          return w;
        return new InvalidWithdrawalOperationException(
          $"A card refund can cover this amount (refundable pool SGD {available:0.00}) — PayNow is available only as a fallback when card refunds cannot cover the withdrawal",
          WithdrawStatus.Pending,
          WithdrawalOperations.Create
        );
    }
  }
}
