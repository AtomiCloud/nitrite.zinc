using App.Utility;
using FluentAssertions;

namespace UnitTest.Common;

// ZINC-N01: the migration job's connect retry loop must stop on SIGTERM
public class TryForTests
{
  [Fact]
  public async Task Cancelled_WhileWaitingBetweenAttempts_StopsTheRetryLoop()
  {
    // Arrange
    using var cts = new CancellationTokenSource();
    var attempts = 0;

    // Act
    var run = 10.TryFor(
      _ =>
      {
        attempts++;
        cts.Cancel();
        return Task.FromResult(false);
      },
      () => new ApplicationException("timeout"),
      cts.Token
    );

    // Assert
    await run.Invoking(r => r).Should().ThrowAsync<OperationCanceledException>();
    attempts.Should().Be(1);
  }

  [Fact]
  public async Task AlreadyCancelled_NeverAttempts()
  {
    // Arrange
    using var cts = new CancellationTokenSource();
    await cts.CancelAsync();
    var attempts = 0;

    // Act
    var run = 10.TryFor(
      _ =>
      {
        attempts++;
        return Task.FromResult(true);
      },
      () => new ApplicationException("timeout"),
      cts.Token
    );

    // Assert
    await run.Invoking(r => r).Should().ThrowAsync<OperationCanceledException>();
    attempts.Should().Be(0);
  }

  [Fact]
  public async Task NotCancelled_StillSucceeds()
  {
    // Arrange / Act
    var result = await 3.TryFor(_ => Task.FromResult(true), () => new ApplicationException("timeout"));

    // Assert
    result.IsSuccess().Should().BeTrue();
  }

  [Fact]
  public void SigtermExitCode_Is143()
  {
    App.StartUp.Lifecycle.MigrationExitCodes.Sigterm.Should().Be(143);
  }
}
