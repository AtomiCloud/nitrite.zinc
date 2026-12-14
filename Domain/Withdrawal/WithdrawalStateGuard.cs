using CSharp_Result;
using Domain.Exceptions;

namespace Domain.Withdrawal;

// The withdrawal state machine's guards: which statuses an operation may fire
// from, whether a withdrawal is a parked card refund, and how a stale event is
// reported. Extracted from the withdrawal workflow so each rule can be
// exercised on its own.
public interface IWithdrawalStateGuard
{
  // Withdrawal state machine guard: the operation may only fire from the
  // given statuses (defaults to Pending). Runs inside the surrounding
  // RepeatableRead transaction so the read cannot go stale.
  Task<Result<int>> Require(Withdrawal w, string operation, params WithdrawStatus[] allowed);

  // a card-refund withdrawal parked for a human (RequireManualIntervention)
  bool IsParkedCardRefund(Withdrawal w);

  // a webhook / sweep event that no longer matches the withdrawal's state
  Task<Result<WithdrawalPrincipal>> Stale(string message);
}

public class WithdrawalStateGuard : IWithdrawalStateGuard
{
  public Task<Result<int>> Require(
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

  public bool IsParkedCardRefund(Withdrawal w) =>
    w.Principal.Record.Method == WithdrawalMethod.CardRefund
    && w.Principal.Status.Status == WithdrawStatus.RequireManualIntervention;

  public Task<Result<WithdrawalPrincipal>> Stale(string message) =>
    Task.FromResult((Result<WithdrawalPrincipal>)new StalePayoutEventException(message));
}
