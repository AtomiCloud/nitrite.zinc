using Domain.User;

namespace App.Modules.Users;

// carries out (and retries, with back-off kept per job) the Logto account deletions that were
// committed with a PDPA erasure. A no-op while LogtoUserDeletion:Enabled is false.
public class LogtoUserDeletionWorker(IServiceScopeFactory scopeFactory, ILogger<LogtoUserDeletionWorker> logger)
  : BackgroundService
{
  public static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    await Task.Yield();
    using var timer = new PeriodicTimer(Interval);
    do
    {
      try
      {
        await using var scope = scopeFactory.CreateAsyncScope();
        var n = await scope.ServiceProvider.GetRequiredService<ILogtoUserDeletionJobs>().Drain(50, stoppingToken);
        if (n > 0)
          logger.LogInformation("Deleted {Count} Logto account(s) of erased users", n);
      }
      catch (Exception e) when (e is not OperationCanceledException)
      {
        logger.LogError("Logto user deletion run failed ({Type}); retrying next tick", e.GetType().Name);
      }
    } while (await timer.WaitForNextTickAsync(stoppingToken));
  }
}
