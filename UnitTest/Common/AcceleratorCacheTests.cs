using App.StartUp.Services;
using FluentAssertions;

namespace UnitTest.Common;

// ZINC-11: bounded, fail-open, versioned accelerator (cache-and-drain.md §1)
public class AcceleratorCacheTests
{
  private sealed class Clock : TimeProvider
  {
    public DateTimeOffset Now { get; set; } = new(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => this.Now;
  }

  private sealed class FakeStore : IAcceleratorStore
  {
    public Dictionary<string, string> Data { get; } = [];
    public bool Down { get; set; }
    // keys whose Increment fails (a partial outage of the shared store)
    public HashSet<string> FailIncrement { get; } = [];
    public bool FailDelete { get; set; }
    public bool FailVersionReads { get; set; }
    public bool FailEpochReads { get; set; }
    public int Replaced { get; private set; }
    public int Calls { get; private set; }

    private void Gate()
    {
      this.Calls++;
      if (this.Down)
        throw new InvalidOperationException("down");
    }

    public Task<string?> Get(string key)
    {
      this.Gate();
      if (this.FailEpochReads && key == "accelerator:epoch")
        throw new TimeoutException("epoch read timed out");
      if (this.FailVersionReads && key.StartsWith("ver:"))
        throw new TimeoutException("version read timed out");
      return Task.FromResult(this.Data.GetValueOrDefault(key));
    }

    public Task Set(string key, string value, TimeSpan ttl)
    {
      this.Gate();
      this.Data[key] = value;
      return Task.CompletedTask;
    }

    public Task<bool> Delete(string key)
    {
      this.Gate();
      if (this.FailDelete)
        throw new InvalidOperationException("delete failed");
      return Task.FromResult(this.Data.Remove(key));
    }

    // when set, the NEXT version increment waits here (consumed once)
    public TaskCompletionSource? IncrementGate { get; set; }
    public TaskCompletionSource GateReached { get; } = new();

    public Action? OnIncrement { get; set; }

    public async Task<long> Increment(string key)
    {
      this.Gate();
      if (key.StartsWith("ver:"))
        this.OnIncrement?.Invoke();
      var fail = this.FailIncrement.Any(key.Contains) || this.FailIncrement.Contains("*");
      var gate = this.IncrementGate;
      this.IncrementGate = null;
      if (gate is not null)
      {
        this.GateReached.TrySetResult();
        await gate.Task;
      }
      if (fail)
        throw new InvalidOperationException("increment failed");
      var n = long.Parse(this.Data.GetValueOrDefault(key, "0")) + 1;
      this.Data[key] = n.ToString();
      return n;
    }

    public Task<bool> SetIfVersion(string versionKey, long expected, string key, string value, TimeSpan ttl)
    {
      this.Gate();
      if (long.Parse(this.Data.GetValueOrDefault(versionKey, "0")) != expected)
        return Task.FromResult(false);
      this.Data[key] = value;
      return Task.FromResult(true);
    }

    public void Replace() => this.Replaced++;
  }

  private static (AcceleratorCache, FakeStore, CacheBreaker, Clock) Make()
  {
    var clock = new Clock();
    var store = new FakeStore();
    var breaker = new CacheBreaker(clock);
    return (new AcceleratorCache(store, breaker, clock, _ => Task.CompletedTask), store, breaker, clock);
  }

  [Fact]
  public async Task Fill_then_Get_round_trips()
  {
    var (c, _, _, _) = Make();
    await c.Fill("k", new[] { "a", "b" }, TimeSpan.FromMinutes(1));
    (await c.Get<string[]>("k")).Should().Equal("a", "b");
  }

  [Fact]
  public async Task A_dead_cache_costs_nothing_reads_fall_through_to_the_source()
  {
    var (c, store, _, _) = Make();
    store.Down = true;
    var loads = 0;
    for (var i = 0; i < 30; i++)
      (await c.GetOrLoad<string>("k", () => { loads++; return Task.FromResult<string?>("db"); }, TimeSpan.FromMinutes(1)))
        .Should().Be("db");
    loads.Should().Be(30);
  }

