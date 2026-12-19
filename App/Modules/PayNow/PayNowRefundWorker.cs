using App.StartUp.Options;
using Domain.PayNow;
using Microsoft.Extensions.Options;

namespace App.Modules.PayNow;

// Every 30 s: send the PayNow refunds that are due (only while Payment:PayNow:AutoRefundEnabled), follow the ones in
// flight to the end (always: a payout that left must be settled), and send refund emails that did not go out
public class PayNowRefundWorker(IServiceScopeFactory scopeFactory, ILogger<PayNowRefundWorker> logger) : BackgroundService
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
        if (!scope.ServiceProvider.GetRequiredService<IOptionsMonitor<PaymentOption>>().CurrentValue.PayNow.Enabled)
          continue;
        var n = await scope.ServiceProvider.GetRequiredService<IPayNowRefundService>().Sweep(50);
        if (n > 0)
          logger.LogInformation("PayNow refund sweep moved {Count} refund(s)", n);
      }
      catch (Exception e) when (e is not OperationCanceledException)
      {
        logger.LogError(e, "PayNow refund sweep failed; retrying next tick");
      }
    } while (await timer.WaitForNextTickAsync(stoppingToken));
  }
}
