using Minio;
using Minio.Credentials;

namespace App.StartUp.BlockStorage;

// Minio signs every request with the access key / secret / session token the client was BUILT
// with, so rotating credentials (EKS Pod Identity) need a rebuilt client. This hands out a client
// built from the provider's current credentials, rebuilding it once they are older than `maxAge`
// (the old client is disposed after a grace period so in-flight calls finish).
public sealed class RotatingMinioClient(
  IClientProvider provider,
  Func<IMinioClient> baseClient,
  TimeProvider? clock = null,
  TimeSpan? maxAge = null
)
{
  public static readonly TimeSpan DefaultMaxAge = TimeSpan.FromSeconds(60);
  public static readonly TimeSpan DisposeGrace = TimeSpan.FromSeconds(30);

  private readonly object gate = new();
  private readonly TimeProvider time = clock ?? TimeProvider.System;
  private readonly TimeSpan age = maxAge ?? DefaultMaxAge;
  private IMinioClient? current;
  private DateTimeOffset builtAt;

  public int Builds { get; private set; }

  public IMinioClient Get()
  {
    lock (this.gate)
    {
      var now = this.time.GetUtcNow();
      if (this.current is not null && now - this.builtAt < this.age)
        return this.current;
      var c = provider.GetCredentials();
      var next = baseClient().WithCredentials(c.AccessKey, c.SecretKey);
      if (!string.IsNullOrEmpty(c.SessionToken))
        next = next.WithSessionToken(c.SessionToken);
      next = next.Build();
      var old = this.current;
      this.current = next;
      this.builtAt = now;
      this.Builds++;
      if (old is IDisposable d)
        _ = Task.Delay(DisposeGrace).ContinueWith(_ => d.Dispose(), TaskScheduler.Default);
      return next;
    }
  }
}
