using App.StartUp.BlockStorage;
using App.StartUp.Options;
using Minio;
using Minio.Credentials;

namespace App.StartUp.Services;

public static class BlockStorageService
{
  public static IServiceCollection AddBlockStorage(
    this IServiceCollection services,
    Dictionary<string, BlockStorageOption> o
  )
  {
    var s = new BlockStorageFactory();
    services.AddSingleton<IBlockStorageFactory>(_ => s).AutoTrace<IBlockStorageFactory>();
    foreach (var (k, v) in o)
    {
      var wm = ClientSource(v, $"{v.Write.Host}:{v.Write.Port}");
      var rm = ClientSource(v, $"{v.Read.Host}:{v.Read.Port}");
      var b = new BlockStorage.BlockStorage(rm, wm, v.Bucket, v.Read.Scheme, v.Read.Host, v.Read.Port);
      s.Add(k, b);
    }

    return services;
  }

  // Static key: one client for the life of the process. No static key: the default AWS credential
  // chain (EKS Pod Identity, IRSA, environment, instance role) through a client that is rebuilt as
  // the credentials rotate. The chain is resolved once at build so a pod with no usable identity
  // fails at startup with a clear message instead of on the first upload.
  public static Func<IMinioClient> ClientSource(BlockStorageOption v, string endpoint, IClientProvider? chain = null)
  {
    IMinioClient Base() => new MinioClient().WithEndpoint(endpoint).WithSSL(v.UseSSL);
    if (v.UsesStaticCredentials)
    {
      var fixedClient = Base().WithCredentials(v.AccessKey, v.SecretKey).Build();
      return () => fixedClient;
    }
    var rotating = new RotatingMinioClient(chain ?? Chain, Base);
    try
    {
      rotating.Get();
    }
    catch (Exception e)
    {
      throw new ApplicationException(
        "BlockStorage has no AccessKey/SecretKey and the default AWS credential chain "
          + "(EKS Pod Identity, IRSA, environment, instance role) returned no credentials",
        e
      );
    }
    return rotating.Get;
  }

  private static readonly AwsDefaultChainProvider Chain = new();
}
