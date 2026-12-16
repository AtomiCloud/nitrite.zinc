using App.StartUp.Lifecycle;
using FluentAssertions;

namespace UnitTest.Common;

// ZINC-04: not-ready + serve 5 s -> bounded stop -> DB pool -> cache -> exit 0
public class ShutdownSequenceTests
{
  [Fact]
  public async Task RunsTheSequenceInOrder_AndExitsZero()
  {
    var log = new List<string>();
    var state = new DrainState();
    var seq = new ShutdownSequence(
      state,
      new DrainTimings(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(4)),
      _ =>
      {
        log.Add($"stop(draining={state.Draining})");
        return Task.CompletedTask;
      },
      () =>
      {
        log.Add("db");
        return Task.CompletedTask;
      },
      () =>
      {
        log.Add("cache");
        return Task.CompletedTask;
      },
      t =>
      {
        log.Add($"wait({t.TotalSeconds})");
        return Task.CompletedTask;
      }
    );

    state.Draining.Should().BeFalse();
    var code = await seq.RunAsync();

    code.Should().Be(0);
    log.Should().Equal("wait(5)", "stop(draining=True)", "db", "cache");
  }

  [Fact]
  public async Task StillClosesConnections_WhenInFlightDrainTimesOut()
  {
    var log = new List<string>();
    var seq = new ShutdownSequence(
      new DrainState(),
      new DrainTimings(TimeSpan.Zero, TimeSpan.FromMilliseconds(20), TimeSpan.FromSeconds(1)),
      async ct => await Task.Delay(Timeout.Infinite, ct),
      () =>
      {
        log.Add("db");
        return Task.CompletedTask;
      },
      () =>
      {
        log.Add("cache");
        return Task.CompletedTask;
      }
    );

    (await seq.RunAsync()).Should().Be(1, "an in-flight drain timeout is incomplete");
    log.Should().Equal("db", "cache");
  }

  [Fact]
  public async Task AStopFailure_StillClosesBothConnections_AndExitsNonZero()
  {
    var log = new List<string>();
    var seq = new ShutdownSequence(
      new DrainState(),
      new DrainTimings(TimeSpan.Zero, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)),
      _ => throw new InvalidOperationException("boom"),
      () => { log.Add("db"); return Task.CompletedTask; },
      () => { log.Add("cache"); return Task.CompletedTask; }
    );

