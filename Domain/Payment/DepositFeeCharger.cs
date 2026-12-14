using CSharp_Result;
using Domain.Transaction;
using Domain.Wallet;

namespace Domain.Payment;

// Collects the deposit fee for a captured payment, once the deposit itself is
// booked. Its own contract so the fee rule can be exercised without the
// payment-completion workflow around it.
public interface IDepositFeeCharger
{
  Task<Result<Payment>> Charge(Payment x);
}

public class DepositFeeCharger(
  IWalletRepository walletRepo,
  ITransactionRepository transactionRepo,
  ITransactionGenerator generator,
  IFeeCalculator feeCalculator
) : IDepositFeeCharger
{
  // The full captured amount is deposited first, then the deposit fee (if one
  // is configured — the default is zero) is collected out of Usable into the
  // fee account as its own ledger row. The fee is capped at the amount, so
  // the collect can never overdraw what was just deposited.
  public Task<Result<Payment>> Charge(Payment x)
  {
    return feeCalculator
      .Compute(FeeType.Deposit, x.Principal.Record.CapturedAmount)
      .ThenAwait(async fee =>
      {
        if (fee <= 0)
          return (Result<Payment>)x;
        return await walletRepo
          .Collect(x.Wallet.Id, fee)
          .NullToError(x.Wallet.Id.ToString())
          // no paymentId here: Transactions.PaymentId is UNIQUE and the
          // Deposit ledger row already claims it — linking the fee row too
          // would violate the index and roll back every fee-charging deposit
          .ThenAwait(_ =>
            transactionRepo.Create(x.Wallet.Id, generator.DepositFeeCharge(x.Principal, fee))
          )
          .Then(_ => x, Errors.MapNone);
      });
  }
}