  [Fact]
  public async Task Concurrent_misses_share_one_source_load()
  {
    var (c, _, _, _) = Make();
    var loads = 0;
    var gate = new TaskCompletionSource();
    Task<string?> Load() { Interlocked.Increment(ref loads); return gate.Task.ContinueWith(_ => (string?)"db"); }
    var all = Enumerable.Range(0, 10).Select(_ => c.GetOrLoad("k", Load, TimeSpan.FromMinutes(1))).ToArray();
    await Task.Delay(50);
    gate.SetResult();
    (await Task.WhenAll(all)).Should().AllBe("db");
    loads.Should().Be(1);
  }

  [Fact]
  public async Task A_failed_delete_bumps_the_epoch_so_the_old_value_is_never_read()
  {
    var (c, store, _, clock) = Make();
    await c.Fill("k", "old", TimeSpan.FromMinutes(1));
    store.FailDelete = true;
    await c.Invalidate("k");
    store.FailDelete = false;
    clock.Now += TimeSpan.FromSeconds(2); // epoch poll
    (await c.Get<string>("k")).Should().BeNull();
  }

  [Fact]
  public async Task A_successful_delete_removes_the_value_without_an_epoch_bump()
  {
    var (c, store, _, _) = Make();
    await c.Fill("k", "v", TimeSpan.FromMinutes(1));
    await c.Invalidate("k");
    (await c.Get<string>("k")).Should().BeNull();
    store.Data.Should().NotContainKey(AcceleratorCache.EpochKey);
  }

  [Fact]
  public async Task A_write_still_tries_the_delete_while_the_breaker_is_open()
  {
    var (c, store, breaker, _) = Make();
    store.Down = true;
    for (var i = 0; i < 6; i++)
      await c.Get<string>("k");
    breaker.IsOpen.Should().BeTrue();
    var before = store.Calls;
    await c.Invalidate("k");
    store.Calls.Should().BeGreaterThan(before, "the delete bypasses the open breaker");
  }

  [Fact]
  public async Task A_fresh_client_is_built_every_time_the_breaker_opens()
  {
    var (c, store, _, clock) = Make();
    store.Down = true;
    for (var i = 0; i < 6; i++)
      await c.Get<string>("k");
    store.Replaced.Should().Be(1);
    clock.Now += TimeSpan.FromSeconds(2.1);
    await c.Get<string>("k"); // trial fails -> reopens
    store.Replaced.Should().Be(2);
  }

  [Fact]
  public async Task Prolonged_outage_then_recovery_closes_the_breaker_and_serves_from_cache_again()
  {
    var (c, store, breaker, clock) = Make();
    store.Down = true;
    for (var i = 0; i < 6; i++)
      await c.Get<string>("k");
    breaker.IsOpen.Should().BeTrue();
    store.Down = false;
    clock.Now += TimeSpan.FromSeconds(2.1);
    await c.Fill("k", "v", TimeSpan.FromMinutes(1));
    breaker.IsOpen.Should().BeFalse();
    clock.Now += TimeSpan.FromSeconds(2);
    (await c.Get<string>("k")).Should().Be("v");
  }

  // ZINC-R4-01: deterministic interleaving. A reader observes the version, reads
  // the OLD value from the source; a writer commits and invalidates; the reader's
  // fill then lands. The fill must be refused.
  [Fact]
  public async Task A_fill_that_began_before_a_committed_write_never_lands_after_it()
  {
    var (c, store, _, clock) = Make();
    var readerHasOldValue = new TaskCompletionSource();
    var writerDone = new TaskCompletionSource();

    var reader = c.GetOrLoad<string>(
      "timing",
      async () =>
      {
        readerHasOldValue.SetResult(); // the reader read the OLD db value...
        await writerDone.Task;         // ...and is slow to finish
        return "old";
      },
      TimeSpan.FromHours(1)
    );

    await readerHasOldValue.Task;
    await c.Invalidate("timing"); // the writer committed and invalidated
    writerDone.SetResult();
    (await reader).Should().Be("old"); // the reader still answers its own caller
    clock.Now += TimeSpan.FromSeconds(2);

    (await c.Get<string>("timing")).Should().BeNull("the stale fill was refused");
    store.Data.Keys.Should().NotContain(k => k.EndsWith(":timing") && !k.StartsWith("ver:"));
  }

