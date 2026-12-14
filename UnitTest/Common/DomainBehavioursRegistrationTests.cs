using App.Modules;
using Domain.Payment;
using Domain.Withdrawal;
using Microsoft.Extensions.DependencyInjection;

namespace UnitTest.Common;

// The extracted behaviour services must be resolvable, or PaymentService and
// WithdrawalService cannot be constructed at runtime.
public class DomainBehavioursRegistrationTests
{
  public sealed class Contracts : TheoryData<Type, Type>
  {
    public Contracts()
    {
      this.Add(typeof(IDepositFeeCharger), typeof(DepositFeeCharger));
      this.Add(typeof(IRefundablePoolReader), typeof(RefundablePoolReader));
      this.Add(typeof(IWithdrawalMethodPolicy), typeof(WithdrawalMethodPolicy));
      this.Add(typeof(ICardRefundApprover), typeof(CardRefundApprover));
      this.Add(typeof(IWithdrawalReserve), typeof(WithdrawalReserve));
      this.Add(typeof(IWithdrawalStateGuard), typeof(WithdrawalStateGuard));
      this.Add(typeof(IManualSettlementGuard), typeof(ManualSettlementGuard));
      this.Add(typeof(IPayoutReconciler), typeof(PayoutReconciler));
    }
  }

  [Theory]
  [ClassData(typeof(Contracts))]
  public void Each_extracted_behaviour_is_registered_as_a_scoped_service(
    Type contract,
    Type implementation
  )
  {
    var services = new ServiceCollection();

    services.AddDomainBehaviours();

    services.Should().Contain(d => d.ServiceType == contract && d.Lifetime == ServiceLifetime.Scoped);
    implementation.GetInterfaces().Should().Contain(contract);
  }
}
