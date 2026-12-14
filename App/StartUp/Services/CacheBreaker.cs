namespace App.StartUp.Services;

// diene-corpus cache-and-drain.md §1: the cache is an accelerator, never a
// source of truth. Every call is bounded (50 ms); 5 consecutive failures open
// the breaker for 2 s, doubling to a maximum of 8 s; while open (or on any
// failure) the caller gets the fallback and goes to the authoritative source.
public sealed class CacheBreaker(TimeProvider? clock = null)
{
  public static readonly TimeSpan CallTimeout = TimeSpan.FromMilliseconds(50);
  private const int ConsecutiveFailuresToOpen = 5;
  private static readonly TimeSpan MinOpen = TimeSpan.FromSeconds(2);
  private static readonly TimeSpan MaxOpen = TimeSpan.FromSeconds(8);

  private readonly TimeProvider time = clock ?? TimeProvider.System;
  private readonly object gate = new();
  private int failures;
  private TimeSpan openFor = MinOpen;
  private DateTimeOffset? openUntil;

  public bool IsOpen
  {
    get
    {
      lock (this.gate)
        return this.openUntil is { } until && this.time.GetUtcNow() < until;
    }
  }

  public async Task<T> Run<T>(Func<Task<T>> call, T fallback)
  {
    if (this.IsOpen)
      return fallback;
    try
    {
      var result = await call().WaitAsync(CallTimeout, this.time);
      this.Succeeded();
      return result;
    }
    catch (Exception)
    {
      this.Failed();
      return fallback;
    }
  }

  private void Succeeded()
  {
    lock (this.gate)
    {
      this.failures = 0;
      this.openUntil = null;
      this.openFor = MinOpen;
    }
  }

  private void Failed()
  {
    lock (this.gate)
    {
      // a failed trial call after the open window re-opens at the doubled time
      var trial = this.openUntil is not null;
      this.failures++;
      if (!trial && this.failures < ConsecutiveFailuresToOpen)
        return;
      if (trial)
        this.openFor = TimeSpan.FromTicks(Math.Min(this.openFor.Ticks * 2, MaxOpen.Ticks));
      this.openUntil = this.time.GetUtcNow() + this.openFor;
    }
  }
}
