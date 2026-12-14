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
    public bool FailDelete { get; set; }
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

    public Task<long> Increment(string key)
    {
      this.Gate();
      var n = long.Parse(this.Data.GetValueOrDefault(key, "0")) + 1;
      this.Data[key] = n.ToString();
      return Task.FromResult(n);
    }

    public Task<bool> SetIfEpoch(string epochKey, long expected, string key, string value, TimeSpan ttl)
    {
      this.Gate();
      if (long.Parse(this.Data.GetValueOrDefault(epochKey, "0")) != expected)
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
    var (c, store, breaker, clock) = Make();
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