  [Fact]
  public async Task A_fill_after_the_write_with_a_fresh_read_is_kept()
  {
    var (c, _, _, clock) = Make();
    await c.Invalidate("timing");
    (await c.GetOrLoad("timing", () => Task.FromResult<string?>("new"), TimeSpan.FromHours(1))).Should().Be("new");
    clock.Now += TimeSpan.FromSeconds(2);
    (await c.Get<string>("timing")).Should().Be("new");
  }

  // ZINC-11: a forced invalidation that succeeds during the open window must not close the breaker
  [Fact]
  public async Task A_forced_invalidation_success_does_not_close_an_open_breaker()
  {
    var clock = new Clock();
    var b = new CacheBreaker(clock);
    for (var i = 0; i < 5; i++)
      await b.Run(() => Task.FromException<int>(new InvalidOperationException()), -1);
    b.IsOpen.Should().BeTrue();

    var (ok, _) = await b.Try(() => Task.FromResult(1), 0, force: true);
    ok.Should().BeTrue();
    b.IsOpen.Should().BeTrue("only a trial call after the window may close it");

    clock.Now += TimeSpan.FromSeconds(2.1);
    (await b.Run(() => Task.FromResult(1), -1)).Should().Be(1);
    b.IsOpen.Should().BeFalse();
  }

  // ZINC-11: when the shared bump fails the key is quarantined on this pod and
  // the invalidation is replayed to the shared store, so peers converge
  [Fact]
  public async Task A_failed_shared_invalidation_is_replayed_until_peers_see_it()
  {
    var clock = new Clock();
    var store = new FakeStore();
    var podA = new AcceleratorCache(store, new CacheBreaker(clock), clock, _ => Task.CompletedTask);
    var podB = new AcceleratorCache(store, new CacheBreaker(clock), clock, _ => Task.CompletedTask);

    await podA.Fill("k", "old", TimeSpan.FromMinutes(1));
    (await podB.Get<string>("k")).Should().Be("old");

    // the shared store takes neither the version bump, the delete, nor the epoch bump
    store.FailIncrement.Add("*");
    store.FailDelete = true;
    await podA.Invalidate("k");
    podA.PendingInvalidations.Should().Be(1);
    (await podA.Get<string>("k")).Should().BeNull("quarantined on the writer pod");

    // the store recovers; the next epoch poll replays the invalidation
    store.FailIncrement.Clear();
    store.FailDelete = false;
    clock.Now += TimeSpan.FromSeconds(2);
    (await podA.Get<string>("k")).Should().BeNull();
    podA.PendingInvalidations.Should().Be(0);

    clock.Now += TimeSpan.FromSeconds(2);
    (await podB.Get<string>("k")).Should().BeNull("the peer no longer reads the old shared value");
  }

  private sealed class MemoryPending : IPendingStore
  {
    public Dictionary<string, string> Entries { get; } = [];
    public bool Down { get; set; }
    public TaskCompletionSource? HoldRemove { get; set; }
    public TaskCompletionSource RemoveStarted { get; } = new();

    public Task Add(string key, string token)
    {
      if (this.BlockSynchronouslyFor > TimeSpan.Zero) Thread.Sleep(this.BlockSynchronouslyFor);
      if (this.Down) throw new InvalidOperationException("pending store down");
      this.Entries[key] = token;
      return Task.CompletedTask;
    }

    // simulates a store whose first call does synchronous connection setup (a cold client factory)
    public TimeSpan BlockSynchronouslyFor { get; set; }

    public Task EnsurePresent(string key, string token)
    {
      if (this.Down) throw new InvalidOperationException("pending store down");
      this.Entries.TryAdd(key, token);
      return Task.CompletedTask;
    }

    // when set, List() completes only after this is released
    public TaskCompletionSource? HoldList { get; set; }

    // set when List() has started (so a test can cancel deterministically, not after a sleep)
    public TaskCompletionSource ListStarted { get; } = new();

