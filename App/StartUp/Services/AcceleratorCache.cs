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

  // versioned fill (Lua in Redis): writes only while the epoch is still `expected`
  Task<bool> SetIfEpoch(string epochKey, long expected, string key, string value, TimeSpan ttl);

  // throw the client away and build a fresh one
  void Replace();
}

public interface IAcceleratorCache
{
  Task<T?> Get<T>(string key);

  Task Fill<T>(string key, T value, TimeSpan ttl);

  Task Invalidate(string key);

  // cache first, then the source; concurrent misses share one load and at most
  // 16 loads run per pod
  Task<T?> GetOrLoad<T>(string key, Func<Task<T?>> load, TimeSpan ttl);
}

// cache-and-drain.md §1: bounded calls behind the breaker, versioned fill,
// epoch bump on a failed delete, epoch poll every 1 s, single flight, at most
// 16 concurrent source reads, a fresh client on every breaker open.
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

  private async Task<long> CurrentEpoch()
  {
    var now = this.time.GetUtcNow();
    if (now - this.epochAt < EpochPoll)
      return Volatile.Read(ref this.epoch);
    this.epochAt = now;
    var (ok, v) = await this.breaker.Try(() => this.store.Get(EpochKey), (string?)null);
    if (ok && long.TryParse(v, out var e))
      Volatile.Write(ref this.epoch, Math.Max(e, Volatile.Read(ref this.epoch)));
    return Volatile.Read(ref this.epoch);
  }

  private static string K(long epoch, string key) => $"{epoch}:{key}";

  public async Task<T?> Get<T>(string key)
  {
    var e = await this.CurrentEpoch();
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

  public async Task Fill<T>(string key, T value, TimeSpan ttl)
  {
    var e = await this.CurrentEpoch();
    var json = JsonSerializer.Serialize(value);
    await this.breaker.Run(
      () => this.store.SetIfEpoch(EpochKey, e, K(e, key), json, ttl),
      false
    );
  }

  public async Task Invalidate(string key)
  {
    var e = await this.CurrentEpoch();
    // fix 1: a write always tries the delete (50 ms), even while the breaker is open
    var (ok, _) = await this.breaker.Try(() => this.store.Delete(K(e, key)), false, force: true);
    if (!ok && !this.breaker.IsOpen)
    {
      // fix 2: one retry after 250 ms while the breaker is closed
      await this.delay(DeleteRetryDelay);
      (ok, _) = await this.breaker.Try(() => this.store.Delete(K(e, key)), false, force: true);
    }
    if (ok)
      return;
    // the delete failed: bump the epoch so no pod reads the old value again
    var (bumped, next) = await this.breaker.Try(() => this.store.Increment(EpochKey), 0L, force: true);
    Volatile.Write(ref this.epoch, bumped ? next : Volatile.Read(ref this.epoch) + 1);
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
            var loaded = await load();
            if (loaded is not null)
              await this.Fill(key, loaded, ttl);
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
