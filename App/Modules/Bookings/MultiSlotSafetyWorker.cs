using App.StartUp.Options;
using Microsoft.Extensions.Options;

namespace App.Modules.Bookings;

// Runs the multi-slot safety sweep (fence resolution, unreconciled markers, party pins, passport-key retention and
// keying) every Booking:SafetySweepMinutes. Independent of the refund job (multi-slot plan §4.4: until the sweep
// stamps, the pin and the guard hold even if members were already refunded). Safe on every replica: each booking is
// handled under its own lock and every step is idempotent.
public class MultiSlotSafetyWorker(
  IServiceScopeFactory scopeFactory,
  IOptions<BookingOption> options,
  TimeProvider time,
  ILogger<MultiSlotSafetyWorker> logger
) : BackgroundService
{
  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    if (stoppingToken.IsCancellationRequested)
      return;
    await Task.Yield();
    using var timer = new PeriodicTimer(TimeSpan.FromMinutes(options.Value.SafetySweepMinutes));
    do
    {
      if (stoppingToken.IsCancellationRequested)
        break;
      try
      {
        await using var scope = scopeFactory.CreateAsyncScope();
        var r = await scope.ServiceProvider.GetRequiredService<MultiSlotSafetyService>().Sweep(time.GetUtcNow(), stoppingToken);
        if (r.FencesResolved + r.Reconciled + r.PinsChanged + r.KeysCleared + r.Keyed > 0)
          logger.LogInformation(
            "Multi-slot sweep: {Fences} fence(s) resolved, {Reconciled} reconciled, {Pins} pin(s) changed, {Cleared} key(s) cleared, {Keyed} keyed",
            r.FencesResolved,
            r.Reconciled,
            r.PinsChanged,
            r.KeysCleared,
            r.Keyed
          );
      }
      catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
      {
        break;
      }
      catch (Exception e) when (e is not OperationCanceledException)
      {
        logger.LogError(e, "Multi-slot safety sweep failed; retrying next tick");
      }
    } while (await timer.WaitForNextTickAsync(stoppingToken));
  }
}
