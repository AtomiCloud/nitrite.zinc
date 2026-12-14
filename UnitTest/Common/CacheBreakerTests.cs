using App.StartUp.Services;
using FluentAssertions;

namespace UnitTest.Common;

// ZINC-11: bounded, fail-open accelerator calls (cache-and-drain.md §1)
public class CacheBreakerTests
{
  private sealed class ManualClock : TimeProvider
  {
    public DateTimeOffset Now { get; set; } = new(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => this.Now;
  }

  private static Task<int> Boom() => throw new InvalidOperationException("cache down");

  [Fact]
  public async Task A_failing_call_returns_the_fallback()
  {
    var b = new CacheBreaker();
    (await b.Run(Boom, -1)).Should().Be(-1);
  }

  [Fact]
  public async Task A_slow_call_is_cut_at_the_call_timeout_and_falls_back()
  {
    var b = new CacheBreaker();
    var sw = System.Diagnostics.Stopwatch.StartNew();
    var r = await b.Run(async () => { await Task.Delay(5000); return 1; }, -1);
    r.Should().Be(-1);
    sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1));
  }

  [Fact]
  public async Task Five_consecutive_failures_open_it_and_open_calls_skip_the_cache()
  {
    var clock = new ManualClock();
    var b = new CacheBreaker(clock);
    var calls = 0;
    Task<int> Counted() { calls++; throw new InvalidOperationException(); }
    for (var i = 0; i < 5; i++)
      await b.Run(Counted, -1);
    b.IsOpen.Should().BeTrue();

    (await b.Run(Counted, -1)).Should().Be(-1);
    calls.Should().Be(5, "an open breaker does not touch the cache");
  }

  [Fact]
  public async Task It_closes_after_the_open_window_and_a_success_resets_it()
  {
    var clock = new ManualClock();
    var b = new CacheBreaker(clock);
    for (var i = 0; i < 5; i++)
      await b.Run(Boom, -1);
    b.IsOpen.Should().BeTrue();

    clock.Now += TimeSpan.FromSeconds(2.1);
    b.IsOpen.Should().BeFalse();
    (await b.Run(() => Task.FromResult(7), -1)).Should().Be(7);
    b.IsOpen.Should().BeFalse();
  }

  [Fact]
  public async Task A_failed_trial_reopens_with_a_doubled_window_capped_at_eight_seconds()
  {
    var clock = new ManualClock();
    var b = new CacheBreaker(clock);
    for (var i = 0; i < 5; i++)
      await b.Run(Boom, -1);
    clock.Now += TimeSpan.FromSeconds(2.1);
    await b.Run(Boom, -1); // trial fails: 4 s
    clock.Now += TimeSpan.FromSeconds(3);
    b.IsOpen.Should().BeTrue();
    clock.Now += TimeSpan.FromSeconds(1.1);
    b.IsOpen.Should().BeFalse();
    await b.Run(Boom, -1); // 8 s
    await Task.Yield();
    clock.Now += TimeSpan.FromSeconds(7);
    b.IsOpen.Should().BeTrue();
    clock.Now += TimeSpan.FromSeconds(1.1);
    b.IsOpen.Should().BeFalse();
    await b.Run(Boom, -1); // stays capped at 8 s
    clock.Now += TimeSpan.FromSeconds(7);
    b.IsOpen.Should().BeTrue();
  }
}