    public async Task<IReadOnlyDictionary<string, string>> List()
    {
      this.ListStarted.TrySetResult();
      if (this.HoldList is { } hold) await hold.Task;
      if (this.BlockSynchronouslyFor > TimeSpan.Zero) Thread.Sleep(this.BlockSynchronouslyFor);
      if (this.Down) throw new InvalidOperationException("pending store down");
      return new Dictionary<string, string>(this.Entries);
    }

    public async Task<bool> RemoveIfToken(string key, string token)
    {
      if (this.Down) throw new InvalidOperationException("pending store down");
      this.RemoveStarted.TrySetResult();
      if (this.HoldRemove is { } hold) await hold.Task;
      if (this.Entries.GetValueOrDefault(key) != token) return false;
      return this.Entries.Remove(key);
    }
  }

  // ZINC-R5-01 (the audit's exact reproduction): only the version increment and
  // reads recover; the shared delete keeps failing. Neither pod may serve the old
  // value, and the invalidation is no longer pending only once the generation advanced.
  [Fact]
  public async Task Replay_keeps_the_invalidation_until_the_generation_advance_is_acknowledged_and_old_values_are_never_served()
  {
    var clock = new Clock();
    var store = new FakeStore();
    var podA = new AcceleratorCache(store, new CacheBreaker(clock), clock, _ => Task.CompletedTask);
    var podB = new AcceleratorCache(store, new CacheBreaker(clock), clock, _ => Task.CompletedTask);
    await podA.Fill("k", "old", TimeSpan.FromMinutes(1));
    (await podB.Get<string>("k")).Should().Be("old");

    store.FailIncrement.Add("*");
    store.FailDelete = true;
    await podA.Invalidate("k");
    podA.PendingInvalidations.Should().Be(1);

    // increment and reads recover; the delete still fails
    store.FailIncrement.Clear();
    clock.Now += TimeSpan.FromSeconds(2);
    (await podA.Get<string>("k")).Should().BeNull();
    podA.PendingInvalidations.Should().Be(0, "the generation advance was acknowledged");
    clock.Now += TimeSpan.FromSeconds(2);
    (await podB.Get<string>("k")).Should().BeNull("the peer refuses the older generation even though the value was never deleted");
    store.Data.Keys.Should().Contain(k => k.EndsWith(":k") && !k.StartsWith("ver:"), "the delete never succeeded");
  }

  [Fact]
  public async Task While_the_increment_is_still_failing_the_invalidation_stays_pending()
  {
    var clock = new Clock();
    var store = new FakeStore();
    var pod = new AcceleratorCache(store, new CacheBreaker(clock), clock, _ => Task.CompletedTask);
    store.FailIncrement.Add("*");
    store.FailDelete = true;
    await pod.Invalidate("k");
    clock.Now += TimeSpan.FromSeconds(2);
    await pod.Get<string>("k");
    pod.PendingInvalidations.Should().Be(1);
  }

  // ZINC-11: pod REPLACEMENT (not just a process restart) must not drop the repair:
  // the pending work lives in the shared durable home, not on the pod
  [Fact]
  public async Task A_replacement_pod_replays_the_invalidation_the_old_pod_left_behind()
  {
    var clock = new Clock();
    var store = new FakeStore();
    var shared = new MemoryPending();
    var podA = new AcceleratorCache(store, new CacheBreaker(clock), clock, _ => Task.CompletedTask, shared);
    await podA.Fill("k", "old", TimeSpan.FromMinutes(1));
    store.FailIncrement.Add("*");
    store.FailDelete = true;
    await podA.Invalidate("k");
    shared.Entries.Should().ContainKey("k");

    // pod A is gone; a brand-new pod (new process, no local state) takes over
    store.FailIncrement.Clear();
    store.FailDelete = false;
    var podB = new AcceleratorCache(store, new CacheBreaker(clock), clock, _ => Task.CompletedTask, shared);
    await podB.RefreshShared(); // repair discovery runs off the request path
    (await podB.Get<string>("k")).Should().BeNull("it picked the pending repair up from the shared home and replayed it");
    podB.PendingInvalidations.Should().Be(0);
    shared.Entries.Should().BeEmpty();
    (await new AcceleratorCache(store, new CacheBreaker(clock), clock, _ => Task.CompletedTask, shared).Get<string>("k")).Should().BeNull();
  }

