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
      DrainTimings.Default,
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
      new DrainTimings(TimeSpan.Zero, TimeSpan.FromMilliseconds(20)),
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

    (await seq.RunAsync()).Should().Be(0);
    log.Should().Equal("db", "cache");
  }
}
