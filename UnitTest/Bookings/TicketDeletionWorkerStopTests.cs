using App.Modules.Bookings;
using CSharp_Result;
using Domain.User;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace UnitTest.Bookings;

// ZINC-R9-02 (ticket deletion): host stop reaches the drain, so it starts no further storage effects
public class TicketDeletionWorkerStopTests
{
  private sealed class Jobs : ITicketDeletionJobs
  {
    public readonly TaskCompletionSource Started = new();
    public CancellationToken Seen;
    public bool Cancelled;

    public Task<Result<Unit>> Enqueue(string[] keys) => throw new NotImplementedException();

    public Task<Result<Unit>> EnqueueOrphanCandidate(string key, TimeSpan grace) => throw new NotImplementedException();

    public async Task<int> Drain(int limit, CancellationToken ct = default)
    {
      this.Seen = ct;
      this.Started.TrySetResult();
      try
      {
        await Task.Delay(Timeout.Infinite, ct);
      }
      catch (OperationCanceledException)
      {
        this.Cancelled = true;
        throw;
      }
      return 0;
    }
  }

  [Fact]
  public async Task StopAsync_cancels_the_in_flight_drain()
  {
    // Arrange
    var jobs = new Jobs();
    var services = new ServiceCollection().AddSingleton<ITicketDeletionJobs>(jobs).BuildServiceProvider();
    var worker = new TicketDeletionWorker(
      services.GetRequiredService<IServiceScopeFactory>(),
      NullLogger<TicketDeletionWorker>.Instance
    );
    await worker.StartAsync(CancellationToken.None);
    await jobs.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

    // Act
    await worker.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

    // Assert
    jobs.Cancelled.Should().BeTrue("the stop token reached the drain");
    jobs.Seen.CanBeCanceled.Should().BeTrue();
  }
}
