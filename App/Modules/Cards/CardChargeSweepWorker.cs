using Domain.Card;

namespace App.Modules.Cards;

// Crash safety for card authorisations: a charge left in Authorizing (the process died
// between the gateway call and recording the result) is promoted to Unknown, so it keeps
// the booking out of the queue and the WP6 reconciler can settle it against the gateway.
public class CardChargeSweepWorker(
  IServiceScopeFactory scopeFactory,
  TimeProvider clock,
  ILogger<CardChargeSweepWorker> logger
) : BackgroundService
{
  public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    await Task.Yield();
    using var timer = new PeriodicTimer(Interval);
    do
    {
      try
      {
        await using var scope = scopeFactory.CreateAsyncScope();
        var charges = scope.ServiceProvider.GetRequiredService<ICardChargeRepository>();
        var settings = scope.ServiceProvider.GetRequiredService<CardSettings>();
        // well past the gateway deadline, so a live request is never promoted
        var cutoff = clock.GetUtcNow().UtcDateTime - TimeSpan.FromSeconds(settings.AuthTimeoutSeconds * 3 + 60);
        var n = await charges.PromoteStaleAuthorizing(cutoff);
        if (n.IsSuccess() && n.SuccessOrDefault() > 0)
          logger.LogWarning("{Count} stale Authorizing card charge(s) marked Unknown", n.SuccessOrDefault());
        // then settle every Unknown / orphaned hold against the gateway: a FINAL state, not a guess
        var reconciler = scope.ServiceProvider.GetRequiredService<CardChargeReconciler>();
        var rep = await reconciler.Run(clock.GetUtcNow().UtcDateTime - TimeSpan.FromMinutes(2), 50, stoppingToken);
        if (rep.Voided > 0)
          logger.LogWarning("{Count} unresolved card hold(s) released", rep.Voided);
        // a ticket was delivered but the capture did not finish (crash / outage): same request id, retried
        var settlement = scope.ServiceProvider.GetRequiredService<ICardSettlement>();
        var captured = await settlement.RetryCaptures(clock.GetUtcNow().UtcDateTime - TimeSpan.FromMinutes(1), 50, stoppingToken);
        if (captured > 0)
          logger.LogInformation("{Count} pending card capture(s) finished", captured);
        // authorisations claimed for voiding that the gateway has not confirmed cancelled yet
        var voided = await settlement.RetryVoids(clock.GetUtcNow().UtcDateTime - TimeSpan.FromMinutes(1), 50, stoppingToken);
        if (voided > 0)
          logger.LogInformation("{Count} claimed card void(s) finished", voided);
        // holds still open behind a capture the card refused
        var released = await settlement.RetryReleases(clock.GetUtcNow().UtcDateTime - TimeSpan.FromMinutes(1), 50, stoppingToken);
        if (released > 0)
          logger.LogInformation("{Count} hold(s) behind a refused capture released", released);
        // cancellations tin has not confirmed yet (the request is durable: a crash or a lost queue never strands one)
        var bookings = scope.ServiceProvider.GetRequiredService<Domain.Booking.IBookingService>();
        var republished = await bookings.RepublishCancellations(clock.GetUtcNow().UtcDateTime - TimeSpan.FromMinutes(2));
        if (republished > 0)
          logger.LogWarning("{Count} unconfirmed KTMB cancellation(s) published to tin again", republished);
        // refunds KTMB confirmed but the gateway has not yet accepted / settled (CARD-V1 section 2.8)
        var refunds = scope.ServiceProvider.GetRequiredService<ICardRefunds>();
        var finished = await refunds.RetryOpen(clock.GetUtcNow().UtcDateTime - TimeSpan.FromMinutes(1));
        if (finished > 0)
          logger.LogInformation("{Count} card refund(s) moved on", finished);
      }
      catch (Exception e) when (e is not OperationCanceledException)
      {
        logger.LogError(e, "Card charge sweep failed; retrying next tick");
      }
    } while (await timer.WaitForNextTickAsync(stoppingToken));
  }
}
