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

public sealed record DrainTimings(TimeSpan ServeWindow, TimeSpan InFlightTimeout)
{
  public static DrainTimings Default { get; } = new(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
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

  // returns the process exit code (0 on a clean drain)
  public async Task<int> RunAsync()
  {
    // 1. not-ready; keep serving with Connection: close so clients leave
    state.BeginDrain();
    await this.wait(timings.ServeWindow);

    // 2. stop accepting, wait (bounded) for in-flight requests
    using var cts = new CancellationTokenSource(timings.InFlightTimeout);
    try
    {
      await stopServer(cts.Token);
    }
    catch (OperationCanceledException) { }

    // 3. close DB pool (sends Postgres Terminate), then cache client
    await closeDatabase();
    await closeCache();
    return 0;
  }
}

// Exit codes of the migration Job (128 + signal number, as a shell reports a signal exit).
public static class MigrationExitCodes
{
  public const int Sigterm = 143;
}
