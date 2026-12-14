using App.StartUp.Options;
using StackExchange.Redis;

namespace App.StartUp.Services;

// StackExchange.Redis client with the accelerator's fail-fast policy
// (cache-and-drain.md §1 per-client table): Resp2, BacklogPolicy.FailFast,
// AbortOnConnectFail=false, 300 ms connect, 50 ms calls, no client retries.
public sealed class RedisAcceleratorStore(CacheOption config) : IAcceleratorStore, IAsyncDisposable
{
  private const string FillScript =
    "local v = redis.call('GET', KEYS[1]) if v == false then v = '0' end "
    + "if tonumber(v) == tonumber(ARGV[1]) then "
    + "redis.call('SET', KEYS[2], ARGV[2], 'PX', ARGV[3]) return 1 end return 0";

  // ownership of every client this store ever starts (acquire/swap/close are atomic)
  private readonly ClientOwner<ConnectionMultiplexer> owner =
    new(() => ConnectionMultiplexer.ConnectAsync(Options(config)), TimeSpan.FromSeconds(1));

  internal static ConfigurationOptions Options(CacheOption c)
  {
    var o = new ConfigurationOptions
    {
      AbortOnConnectFail = false,
      ConnectTimeout = 300,
      SyncTimeout = 50,
      AsyncTimeout = 50,
      ConnectRetry = 0,
      Protocol = RedisProtocol.Resp2,
      BacklogPolicy = BacklogPolicy.FailFast,
      Ssl = c.SSL,
      Password = c.Password,
      User = c.User,
      AllowAdmin = c.AllowAdmin,
      ReconnectRetryPolicy = new LinearRetry(1000),
    };
    foreach (var endpoint in c.Endpoints)
      o.EndPoints.Add(endpoint);
    return o;
  }

  private async Task<IDatabase> Db() => (await this.owner.Acquire()).GetDatabase();

  public async Task<string?> Get(string key) => (string?)await (await this.Db()).StringGetAsync(key);

  public async Task Set(string key, string value, TimeSpan ttl) =>
    await (await this.Db()).StringSetAsync(key, value, ttl);

  public async Task<bool> Delete(string key) => await (await this.Db()).KeyDeleteAsync(key);

  public async Task<long> Increment(string key) => await (await this.Db()).StringIncrementAsync(key);

  public async Task<bool> SetIfVersion(string versionKey, long expected, string key, string value, TimeSpan ttl)
  {
    var r = await (await this.Db()).ScriptEvaluateAsync(
      FillScript,
      [versionKey, key],
      [expected, value, (long)ttl.TotalMilliseconds]
    );
    return (long)r == 1;
  }

  public void Replace() => this.owner.Replace();

  // explicit async close of every client this store started, including one still opening
  public async ValueTask DisposeAsync() =>
    await this.owner.CloseAsync(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1));
}
