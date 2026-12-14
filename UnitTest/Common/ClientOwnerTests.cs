using App.StartUp.Lifecycle;
using App.StartUp.Services;
using FluentAssertions;

namespace UnitTest.Common;

// ZINC-04 / R7-01: ownership is atomic with start; independent closers all run
public class ClientOwnerTests
{
  private sealed class Fake : IAsyncDisposable
  {
    public int Disposed;

    public ValueTask DisposeAsync()
    {
      Interlocked.Increment(ref this.Disposed);
      return ValueTask.CompletedTask;
    }
  }

  private sealed class Factory
  {
    public List<Fake> Started { get; } = [];

    public Task<Fake> Connect()
    {
      var f = new Fake();
      lock (this.Started)
        this.Started.Add(f);
      return Task.FromResult(f);
    }
  }

  [Fact]
  public async Task Every_client_that_ever_started_is_closed_under_concurrent_acquire_swap_and_shutdown()
  {
    for (var round = 0; round < 200; round++)
    {
      var factory = new Factory();
      var owner = new ClientOwner<Fake>(factory.Connect, TimeSpan.Zero);
      var workers = Enumerable
        .Range(0, 8)
        .Select(i => Task.Run(async () =>
        {
          for (var n = 0; n < 20; n++)
          {
            try
            {
              if (i % 2 == 0)
                await owner.Acquire();
              else
                owner.Replace();
            }
            catch (ObjectDisposedException) { }
          }
        }))
        .ToArray();
      await Task.Delay(1);
      await owner.CloseAsync(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1));
      await Task.WhenAll(workers);

      // nothing started after close, and nothing started was left open
      int startedAtClose;
      lock (factory.Started)
        startedAtClose = factory.Started.Count;
      await Task.Delay(5);
      lock (factory.Started)
      {
        factory.Started.Count.Should().Be(startedAtClose, "no client may start after close");
        factory.Started.Should().OnlyContain(c => c.Disposed == 1, "round " + round);
      }
    }
  }

  [Fact]
  public async Task A_client_acquired_just_before_a_swap_is_owned_and_retired()
  {
    var factory = new Factory();
    var owner = new ClientOwner<Fake>(factory.Connect, TimeSpan.Zero);
    await owner.Acquire();
    owner.Replace();
    await owner.CloseAsync(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    factory.Started.Should().ContainSingle().Which.Disposed.Should().Be(1);
  }

  [Fact]
  public async Task Closers_RunAll_continues_after_a_failure_and_reports_all()
  {
    var ran = new List<string>();
    var act = () => Closers.RunAll(
      () => { ran.Add("accelerator"); throw new InvalidOperationException("accelerator close incomplete"); },
      () => { ran.Add("signalling"); return Task.CompletedTask; },
      () => { ran.Add("host"); throw new TimeoutException("host"); }
    );
    var ex = (await act.Should().ThrowAsync<AggregateException>()).Which;
    ran.Should().Equal("accelerator", "signalling", "host");
    ex.InnerExceptions.Should().HaveCount(2);
  }

  [Fact]
  public async Task Closers_RunAll_is_silent_when_everything_closes()
  {
    var act = () => Closers.RunAll(() => Task.CompletedTask, () => Task.CompletedTask);
    await act.Should().NotThrowAsync();
  }
}
