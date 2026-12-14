using App.StartUp.Lifecycle;
using FluentAssertions;

namespace UnitTest.Common;

// ZINC-N01: the migration Job's readiness signal is a file the chart's exec probe tests
public class MigrationReadinessTests : IDisposable
{
  private readonly string dir = Directory.CreateTempSubdirectory("migration-ready-").FullName;

  public void Dispose() => Directory.Delete(this.dir, true);

  [Fact]
  public void MarkReady_CreatesTheFile_AndMarkNotReadyRemovesIt()
  {
    var file = Path.Combine(this.dir, "ready");
    var readiness = new MigrationReadiness(file);

    readiness.Enabled.Should().BeTrue();
    File.Exists(file).Should().BeFalse();
    readiness.MarkReady();
    File.Exists(file).Should().BeTrue();
    readiness.MarkNotReady();
    File.Exists(file).Should().BeFalse();
  }

  [Fact]
  public void MarkNotReady_WhenAlreadyGone_DoesNotThrow()
  {
    var readiness = new MigrationReadiness(Path.Combine(this.dir, "never-written"));

    readiness.Invoking(r => r.MarkNotReady()).Should().NotThrow();
  }

  [Fact]
  public void AnUnwritableLocation_NeverStopsTheMigration()
  {
    var readiness = new MigrationReadiness(Path.Combine(this.dir, "missing-dir", "ready"));

    readiness.Invoking(r => r.MarkReady()).Should().NotThrow();
    readiness.Invoking(r => r.MarkNotReady()).Should().NotThrow();
  }

  [Theory]
  [InlineData(null)]
  [InlineData("")]
  [InlineData("  ")]
  public void WithoutAPath_TheSignalIsANoOp(string? path)
  {
    var readiness = new MigrationReadiness(path);

    readiness.Enabled.Should().BeFalse();
    readiness.Invoking(r => r.MarkReady()).Should().NotThrow();
    readiness.Invoking(r => r.MarkNotReady()).Should().NotThrow();
  }
}
