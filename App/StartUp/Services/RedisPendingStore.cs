using StackExchange.Redis;

namespace App.StartUp.Services;

// Pending invalidations live in the durable-signal Redis (the STREAM cache), a
// separate dependency from the accelerator cache they repair.
public sealed class RedisPendingStore(Func<IDatabase> db) : IPendingStore
{
  private const string Hash = "nitrite:accelerator:pending";

  private const string RemoveIfTokenScript =
    "if redis.call('HGET', KEYS[1], ARGV[1]) == ARGV[2] then return redis.call('HDEL', KEYS[1], ARGV[1]) end return 0";

  public async Task Add(string key, string token) => await db().HashSetAsync(Hash, key, token);

  public async Task EnsurePresent(string key, string token) =>
    await db().HashSetAsync(Hash, key, token, When.NotExists);

  public async Task<IReadOnlyDictionary<string, string>> List() =>
    (await db().HashGetAllAsync(Hash)).ToDictionary(e => (string)e.Name!, e => (string)e.Value!);

  public async Task<bool> RemoveIfToken(string key, string token) =>
    (long)await db().ScriptEvaluateAsync(RemoveIfTokenScript, [Hash], [key, token]) == 1;
}
