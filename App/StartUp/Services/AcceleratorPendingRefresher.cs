namespace App.StartUp.Services;

// Drives repair discovery for a RUNNING pod: every second it asks the accelerator to
// adopt pending invalidations written by other pods and to replay them, entirely off
// the request path (cache-and-drain.md §1: epoch poll every 1 s).
public sealed class AcceleratorPendingRefresher(AcceleratorCache cache, ILogger<AcceleratorPendingRefresher> logger)
  : BackgroundService
{
  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    using var timer = new PeriodicTimer(AcceleratorCache.EpochPoll);
    try
    {
      while (await timer.WaitForNextTickAsync(stoppingToken))
      {
        try
        {
          await cache.RefreshShared(stoppingToken);
        }
        catch (Exception e)
        {
          logger.LogWarning(e, "Accelerator repair refresh failed; retrying next tick");
        }
      }
    }
    catch (OperationCanceledException) { }
  }
}