  // a replay that is slow to finish must not clear an invalidation recorded after it began
  [Fact]
  public async Task An_older_replay_cannot_clear_a_newer_pending_invalidation()
  {
    var clock = new Clock();
    var store = new FakeStore();
    var shared = new MemoryPending();
    var pod = new AcceleratorCache(store, new CacheBreaker(clock), clock, _ => Task.CompletedTask, shared);
    store.FailIncrement.Add("*");
    store.FailDelete = true;
    await pod.Invalidate("k"); // pending, token 1
    var token1 = shared.Entries["k"];

    store.FailIncrement.Clear();
    shared.HoldRemove = new TaskCompletionSource(); // the replay stalls at its shared removal
    clock.Now += TimeSpan.FromSeconds(2);
    var replay = pod.Get<string>("k"); // replay starts: increment ok, then waits on RemoveIfToken

    await shared.RemoveStarted.Task.WaitAsync(TimeSpan.FromSeconds(10)); // deterministic: the replay is parked
    store.FailIncrement.Add("*"); // a newer failing invalidation arrives meanwhile
    await pod.Invalidate("k");
    var token2 = shared.Entries["k"];
    token2.Should().NotBe(token1);

    shared.HoldRemove.SetResult();
    await replay;
    shared.Entries.Should().ContainKey("k", "the newer pending work survived the older replay");
    shared.Entries["k"].Should().Be(token2);
    pod.PendingInvalidations.Should().Be(1);
  }

  [Fact]
  public async Task A_down_shared_home_does_not_break_invalidation_and_is_retried()
  {
    var clock = new Clock();
    var store = new FakeStore();
    var shared = new MemoryPending { Down = true };
    var pod = new AcceleratorCache(store, new CacheBreaker(clock), clock, _ => Task.CompletedTask, shared);
    store.FailIncrement.Add("*");
    store.FailDelete = true;
    await pod.Invalidate("k");
    pod.PendingInvalidations.Should().Be(1);
    shared.Down = false;
    store.FailIncrement.Clear();
    store.FailDelete = false;
    clock.Now += TimeSpan.FromSeconds(2);
    await pod.Get<string>("k");
    pod.PendingInvalidations.Should().Be(0);
  }

  // ZINC-R6-01 / R5-01: an UNVERIFIABLE generation is a miss, never a hit
  [Fact]
  public async Task A_failed_version_read_is_a_miss_even_with_a_readable_generation_zero_value()
  {
    var (c, store, _, _) = Make();
    await c.Fill("k", "old", TimeSpan.FromMinutes(1)); // envelope "0|..." with no version row
    store.FailVersionReads = true;

    (await c.Get<string>("k")).Should().BeNull("the generation cannot be verified");

    var loads = 0;
    var v = await c.GetOrLoad("k", () => { loads++; return Task.FromResult<string?>("db"); }, TimeSpan.FromMinutes(1));
    v.Should().Be("db");
    loads.Should().Be(1, "the source was read instead of serving the unverified entry");
  }

  [Fact]
  public async Task A_fill_sampled_while_the_version_read_fails_is_not_written()
  {
    var (c, store, _, _) = Make();
    store.FailVersionReads = true;
    await c.Fill("k", "v", TimeSpan.FromMinutes(1));
    store.Data.Keys.Should().NotContain(k => !k.StartsWith("ver:") && k.EndsWith(":k"));
    store.FailVersionReads = false;
    (await c.Get<string>("k")).Should().BeNull();
  }

  [Fact]
  public async Task A_malformed_version_is_unverifiable_but_an_acknowledged_missing_version_is_zero()
  {
    var (c, store, _, _) = Make();
    await c.Fill("k", "v", TimeSpan.FromMinutes(1)); // version row absent = acknowledged 0
    (await c.Get<string>("k")).Should().Be("v");
    store.Data["ver:0:k"] = "not-a-number";
    (await c.Get<string>("k")).Should().BeNull("a malformed version cannot verify the entry");
  }

