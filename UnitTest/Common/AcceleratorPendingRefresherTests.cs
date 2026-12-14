using App.StartUp.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace UnitTest.Common;

// ZINC-R8-03 through the HOSTED worker: stopping the host cancels the in-flight sweep
public class AcceleratorPendingRefresherTests
{
  private sealed class Store : IAcceleratorStore
  {
    public int Increments;
    public Task<string?> Get(string key) => Task.FromResult<string?>(null);
    public Task Set(string key, string value, TimeSpan ttl) => Task.CompletedTask;
    public Task<bool> Delete(string key) => Task.FromResult(true);
    public Task<long> Increment(string key) => Task.FromResult((long)Interlocked.Increment(ref this.Increments));
    public Task<bool> SetIfVersion(string versionKey, long expected, string key, string value, TimeSpan ttl) =>
      Task.FromResult(true);
    public void Replace() { }
  }

  private sealed class Pending : IPendingStore
  {
    public readonly TaskCompletionSource Release = new();
    public readonly TaskCompletionSource Listing = new();
    public readonly Dictionary<string, string> Entries = new() { ["k"] = "tok" };
    public Task Add(string key, string token) => Task.CompletedTask;
    public Task EnsurePresent(string key, string token) => Task.CompletedTask;
    public async Task<IReadOnlyDictionary<string, string>> List()
    {
      this.Listing.TrySetResult();
      await this.Release.Task;
      return new Dictionary<string, string>(this.Entries);
    }
    public Task<bool> RemoveIfToken(string key, string token) => Task.FromResult(this.Entries.Remove(key));
  }

  [Fact]
  public async Task A_list_completing_after_StopAsync_began_does_not_advance_the_cache_or_remove_the_token()
  {
    var store = new Store();
    var pending = new Pending();
    var cache = new AcceleratorCache(store, new CacheBreaker(TimeProvider.System), TimeProvider.System, null, pending);
    var worker = new AcceleratorPendingRefresher(cache, NullLogger<AcceleratorPendingRefresher>.Instance);

    await worker.StartAsync(CancellationToken.None);
    await pending.Listing.Task.WaitAsync(TimeSpan.FromSeconds(5)); // the sweep is mid-list
    var stopping = worker.StopAsync(CancellationToken.None);
    pending.Release.SetResult(); // the list completes AFTER stop began
    await stopping.WaitAsync(TimeSpan.FromSeconds(5));

    store.Increments.Should().Be(0, "no repair was dispatched after stop began");
    pending.Entries.Should().ContainKey("k", "the durable token was not removed");
  }
}
