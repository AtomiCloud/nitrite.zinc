using CSharp_Result;
using Domain.Transaction;
using Domain.Wallet;

namespace Domain.Withdrawal;

// Reserve accounting for a withdrawal: moves the reserved amount out of the
// wallet and books the payout and fee ledger rows.
public interface IWithdrawalReserve
{
  Task<Result<Withdrawal>> Collect(Withdrawal w, decimal fee);
}

public class WithdrawalReserve(
  IWalletRepository walletRepo,
  ITransactionRepository transactionRepository,
  ITransactionGenerator generator
) : IWithdrawalReserve
{
  // Collects the full reserved amount: net to SnatcherSeal (paid out to the
  // user) and fee to the withdrawal-fee account, as two ledger transactions.
  // A disabled fee (0) books only the payout: a "SGD 0.00 fee charged" row
  // would contradict the fee being hidden everywhere else.
  public Task<Result<Withdrawal>> Collect(Withdrawal w, decimal fee)
  {
    return walletRepo
      .Withdraw(w.Wallet.Id, w.Principal.Record.Amount)
      .NullToError(w.Wallet.Id.ToString())
      .ThenAwait(_ =>
        transactionRepository.Create(
          w.Wallet.Id,
          generator.CompleteWithdrawalRequest(w.Principal.Record, fee)
        )
      )
      .ThenAwait(t =>
        fee > 0
          ? transactionRepository.Create(
            w.Wallet.Id,
            generator.WithdrawalFeeCharge(w.Principal.Record, fee)
          )
          : Task.FromResult((Result<TransactionPrincipal>)t)
      )
      .Then(_ => w, Errors.MapNone);
  }
}
