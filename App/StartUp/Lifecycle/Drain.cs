using Microsoft.Extensions.Hosting;

namespace App.StartUp.Lifecycle;

// ZINC-04 / diene-corpus concepts/cache-and-drain.md §2 "Smooth rolling deploys".
// On SIGTERM: report not-ready and keep serving 5 s with `Connection: close`
// -> stop accepting -> wait for in-flight requests (at most 5 s) -> close the
// DB pool -> close the cache client -> exit 0.

public sealed class DrainState
{
  private volatile bool draining;

  public bool Draining => this.draining;

  public void BeginDrain() => this.draining = true;
}

// Replaces the default ConsoleLifetime so the app (not the host) owns SIGTERM.
public sealed class NoopHostLifetime : IHostLifetime
{
  public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

  public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

// Pod budget: 3 s preStop + 18 s grace. 5 s serving + 5 s in-flight leaves 8 s
// for the connection closes; they share ONE deadline (CloseBudget).
public sealed record DrainTimings(
  TimeSpan ServeWindow,
  TimeSpan InFlightTimeout,
  TimeSpan CloseBudget
)
{
  public static DrainTimings Default { get; } =
    new(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(4));
}

public sealed class ShutdownSequence(
  DrainState state,
  DrainTimings timings,
  Func<CancellationToken, Task> stopServer,
  Func<Task> closeDatabase,
  Func<Task> closeCache,
  Func<TimeSpan, Task>? delay = null
)
{
  private readonly Func<TimeSpan, Task> wait = delay ?? (t => Task.Delay(t));

  // returns the process exit code: 0 on a clean drain, 1 if a step failed or
  // timed out. A failing stop never skips the connection closes, and the DB and
  // cache closes run under one shared deadline.
  public async Task<int> RunAsync()
  {
    var failed = false;

    // 1. not-ready; keep serving with Connection: close so clients leave
    state.BeginDrain();
    await this.wait(timings.ServeWindow);

    // 2. stop accepting, wait (bounded) for in-flight requests
    try
    {
      using var cts = new CancellationTokenSource(timings.InFlightTimeout);
      await stopServer(cts.Token);
    }
    catch (OperationCanceledException) { }
    catch (Exception)
    {
      failed = true;
    }
    finally
    {
      // 3. close the DB pool (sends Postgres Terminate), then the cache client
      using var deadline = new CancellationTokenSource(timings.CloseBudget);
      failed |= !await Close(closeDatabase, deadline.Token);
      failed |= !await Close(closeCache, deadline.Token);
    }

    return failed ? 1 : 0;
  }

  private static async Task<bool> Close(Func<Task> close, CancellationToken deadline)
  {
    try
    {
      // Task.Run: a close that blocks synchronously before its first await
      // (ClearAllPools, Dispose) must not hold the caller past the deadline
      await Task.Run(close, CancellationToken.None).WaitAsync(deadline);
      return true;
    }
    catch (Exception)
    {
      return false;
    }
  }
}

// Exit codes of the migration Job (128 + signal number, as a shell reports a signal exit).
public static class MigrationExitCodes
{
  public const int Sigterm = 143;
}