    (await seq.RunAsync()).Should().Be(1);
    log.Should().Equal("db", "cache");
  }

  [Fact]
  public async Task AHangingDbClose_DoesNotStartTheCacheCloseConcurrently_AndIsIncomplete()
  {
    var log = new List<string>();
    var seq = new ShutdownSequence(
      new DrainState(),
      new DrainTimings(TimeSpan.Zero, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(100)),
      _ => Task.CompletedTask,
      () => Task.Delay(Timeout.Infinite),
      () => { log.Add("cache"); return Task.CompletedTask; }
    );

    var sw = System.Diagnostics.Stopwatch.StartNew();
    (await seq.RunAsync()).Should().Be(1);
    sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2));
    await Task.Delay(200);
    log.Should().BeEmpty("the cache close must not start while the DB close is still running");
  }

  [Fact]
  public async Task ASynchronouslyBlockingClose_IsStillBoundedByTheDeadline()
  {
    var seq = new ShutdownSequence(
      new DrainState(),
      new DrainTimings(TimeSpan.Zero, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(100)),
      _ => Task.CompletedTask,
      () =>
      {
        Thread.Sleep(3000); // blocks BEFORE returning a task, like a sync Dispose
        return Task.CompletedTask;
      },
      () => Task.CompletedTask
    );

    var sw = System.Diagnostics.Stopwatch.StartNew();
    (await seq.RunAsync()).Should().Be(1);
    sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2)); // the close blocks for 3 s: bounded means well under that, however slow the runner
  }

  [Fact]
  public async Task AServerStopTimeout_IsAnIncompleteDrain_ButStillClosesConnections()
  {
    var log = new List<string>();
    var seq = new ShutdownSequence(
      new DrainState(),
      new DrainTimings(TimeSpan.Zero, TimeSpan.FromMilliseconds(20), TimeSpan.FromSeconds(1)),
      async ct => await Task.Delay(Timeout.Infinite, ct),
      () => { log.Add("db"); return Task.CompletedTask; },
      () => { log.Add("cache"); return Task.CompletedTask; }
    );

    (await seq.RunAsync()).Should().Be(1);
    log.Should().Equal("db", "cache");
  }

  [Fact]
  public async Task AServerStopThatIgnoresItsToken_IsStillCutOffAtTheInFlightTimeout()
  {
    var seq = new ShutdownSequence(
      new DrainState(),
      new DrainTimings(TimeSpan.Zero, TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1)),
      _ => Task.Delay(Timeout.Infinite), // never observes cancellation
      () => Task.CompletedTask,
      () => Task.CompletedTask
    );
    var sw = System.Diagnostics.Stopwatch.StartNew();
    (await seq.RunAsync()).Should().Be(1);
    sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2));
  }

  private sealed class Probe : IAsyncDisposable
  {
    public int Disposed { get; private set; }

    public ValueTask DisposeAsync()
    {
      this.Disposed++;
      return ValueTask.CompletedTask;
    }
  }

  [Fact]
  public async Task AClientThatFinishesOpeningBeforeTheWaitIsClosedNow()
  {
    var probe = new Probe();
    await App.StartUp.Services.DeferredClose.Close(Task.FromResult<IAsyncDisposable>(probe), TimeSpan.FromSeconds(1));
    probe.Disposed.Should().Be(1);
  }

  [Fact]
  public async Task AClientStillOpeningAtShutdownIsClosedTheMomentItOpens_NotLeaked()
  {
    var opening = new TaskCompletionSource<IAsyncDisposable>();
    var probe = new Probe();
    (await App.StartUp.Services.DeferredClose.Close(opening.Task, TimeSpan.FromMilliseconds(50)))
      .Should().Be(App.StartUp.Services.CloseOutcome.Deferred, "the close is reported incomplete");
    probe.Disposed.Should().Be(0, "still opening: nothing to close yet, and the close did not hang");
    opening.SetResult(probe);
    await Task.Delay(100);
    probe.Disposed.Should().Be(1, "closed as soon as it finished opening");
  }

  [Fact]
  public async Task AClientWhoseConnectFailedNeedsNoClose()
  {
    var opening = new TaskCompletionSource<IAsyncDisposable>();
    opening.SetException(new InvalidOperationException("connect failed"));
    (await App.StartUp.Services.DeferredClose.Close(opening.Task, TimeSpan.FromSeconds(1)))
      .Should().Be(App.StartUp.Services.CloseOutcome.Closed);
  }

  private sealed class Throwing : IAsyncDisposable
  {
    public ValueTask DisposeAsync() => throw new InvalidOperationException("dispose failed");
  }

  [Fact]
  public async Task AnImmediateDisposalFailureIsPropagatedNotSwallowed()
  {
    var act = () => App.StartUp.Services.DeferredClose.Close(
      Task.FromResult<IAsyncDisposable>(new Throwing()), TimeSpan.FromSeconds(1));
    await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("dispose failed");
  }

  [Fact]
  public async Task AnIncompleteOwnedClientClose_MakesTheDrainIncomplete()
  {
    var seq = new ShutdownSequence(
      new DrainState(),
      new DrainTimings(TimeSpan.Zero, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)),
      _ => Task.CompletedTask,
      () => Task.CompletedTask,
      async () =>
      {
        // what the server's cache close does: a client still opening is reported, not hidden
        var opening = new TaskCompletionSource<IAsyncDisposable>();
        if (await App.StartUp.Services.DeferredClose.Close(opening.Task, TimeSpan.FromMilliseconds(20))
            == App.StartUp.Services.CloseOutcome.Deferred)
          throw new TimeoutException("client still opening");
      }
    );
    (await seq.RunAsync()).Should().Be(1);
  }
}
