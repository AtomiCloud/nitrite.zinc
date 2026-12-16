using Amazon.Runtime;
using Minio.Credentials;
using Minio.DataModel;

namespace App.StartUp.BlockStorage;

// Credentials from the default AWS chain (EKS Pod Identity / IRSA / environment / profile /
// instance role), used when no static key is configured. The AWS SDK refreshes expiring
// credentials itself; each call asks the chain for the current ones.
public sealed class AwsDefaultChainProvider(Func<AWSCredentials>? chain = null) : IClientProvider
{
  public static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(1);

  private readonly Lazy<AWSCredentials> credentials = new(chain ?? FallbackCredentialsFactory.GetCredentials);

  public AccessCredentials GetCredentials() => this.GetCredentialsAsync().AsTask().GetAwaiter().GetResult();

  public async ValueTask<AccessCredentials> GetCredentialsAsync()
  {
    var c = await this.credentials.Value.GetCredentialsAsync().ConfigureAwait(false);
    // the SDK owns the real expiry and refreshes ahead of it; we hand Minio a short validity so it
    // re-asks the chain often and can never hold stale rotated Pod Identity credentials
    return new AccessCredentials(c.AccessKey, c.SecretKey, c.Token, DateTime.UtcNow.Add(CacheFor));
  }
}
