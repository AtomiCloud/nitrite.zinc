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

// Shared, durable home for invalidations the accelerator store has not acknowledged
// (the durable-signal dependency, never the accelerator cache itself): any pod,
// including a replacement pod, can pick the repair up. Each entry carries the token
// of the operation that wrote it, so an older operation can never clear newer work.
public interface IPendingStore
{
  // records (overwrites) a NEW invalidation
  Task Add(string key, string token);

  // re-registers work this pod holds without overwriting a newer token already there
  Task EnsurePresent(string key, string token);

  Task<IReadOnlyDictionary<string, string>> List();

  // removes the entry only while it still holds `token`
  Task<bool> RemoveIfToken(string key, string token);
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
  private readonly ConcurrentDictionary<string, string> pending = new();
  private readonly IPendingStore? shared;
  private long epoch;
  // true once a refresh has listed the durable repairs AND verified the active epoch:
  // until then hits are refused (source reads proceed) because a repair another pod
  // left behind cannot yet be accounted for
  private volatile bool scanned;
  private DateTimeOffset epochAt = DateTimeOffset.MinValue;

  public AcceleratorCache(
    IAcceleratorStore store,
    CacheBreaker breaker,
    TimeProvider? clock = null,
    Func<TimeSpan, Task>? delay = null,
    IPendingStore? shared = null
  )
  {
    this.shared = shared;
    this.scanned = shared is null; // nothing durable to account for
    this.store = store;
    this.breaker = breaker;
    this.time = clock ?? TimeProvider.System;
    this.delay = delay ?? (t => Task.Delay(t));
    breaker.Opened += store.Replace;
  }

  public int PendingInvalidations => this.pending.Count;

  // Every shared-home call runs on the pool and is bounded as a WHOLE (250 ms), so
  // even resolving/connecting the client behind the store cannot stall a request.
  private static readonly TimeSpan SharedDeadline = TimeSpan.FromMilliseconds(250);

  private async Task<bool> SharedCall(Func<IPendingStore, Task> op, CancellationToken ct = default)
  {
    if (this.shared is null)
      return false;
    try
    {
      await Task.Run(() => op(this.shared), ct).WaitAsync(SharedDeadline, ct);
      return true;
    }
    catch (Exception)
    {
      return false;
    }
  }

  private async Task MarkPending(string key)
  {
    var token = Guid.NewGuid().ToString("N");
    this.pending[key] = token;
    await this.SharedCall(s => s.Add(key, token)); // best effort; the refresh re-registers it
  }

  // clears only the pending entry that existed when the operation BEGAN: an
  // invalidation recorded while this operation was awaiting stays pending
  private async Task ClearObserved(string key, string? observed, CancellationToken ct = default)
  {
    if (observed is null)
      return;
    if (((ICollection<KeyValuePair<string, string>>)this.pending).Remove(new(key, observed)))
      await this.SharedCall(s => s.RemoveIfToken(key, observed), ct);
  }

  // The ACTIVE epoch as the shared store knows it: null = unverifiable (failed, timed
  // out or malformed read); an acknowledged missing epoch row is 0.
  private async Task<long?> ReadEpoch()
  {
    var (ok, v) = await this.breaker.Try(() => this.store.Get(EpochKey), (string?)null);
    if (!ok)
      return null;
    if (v is null)
      return 0;
    return long.TryParse(v, out var e) ? e : null;
  }

  private void AdoptEpoch(long e)
  {
    // epochs only move forward
    long seen;
    do
    {
      seen = Volatile.Read(ref this.epoch);
      if (e <= seen)
        return;
    } while (Interlocked.CompareExchange(ref this.epoch, e, seen) != seen);
  }

  // Repair discovery, OFF the request path (driven by AcceleratorPendingRefresher):
  // lists the shared home, adopts work another pod left behind, re-registers local work
  // the home is missing, verifies the ACTIVE epoch, and only then replays. Hits stay
  // disabled until the first complete scan. Stops dispatching the moment `ct` fires.
  public async Task RefreshShared(CancellationToken ct = default)
  {
    if (this.shared is null)
    {
      this.scanned = true;
      return;
    }
    ct.ThrowIfCancellationRequested();
    IReadOnlyDictionary<string, string>? all = null;
    try
    {
      all = await Task.Run(() => this.shared.List(), ct).WaitAsync(SharedDeadline, ct);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception) { }
    ct.ThrowIfCancellationRequested(); // a list that completed after stop began dispatches nothing
    if (all is null)
      return; // not scanned: keep refusing hits, retry next tick
    foreach (var (key, token) in all)
      this.pending.TryAdd(key, token);

    // the replay must run against the epoch that is ACTIVE, not a stale local one
    ct.ThrowIfCancellationRequested();
    if (await this.ReadEpoch() is not { } active)
      return; // epoch unverifiable: keep every durable token, not scanned yet
    this.AdoptEpoch(active);
    this.scanned = true; // every durable repair is now in `pending` and quarantines its key

    foreach (var (key, token) in this.pending.ToArray())
    {
      ct.ThrowIfCancellationRequested();
      if (!all.ContainsKey(key))
        await this.SharedCall(s => s.EnsurePresent(key, token), ct);
    }
    await this.ReplayPending(ct);
  }

