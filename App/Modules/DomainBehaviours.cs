using App.StartUp.Services;
using Domain.Payment;
using Domain.Withdrawal;

namespace App.Modules;

// The focused behaviour services that were extracted from the large payment
// and withdrawal services (one reason to change each). DomainServices calls
// this next to the services that depend on them.
public static class DomainBehaviours
{
  public static IServiceCollection AddDomainBehaviours(this IServiceCollection s)
  {
    // Payment: deposit fee collection
    s.AddScoped<IDepositFeeCharger, DepositFeeCharger>().AutoTrace<IDepositFeeCharger>();

    // Withdrawal: refundable pool, rail policy, card-refund approval, reserve accounting
    s.AddScoped<IRefundablePoolReader, RefundablePoolReader>().AutoTrace<IRefundablePoolReader>();

    s.AddScoped<IWithdrawalMethodPolicy, WithdrawalMethodPolicy>()
      .AutoTrace<IWithdrawalMethodPolicy>();

    s.AddScoped<ICardRefundApprover, CardRefundApprover>().AutoTrace<ICardRefundApprover>();

    s.AddScoped<IWithdrawalReserve, WithdrawalReserve>().AutoTrace<IWithdrawalReserve>();

    // Withdrawal: state-machine guards, manual-settlement money safety,
    // payout reconciliation sweeps
    s.AddScoped<IWithdrawalStateGuard, WithdrawalStateGuard>().AutoTrace<IWithdrawalStateGuard>();

    s.AddScoped<IManualSettlementGuard, ManualSettlementGuard>()
      .AutoTrace<IManualSettlementGuard>();

    s.AddScoped<IPayoutReconciler, PayoutReconciler>().AutoTrace<IPayoutReconciler>();

    return s;
  }
}
