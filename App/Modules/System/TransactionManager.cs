using System.Transactions;
using CSharp_Result;
using Domain;

namespace App.Modules.System;

public class TransactionManager(ILogger<TransactionManager> logger) : ITransactionManager
{
  public Task<Result<T>> Start<T>(Func<Task<Result<T>>> func) =>
    this.Run(func, IsolationLevel.RepeatableRead);

  public Task<Result<T>> StartReadCommitted<T>(Func<Task<Result<T>>> func) =>
    this.Run(func, IsolationLevel.ReadCommitted);

  private async Task<Result<T>> Run<T>(Func<Task<Result<T>>> func, IsolationLevel isolation)
  {
    using var scope = new TransactionScope(
      TransactionScopeOption.Required,
      new TransactionOptions() { IsolationLevel = isolation },
      TransactionScopeAsyncFlowOption.Enabled
    );
    var r = await func();
    if (r.IsSuccess())
    {
      // force eval
      var s = r.Get();
      scope.Complete();
      return s;
    }

    var e = r.FailureOrDefault();
    logger.LogError(e, "Transaction failed");
    return e;
  }
}
