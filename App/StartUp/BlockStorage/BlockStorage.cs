using Minio;

namespace App.StartUp.BlockStorage;

public class BlockStorage(
  Func<IMinioClient> readClient,
  Func<IMinioClient> writeClient,
  string bucket,
  string scheme,
  string host,
  int port
) : IBlockStorage
{
  public BlockStorage(
    IMinioClient readClient,
    IMinioClient writeClient,
    string bucket,
    string scheme,
    string host,
    int port
  )
    : this(() => readClient, () => writeClient, bucket, scheme, host, port) { }

  // evaluated per use, so rotating (Pod Identity) credentials always sign requests
  public IMinioClient ReadClient => readClient();

  public IMinioClient WriteClient => writeClient();
  public string Bucket { get; } = bucket;

  public string Scheme { get; } = scheme;

  public string Host { get; } = host;
  public int Port { get; } = port;
}
