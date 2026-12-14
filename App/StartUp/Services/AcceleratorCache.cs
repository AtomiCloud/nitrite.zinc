using System.Collections.Concurrent;
using System.Text.Json;

namespace App.StartUp.Services;

// The raw store behind the accelerator (Redis in production, a fake in tests).
public interface IAcceleratorStore
{
  Task<string?> Get(string key);

  Task Set(string key, string value, TimeSpan ttl);

  Task<bool> Delete(string key);

  Task<long> Increment(string key);

  // versioned fill (Lua in Redis): writes only while `versionKey` still holds `expected`
  Task<bool> SetIfVersion(string versionKey, long expected, string key, string value, TimeSpan ttl);

  // throw the client away and build a fresh one
  void Replace();
}

public interface IAcceleratorCache
{
  Task<T?> Get<T>(string key);

  Task Fill<T>(string key, T value, TimeSpan ttl);

  Task Invalidate(string key);

  // cache first, then the source; the fill is tied to the version observed BEFORE
  // the source is read, so a read that raced a write can never leave an old value;
  // concurrent misses share one load and at most 16 loads run per pod
  Task<T?> GetOrLoad<T>(string key, Func<Task<T?>> load, TimeSpan ttl);
}

// cache-and-drain.md §1: bounded calls behind the breaker, versioned fill,
// epoch bump on a failed delete, epoch poll every 1 s, single flight, at most
// 16 concurrent source reads, a fresh client on every breaker open.
//
// Versions: each key has a version counter. A reader observes the version BEFORE
// it reads the source and fills only if the version is unchanged (Lua); every
// successful write bumps the version (and deletes the value), so a fill that
// started before a write can never land after it. When even the shared bump
// cannot be made, the key is quarantined on this pod (reads skip the cache) and
// the invalidation is replayed against the shared store until it succeeds.
public sealed class AcceleratorCache : IAcceleratorCache
{
  public const string EpochKey = "accelerator:epoch";
  public static readonly TimeSpan EpochPoll = TimeSpan.FromSeconds(1);
  public static readonly TimeSpan DeleteRetryDelay = TimeSpan.FromMilliseconds(250);
  public const int MaxConcurrentLoads = 16;

  private readonly IAcceleratorStore store;
  private readonly CacheBreaker breaker;
  private readonly TimeProvider time;
  private readonly Func<TimeSpan, Task> delay;
  private readonly SemaphoreSlim loads = new(MaxConcurrentLoads, MaxConcurrentLoads);
  private readonly ConcurrentDictionary<string, Lazy<Task<object?>>> inflight = new();
  // invalidations the shared store has not acknowledged yet
  private readonly ConcurrentDictionary<string, byte> pending = new();
  private long epoch;
  private DateTimeOffset epochAt = DateTimeOffset.MinValue;

  public AcceleratorCache(
    IAcceleratorStore store,
    CacheBreaker breaker,
    TimeProvider? clock = null,
    Func<TimeSpan, Task>? delay = null
  )
  {
    this.store = store;
    this.breaker = breaker;
    this.time = clock ?? TimeProvider.System;
    this.delay = delay ?? (t => Task.Delay(t));
    breaker.Opened += store.Replace;
  }

  public int PendingInvalidations => this.pending.Count;

  private async Task<long> CurrentEpoch()
  {
    var now = this.time.GetUtcNow();
    if (now - this.epochAt < EpochPoll)
      return Volatile.Read(ref this.epoch);
    this.epochAt = now;
    var (ok, v) = await this.breaker.Try(() => this.store.Get(EpochKey), (string?)null);
    if (ok && long.TryParse(v, out var e))
      Volatile.Write(ref this.epoch, Math.Max(e, Volatile.Read(ref this.epoch)));
    if (ok)
      await this.ReplayPending();
    return Volatile.Read(ref this.epoch);
  }

  private static string K(long epoch, string key) => $"{epoch}:{key}";

  private static string V(long epoch, string key) => $"ver:{epoch}:{key}";

