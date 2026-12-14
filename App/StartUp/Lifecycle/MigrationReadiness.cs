namespace App.StartUp.Lifecycle;

// ZINC-N01 / diene-corpus concepts/cache-and-drain.md §2. A Job has no traffic, so its
// readiness signal means "the migration run is live and can still take SIGTERM":
//   - the file exists from the moment the SIGTERM handler is registered until the run ends;
//   - SIGTERM removes it FIRST (report not-ready), then cancels the migration.
// The chart's exec readinessProbe tests the same file. With no path configured (local runs)
// the signal is a no-op.
public sealed class MigrationReadiness(string? path)
{
  public const string EnvironmentVariable = "MIGRATION_READY_FILE";

  public static MigrationReadiness FromEnvironment() =>
    new(Environment.GetEnvironmentVariable(EnvironmentVariable));

  public bool Enabled => !string.IsNullOrWhiteSpace(path);

  public void MarkReady()
  {
    if (!this.Enabled)
      return;
    try
    {
      File.WriteAllText(path!, "ready");
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
    {
      // a readiness file the pod cannot write must never stop the migration itself
    }
  }

  public void MarkNotReady()
  {
    if (!this.Enabled)
      return;
    try
    {
      File.Delete(path!);
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
    {
      // already gone, or not removable: the pod is exiting either way
    }
  }
}