  // ZINC-11: after the window expired, an overlapping forced write must not reset recovery
  [Fact]
  public async Task A_forced_write_after_expiry_cannot_close_the_breaker_before_a_normal_trial()
  {
    var clock = new Clock();
    var b = new CacheBreaker(clock);
    for (var i = 0; i < 5; i++)
      await b.Run(() => Task.FromException<int>(new InvalidOperationException()), -1);
    clock.Now += TimeSpan.FromSeconds(2.1); // window expired, no trial yet

    var (ok, _) = await b.Try(() => Task.FromResult(1), 0, force: true);
    ok.Should().BeTrue();
    // still in recovery: a failing normal trial re-opens with the DOUBLED window
    await b.Run(() => Task.FromException<int>(new InvalidOperationException()), -1);
    b.IsOpen.Should().BeTrue();
    clock.Now += TimeSpan.FromSeconds(3);
    b.IsOpen.Should().BeTrue("the second window is 4 s, not reset to 2 s by the forced write");
  }

  // ZINC-11: a peer that was ALREADY RUNNING (its first listing was empty) discovers the
  // repair another pod recorded later, without a restart
  [Fact]
  public async Task A_running_peer_discovers_pending_repairs_recorded_after_its_first_listing()
  {
    var clock = new Clock();
    var store = new FakeStore();
    var shared = new MemoryPending();
    var peer = new AcceleratorCache(store, new CacheBreaker(clock), clock, _ => Task.CompletedTask, shared);
    var writer = new AcceleratorCache(store, new CacheBreaker(clock), clock, _ => Task.CompletedTask, shared);
    await peer.Fill("k", "old", TimeSpan.FromMinutes(1));
    await peer.RefreshShared(); // first listing: empty
    peer.PendingInvalidations.Should().Be(0);

    store.FailIncrement.Add("*");
    store.FailDelete = true;
    await writer.Invalidate("k"); // the writer departs with the repair undone
    store.FailIncrement.Clear();
    store.FailDelete = false;

    await peer.RefreshShared(); // a LATER listing on the running peer
    (await peer.Get<string>("k")).Should().BeNull("the running peer adopted and replayed the repair");
    shared.Entries.Should().BeEmpty();
  }

  // ZINC-11: the audit's second reproduction — an older SUCCESSFUL invalidation must
  // not remove the newer pending token recorded while it was awaiting
  [Fact]
  public async Task An_older_successful_invalidation_cannot_clear_a_newer_pending_token()
  {
    var clock = new Clock();
    var store = new FakeStore();
    var shared = new MemoryPending();
    var pod = new AcceleratorCache(store, new CacheBreaker(clock), clock, _ => Task.CompletedTask, shared);
    store.FailIncrement.Add("*");
    store.FailDelete = true;
    await pod.Invalidate("k"); // earlier failure: token T1 pending
    var t1 = shared.Entries["k"];

    store.FailIncrement.Clear();
    store.FailDelete = false;
    store.IncrementGate = new TaskCompletionSource(); // the next (older) operation stalls at its increment
    var gate = store.IncrementGate;
    var older = pod.Invalidate("k"); // observed T1; will SUCCEED once released
    await store.GateReached.Task.WaitAsync(TimeSpan.FromSeconds(5)); // deterministically parked at the gate

    store.FailIncrement.Add("*");
    store.FailDelete = true;
    await pod.Invalidate("k"); // newer operation fails -> token T2 pending
    var t2 = shared.Entries["k"];
    t2.Should().NotBe(t1);

    store.FailIncrement.Clear();
    store.FailDelete = false;
    gate.SetResult();
    await older;

    shared.Entries["k"].Should().Be(t2, "the newer pending token survived the older success");
    pod.PendingInvalidations.Should().Be(1);
  }