  private async Task<long> CurrentEpoch()
  {
    var now = this.time.GetUtcNow();
    if (now - this.epochAt < EpochPoll)
      return Volatile.Read(ref this.epoch);
    this.epochAt = now;
    if (await this.ReadEpoch() is { } e)
    {
      this.AdoptEpoch(e);
      await this.ReplayPending();
    }
    return Volatile.Read(ref this.epoch);
  }

  private static string K(long epoch, string key) => $"{epoch}:{key}";

  private static string V(long epoch, string key) => $"ver:{epoch}:{key}";

  // null = the version could not be verified (failed, timed out or malformed read);
  // 0 is reserved for an ACKNOWLEDGED missing version
  private async Task<long?> Version(long epoch, string key)
  {
    var (ok, raw) = await this.breaker.Try(() => this.store.Get(V(epoch, key)), (string?)null);
    if (!ok)
      return null;
    if (raw is null)
      return 0;
    return long.TryParse(raw, out var v) ? v : null;
  }

  // replays invalidations the shared store missed; only once the cache answers again
  private async Task ReplayPending(CancellationToken ct = default)
  {
    foreach (var (key, token) in this.pending.ToArray())
    {
      ct.ThrowIfCancellationRequested(); // never dispatch another repair once stop began
      var e = Volatile.Read(ref this.epoch);
      var (ok, _) = await this.breaker.Try(() => this.store.Increment(V(e, key)), 0L);
      if (!ok)
        return; // still unreachable: stay quarantined, try on the next poll
      ct.ThrowIfCancellationRequested(); // the increment finished: dispatch nothing further after stop
      // the key's shared generation advanced: every older cached value is now
      // refused on read (the value carries its generation), so the repair is
      // acknowledged even if the delete below still fails
      await this.breaker.Run(() => this.store.Delete(K(e, key)), false);
      ct.ThrowIfCancellationRequested(); // before the epoch re-read
      // acknowledge only if the epoch we repaired is STILL the active one; otherwise the
      // durable token stays and the next pass repairs the new epoch
      var after = await this.ReadEpoch();
      if (after != e)
      {
        if (after is { } newer && newer > e)
          this.AdoptEpoch(newer);
        continue;
      }
      ct.ThrowIfCancellationRequested();
      // clear ONLY the operation this replay handled: if a newer invalidation for the
      // key was recorded meanwhile its token differs and it stays pending
      await this.ClearObserved(key, token, ct);
    }
  }

  public async Task<T?> Get<T>(string key)
  {
    var e = await this.CurrentEpoch();
    if (!this.scanned || this.pending.ContainsKey(key))
      return default; // quarantined, or durable repairs not yet accounted for: read the source
    var raw = await this.breaker.Run(() => this.store.Get(K(e, key)), (string?)null);
    if (raw is null)
      return default;
    // the entry is "<generation>|<json>"; a value from an older generation than
    // the key's shared generation is stale and never served
    var bar = raw.IndexOf('|');
    if (bar <= 0 || !long.TryParse(raw.AsSpan(0, bar), out var generation))
      return default;
    // an unverifiable generation is a miss, never a hit
    if (await this.Version(e, key) is not { } current || generation != current)
      return default;
    try
    {
      return JsonSerializer.Deserialize<T>(raw.AsSpan(bar + 1));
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

  private async Task FillAt<T>(long e, long? seenOrUnverified, string key, T value, TimeSpan ttl)
  {
    // no verified version at sampling time -> no fill (reserve 0 for an acknowledged missing version)
    if (seenOrUnverified is not { } seen || !this.scanned || this.pending.ContainsKey(key))
      return;
    var json = $"{seen}|{JsonSerializer.Serialize(value)}";
    await this.breaker.Run(
      () => this.store.SetIfVersion(V(e, key), seen, K(e, key), json, ttl),
      false
    );
  }

  public async Task Invalidate(string key)
  {
    var e = await this.CurrentEpoch();
    // the pending work that existed when this write began; only that may be cleared by it
    this.pending.TryGetValue(key, out var observed);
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
    // the generation advance alone invalidates older fills on read; the delete is hygiene
    if (bumped)
    {
      await this.ClearObserved(key, observed);
      return;
    }
    // the shared store did not take the invalidation: bump the shared epoch so no
    // pod reads the old value again; if that fails too, quarantine the key here and
    // replay the invalidation against the shared store until it is acknowledged
    var (epochBumped, next) = await this.breaker.Try(() => this.store.Increment(EpochKey), 0L, force: true);
    if (epochBumped)
    {
      Volatile.Write(ref this.epoch, next);
      await this.ClearObserved(key, observed);
    }
    else
    {
      await this.MarkPending(key);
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
