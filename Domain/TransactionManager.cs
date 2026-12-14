using CSharp_Result;

namespace Domain;

public interface ITransactionManager
{
  Task<Result<T>> Start<T>(Func<Task<Result<T>>> func);

  // Lock-based workflows must see rows committed while waiting for a lock.
  Task<Result<T>> StartReadCommitted<T>(Func<Task<Result<T>>> func) => this.Start(func);
}
