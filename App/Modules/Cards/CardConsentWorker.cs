using Domain.Card;

namespace App.Modules.Cards;

// Delivers consent revocations that never reached the gateway (an outage, a crash
// after the local commit). The jobs live in the database, so nothing is lost.
public class CardConsentWorker(IServiceScopeFactory scopeFactory, ILogger<CardConsentWorker> logger)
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
        var cards = scope.ServiceProvider.GetRequiredService<ICardService>();
        var n = await cards.DrainConsentDisables(50, stoppingToken);
        if (n > 0)
          logger.LogInformation("Revoked {Count} saved-card consent(s) at the gateway", n);
      }
      catch (Exception e) when (e is not OperationCanceledException)
      {
        logger.LogError(e, "Consent revocation run failed; retrying next tick");
      }
    } while (await timer.WaitForNextTickAsync(stoppingToken));
  }
}
