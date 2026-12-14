using App.StartUp.Options;
using App.StartUp.Services;
using FluentAssertions;

namespace UnitTest.Common;

// ZINC-04: owned-client ownership through swap and drain (no Redis needed: the
// endpoint is a closed local port; connects are lazy and never abort)
public class RedisAcceleratorStoreLifecycleTests
{
  private static RedisAcceleratorStore Store() =>
    new(new CacheOption { Endpoints = ["127.0.0.1:1"], AbortConnect = false });

  [Fact]
  public async Task After_close_acquisition_is_refused_and_a_swap_is_a_no_op()
  {
    var store = Store();
    await store.DisposeAsync();

    var act = () => store.Get("k");
    await act.Should().ThrowAsync<ObjectDisposedException>();
    store.Replace(); // must not build a client that nobody will ever close
    await store.DisposeAsync(); // a second close is a no-op
  }

  [Fact]
  public async Task A_client_swapped_out_before_shutdown_is_waited_for_not_leaked()
  {
    var store = Store();
    await store.Get("warm").ContinueWith(_ => { }); // opens a client (the call itself fails: nothing listens)
    store.Replace(); // the opened client is retired and closes after a short grace
    var sw = System.Diagnostics.Stopwatch.StartNew();
    await store.DisposeAsync(); // returns only after the retired client's close was observed
    sw.Elapsed.Should().BeGreaterThan(TimeSpan.FromMilliseconds(500));
  }

  [Fact]
  public async Task Concurrent_swaps_and_shutdown_never_hand_out_a_closed_client()
  {
    var store = Store();
    var swaps = Task.Run(() =>
    {
      for (var i = 0; i < 50; i++)
        store.Replace();
    });
    var close = store.DisposeAsync().AsTask();
    await Task.WhenAll(swaps, close);
    var act = () => store.Get("k");
    await act.Should().ThrowAsync<ObjectDisposedException>();
  }
}
