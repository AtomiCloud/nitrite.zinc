using Domain.User;

namespace App.Modules.Bookings;

// carries out (and retries) the ticket-PDF deletions that were committed with a PDPA erasure
public class TicketDeletionWorker(IServiceScopeFactory scopeFactory, ILogger<TicketDeletionWorker> logger)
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
        var n = await scope.ServiceProvider.GetRequiredService<ITicketDeletionJobs>().Drain(100, stoppingToken);
        if (n > 0)
          logger.LogInformation("Removed {Count} ticket object(s) of erased users", n);
      }
      catch (Exception e) when (e is not OperationCanceledException)
      {
        logger.LogError(e, "Ticket deletion run failed; retrying next tick");
      }
    } while (await timer.WaitForNextTickAsync(stoppingToken));
  }
}
