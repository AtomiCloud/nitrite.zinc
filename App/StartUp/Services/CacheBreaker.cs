namespace App.StartUp.Services;

// diene-corpus cache-and-drain.md §1: the cache is an accelerator, never a
// source of truth. Every call is bounded (50 ms). The breaker opens on 5
// consecutive failures, or on more than 50 % failures of at least 20 calls in
// 1 s. Open time starts at 2 s and doubles to a maximum of 8 s. While open (or on
// any failure) the caller gets the fallback and goes to the authoritative source.
public sealed class CacheBreaker(TimeProvider? clock = null)
{
  public static readonly TimeSpan CallTimeout = TimeSpan.FromMilliseconds(50);
  private const int ConsecutiveFailuresToOpen = 5;
  private const int RateMinCalls = 20;
  private static readonly TimeSpan RateWindow = TimeSpan.FromSeconds(1);
  private static readonly TimeSpan MinOpen = TimeSpan.FromSeconds(2);
  private static readonly TimeSpan MaxOpen = TimeSpan.FromSeconds(8);

  private readonly TimeProvider time = clock ?? TimeProvider.System;
  private readonly object gate = new();
  private readonly Queue<(DateTimeOffset At, bool Ok)> recent = new();
  private int failures;
  private TimeSpan openFor = MinOpen;
  private DateTimeOffset? openUntil;

  // raised (outside the lock) each time the breaker opens: the owner throws the
  // cache client away and builds a fresh one (fix 5: stale connections)
  public event Action? Opened;

  public bool IsOpen
  {
    get
    {
      lock (this.gate)
        return this.openUntil is { } until && this.time.GetUtcNow() < until;
    }
  }

  // force: a write's cache delete is always attempted, even while open (fix 1)
  public async Task<T> Run<T>(Func<Task<T>> call, T fallback, bool force = false)
  {
    if (!force && this.IsOpen)
      return fallback;
    try
    {
      var result = await call().WaitAsync(CallTimeout, this.time);
      this.Record(true, force);
      return result;
    }
    catch (Exception)
    {
      this.Record(false, force);
      return fallback;
    }
  }

  // like Run, but tells the caller whether the call actually succeeded
  public async Task<(bool Ok, T Value)> Try<T>(Func<Task<T>> call, T fallback, bool force = false)
  {
    if (!force && this.IsOpen)
      return (false, fallback);
    try
    {
      var result = await call().WaitAsync(CallTimeout, this.time);
      this.Record(true, force);
      return (true, result);
    }
    catch (Exception)
    {
      this.Record(false, force);
      return (false, fallback);
    }
  }

  private void Record(bool ok, bool force)
  {
    var opened = false;
    lock (this.gate)
    {
      var now = this.time.GetUtcNow();
      // a forced call (a write's delete) made while the open window is still
      // running says nothing about recovery: only a normal trial call AFTER the
      // window may close the breaker, and a forced result never moves the backoff
      // (applies for as long as the breaker has not been closed by a normal trial,
      // including after the window expired and before that trial ran)
      if (force && this.openUntil is not null)
        return;
      this.recent.Enqueue((now, ok));
      while (this.recent.Count > 0 && now - this.recent.Peek().At > RateWindow)
        this.recent.Dequeue();

      if (ok)
      {
        this.failures = 0;
        if (this.openUntil is not null)
        {
          // a trial call after the open window succeeded: fully closed
          this.openUntil = null;
          this.openFor = MinOpen;
          this.recent.Clear();
        }
        return;
      }

      var trial = this.openUntil is not null;
      this.failures++;
      var rate =
        this.recent.Count >= RateMinCalls && this.recent.Count(x => !x.Ok) * 2 > this.recent.Count;
      var stillOpen = trial && now < this.openUntil;
      if (stillOpen)
        return; // a forced call failing while already open does not re-open
      if (!trial && this.failures < ConsecutiveFailuresToOpen && !rate)
        return;
      if (trial)
        this.openFor = TimeSpan.FromTicks(Math.Min(this.openFor.Ticks * 2, MaxOpen.Ticks));
      this.openUntil = now + this.openFor;
      opened = true;
    }
    if (opened)
      this.Opened?.Invoke();
  }
}