  // ZINC-R7-02: connection setup that blocks synchronously cannot stall a request
  [Fact]
  public async Task A_shared_home_that_blocks_synchronously_cannot_stall_a_request_or_the_refresh_beyond_the_deadline()
  {
    // sleeping store calls hold pool threads; make sure the runner can still schedule the deadline timers
    ThreadPool.GetMinThreads(out var workers, out var io);
    ThreadPool.SetMinThreads(Math.Max(workers, 64), io);
    var clock = new Clock();
    var store = new FakeStore();
    var shared = new MemoryPending { BlockSynchronouslyFor = TimeSpan.FromSeconds(20) };
    var pod = new AcceleratorCache(store, new CacheBreaker(clock), clock, _ => Task.CompletedTask, shared);

    var sw = System.Diagnostics.Stopwatch.StartNew();
    (await pod.Get<string>("k")).Should().BeNull(); // request path: never touches the shared home
    sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2));

    store.FailIncrement.Add("*");
    store.FailDelete = true;
    sw.Restart();
    await pod.Invalidate("k"); // records pending: the shared Add blocks, but is bounded
    sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(8));

    sw.Restart();
    await pod.RefreshShared();
    sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(8));
  }

  // ZINC-R8-01: a replacement pod must not serve an old value before its first scan
  [Fact]
  public async Task Hits_are_refused_until_the_first_scan_accounts_for_a_departed_writers_repair()
  {
    var clock = new Clock();
    var store = new FakeStore();
    var shared = new MemoryPending();
    shared.Entries["k"] = "departed-writer-token"; // the writer left a durable repair
    store.Data["0:k"] = "0|\"old\""; // the stale cached value is still readable

    var pod = new AcceleratorCache(store, new CacheBreaker(clock), clock, _ => Task.CompletedTask, shared);
    (await pod.Get<string>("k")).Should().BeNull("no scan yet: the repair cannot be accounted for");
    var loads = 0;
    (await pod.GetOrLoad("k", () => { loads++; return Task.FromResult<string?>("db"); }, TimeSpan.FromMinutes(1)))
      .Should().Be("db");
    loads.Should().Be(1, "source reads proceed while the scan is outstanding");
    store.Data.Should().NotContainKey("0:k|filled", "nothing was filled before the scan");

    await pod.RefreshShared();
    (await pod.Get<string>("k")).Should().BeNull("the repair invalidated the old generation");
  }

  [Fact]
  public async Task Hits_stay_refused_while_the_scan_cannot_complete()
  {
    var clock = new Clock();
    var store = new FakeStore();
    var shared = new MemoryPending { Down = true };
    store.Data["0:k"] = "0|\"old\"";
    var pod = new AcceleratorCache(store, new CacheBreaker(clock), clock, _ => Task.CompletedTask, shared);
    await pod.RefreshShared();
    (await pod.Get<string>("k")).Should().BeNull();
    shared.Down = false;
    await pod.RefreshShared();
    (await pod.Get<string>("k")).Should().Be("old", "after a complete scan with no repairs, hits resume");
  }

  // ZINC-R8-02: background replay must run against the ACTIVE epoch
  [Fact]
  public async Task Background_replay_repairs_the_active_epoch_not_a_stale_local_one()
  {
    var clock = new Clock();
    var store = new FakeStore();
    var shared = new MemoryPending();
    shared.Entries["k"] = "tok";
    store.Data["accelerator:epoch"] = "3";
    store.Data["3:k"] = "0|\"active\""; // the active-epoch entry the repair must supersede

    var pod = new AcceleratorCache(store, new CacheBreaker(clock), clock, _ => Task.CompletedTask, shared);
    await pod.RefreshShared();

    store.Data.Should().ContainKey("ver:3:k", "the generation advanced in the ACTIVE epoch");
    (await pod.Get<string>("k")).Should().BeNull("the active cached envelope is no longer served");
    shared.Entries.Should().BeEmpty("acknowledged in the active epoch");
  }

  [Fact]
  public async Task The_durable_token_is_retained_when_the_active_epoch_cannot_be_verified()
  {
    var clock = new Clock();
    var store = new FakeStore { FailEpochReads = true };
    var shared = new MemoryPending();
    shared.Entries["k"] = "tok";
    var pod = new AcceleratorCache(store, new CacheBreaker(clock), clock, _ => Task.CompletedTask, shared);
    await pod.RefreshShared();
    shared.Entries.Should().ContainKey("k");
    store.Data.Keys.Should().NotContain(k => k.StartsWith("ver:"), "nothing was replayed against an unverified epoch");
    (await pod.Get<string>("k")).Should().BeNull();
  }

  // ZINC-R8-03: stop cancels the repair sweep, including between keys and before dispatch
  [Fact]
  public async Task A_list_that_completes_after_stop_began_dispatches_nothing()
  {
    var clock = new Clock();
    var store = new FakeStore();
    var shared = new MemoryPending { HoldList = new TaskCompletionSource() };
    shared.Entries["k"] = "tok";
    var pod = new AcceleratorCache(store, new CacheBreaker(clock), clock, _ => Task.CompletedTask, shared);
    using var stop = new CancellationTokenSource();
    var refresh = pod.RefreshShared(stop.Token);
    await shared.ListStarted.Task.WaitAsync(TimeSpan.FromSeconds(10)); // the sweep is inside the list call
    stop.Cancel(); // immediately: well inside the 250 ms shared deadline, however slow the runner
    shared.HoldList.SetResult();
    var act = async () => await refresh;
    await act.Should().ThrowAsync<OperationCanceledException>();
    store.Data.Keys.Should().NotContain(k => k.StartsWith("ver:"), "the cache was not advanced after stop");
    shared.Entries.Should().ContainKey("k", "the durable token was not removed after stop");
  }

  [Fact]
  public async Task Stop_between_keys_halts_the_replay_before_the_next_dispatch()
  {
    var clock = new Clock();
    var store = new FakeStore();
    var shared = new MemoryPending();
    for (var i = 0; i < 5; i++)
      shared.Entries["k" + i] = "tok" + i;
    using var stop = new CancellationTokenSource();
    store.OnIncrement = () => stop.Cancel(); // stop begins while the first repair is in flight
    var pod = new AcceleratorCache(store, new CacheBreaker(clock), clock, _ => Task.CompletedTask, shared);
    var act = async () => await pod.RefreshShared(stop.Token);
    await act.Should().ThrowAsync<OperationCanceledException>();
    store.Data.Keys.Count(k => k.StartsWith("ver:")).Should().Be(1, "no repair was dispatched after stop began");
  }

  // ZINC-R8-03: cancelled DURING the increment -> no delete and no epoch re-read afterwards
  [Fact]
  public async Task Stop_during_the_increment_dispatches_no_further_operation()
  {
    // Arrange
    var clock = new Clock();
    var store = new FakeStore();
    var shared = new MemoryPending();
    shared.Entries["k"] = "tok";
    store.Data["0:k"] = "0|\"cached\"";
    using var stop = new CancellationTokenSource();
    store.OnIncrement = () => stop.Cancel(); // stop begins while the increment is in flight
    var pod = new AcceleratorCache(store, new CacheBreaker(clock), clock, _ => Task.CompletedTask, shared);

    // Act
    var act = async () => await pod.RefreshShared(stop.Token);

    // Assert
    await act.Should().ThrowAsync<OperationCanceledException>();
    store.Data.Should().ContainKey("0:k", "the delete after the increment was never dispatched");
    shared.Entries.Should().ContainKey("k", "the durable token stays for the next worker");
  }
}

public class CacheBreakerRateTests
{
  private sealed class Clock : TimeProvider
  {
    public DateTimeOffset Now { get; set; } = new(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => this.Now;
  }

  [Fact]
  public async Task More_than_half_failures_of_twenty_calls_in_one_second_opens_it()
  {
    var b = new CacheBreaker(new Clock());
    // alternate so there is never a run of 5 failures: 11 failures + 9 successes
    for (var i = 0; i < 20; i++)
    {
      var fail = i % 2 == 0 || i == 19;
      await b.Run(() => fail ? throw new InvalidOperationException() : Task.FromResult(1), -1);
    }
    b.IsOpen.Should().BeTrue();
  }

  [Fact]
  public async Task Half_or_fewer_failures_keeps_it_closed()
  {
    var b = new CacheBreaker(new Clock());
    for (var i = 0; i < 20; i++)
      await b.Run(() => i % 2 == 0 ? throw new InvalidOperationException() : Task.FromResult(1), -1);
    b.IsOpen.Should().BeFalse();
  }
}