  private async Task<long> Version(long epoch, string key)
  {
    var raw = await this.breaker.Run(() => this.store.Get(V(epoch, key)), (string?)null);
    return long.TryParse(raw, out var v) ? v : 0;
  }

  // replays invalidations the shared store missed; only once the cache answers again
  private async Task ReplayPending()
  {
    foreach (var key in this.pending.Keys)
    {
      var e = Volatile.Read(ref this.epoch);
      var (ok, _) = await this.breaker.Try(() => this.store.Increment(V(e, key)), 0L);
      if (!ok)
        return; // still unreachable: stay quarantined, try on the next poll
      await this.breaker.Run(() => this.store.Delete(K(e, key)), false);
      this.pending.TryRemove(key, out _);
    }
  }

  public async Task<T?> Get<T>(string key)
  {
    var e = await this.CurrentEpoch();
    if (this.pending.ContainsKey(key))
      return default; // quarantined: the shared copy may be stale
    var raw = await this.breaker.Run(() => this.store.Get(K(e, key)), (string?)null);
    if (raw is null)
      return default;
    try
    {
      return JsonSerializer.Deserialize<T>(raw);
    }
    catch (JsonException)
    {
      return default; // an unreadable entry is a miss
    }
  }

  // an unconditional-looking fill: tied to the version as of NOW (use GetOrLoad
  // when a source read sits between the version check and the fill)
  public async Task Fill<T>(string key, T value, TimeSpan ttl)
  {
    var e = await this.CurrentEpoch();
    var seen = await this.Version(e, key);
    await this.FillAt(e, seen, key, value, ttl);
  }

  private async Task FillAt<T>(long e, long seen, string key, T value, TimeSpan ttl)
  {
    if (this.pending.ContainsKey(key))
      return;
    var json = JsonSerializer.Serialize(value);
    await this.breaker.Run(
      () => this.store.SetIfVersion(V(e, key), seen, K(e, key), json, ttl),
      false
    );
  }

  public async Task Invalidate(string key)
  {
    var e = await this.CurrentEpoch();
    // a write bumps the key's version first so any fill that began earlier is refused
    var (bumped, _) = await this.breaker.Try(() => this.store.Increment(V(e, key)), 0L, force: true);
    // fix 1: the delete is always attempted (50 ms), even while the breaker is open
    var (ok, _) = await this.breaker.Try(() => this.store.Delete(K(e, key)), false, force: true);
    if (!ok && !this.breaker.IsOpen)
    {
      // fix 2: one retry after 250 ms while the breaker is closed
      await this.delay(DeleteRetryDelay);
      (ok, _) = await this.breaker.Try(() => this.store.Delete(K(e, key)), false, force: true);
    }
    if (ok && bumped)
    {
      this.pending.TryRemove(key, out _);
      return;
    }
    // the shared store did not take the invalidation: bump the shared epoch so no
    // pod reads the old value again; if that fails too, quarantine the key here and
    // replay the invalidation against the shared store until it is acknowledged
    var (epochBumped, next) = await this.breaker.Try(() => this.store.Increment(EpochKey), 0L, force: true);
    if (epochBumped)
    {
      Volatile.Write(ref this.epoch, next);
      this.pending.TryRemove(key, out _);
    }
    else
    {
      this.pending[key] = 0;
    }
  }

  public async Task<T?> GetOrLoad<T>(string key, Func<Task<T?>> load, TimeSpan ttl)
  {
    var hit = await this.Get<T>(key);
    if (hit is not null)
      return hit;

    var flight = this.inflight.GetOrAdd(
      key,
      _ =>
        new Lazy<Task<object?>>(async () =>
        {
          await this.loads.WaitAsync();
          try
          {
            // observe the version BEFORE the source is read
            var e = await this.CurrentEpoch();
            var seen = await this.Version(e, key);
            var loaded = await load();
            if (loaded is not null)
              await this.FillAt(e, seen, key, loaded, ttl);
            return loaded;
          }
          finally
          {
            this.loads.Release();
          }
        })
    );
    try
    {
      return (T?)await flight.Value;
    }
    finally
    {
      this.inflight.TryRemove(key, out _);
    }
  }
}
