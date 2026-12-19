using App.StartUp.Options;
using Domain.PayNow;
using Microsoft.Extensions.Options;

namespace App.Modules.PayNow;

// Every 30 s: expire unpaid PayNow orders (cancel at the gateway first), re-read open orders whose webhook may be
// lost, and send receipts the paid path could not
public class PayNowOrderSweepWorker(
  IServiceScopeFactory scopeFactory,
  ILogger<PayNowOrderSweepWorker> logger
) : BackgroundService
{
  public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    await Task.Yield();
    using var timer = new PeriodicTimer(Interval);
    do
    {
      try
      {
        await using var scope = scopeFactory.CreateAsyncScope();
        // off = no PayNow orders can exist that need it (and none are polled at the gateway)
        if (!scope.ServiceProvider.GetRequiredService<IOptionsMonitor<PaymentOption>>().CurrentValue.PayNow.Enabled)
          continue;
        var orders = scope.ServiceProvider.GetRequiredService<IPayNowOrderService>();
        var n = await orders.Sweep(50);
        if (n > 0)
          logger.LogInformation("PayNow sweep moved {Count} open order(s)", n);
      }
      catch (Exception e) when (e is not OperationCanceledException)
      {
        logger.LogError(e, "PayNow order sweep failed; retrying next tick");
      }
    } while (await timer.WaitForNextTickAsync(stoppingToken));
  }
}
