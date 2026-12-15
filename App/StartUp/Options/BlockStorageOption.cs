using System.ComponentModel.DataAnnotations;

namespace App.StartUp.Options;

public class BlockStorageEndpoint
{
  [Required, MinLength(1)]
  public string Host { get; set; } = string.Empty;

  [Required, Range(0, ushort.MaxValue)]
  public int Port { get; set; } = 9000;

  [Required, AllowedValues("http", "https")]
  public string Scheme { get; set; } = "http";
}

public class BlockStorageOption
{
  public const string Key = "BlockStorage";

  [Required]
  public BlockStorageEndpoint Write { get; set; } = new();

  [Required]
  public BlockStorageEndpoint Read { get; set; } = new();

  // Static credentials are OPTIONAL: leave BOTH empty to use the default AWS credential chain
  // (EKS Pod Identity, IRSA, environment, instance role). Setting only one is a startup error.
  public string AccessKey { get; set; } = string.Empty;

  public string SecretKey { get; set; } = string.Empty;

  public bool UsesStaticCredentials => !string.IsNullOrEmpty(this.AccessKey) || !string.IsNullOrEmpty(this.SecretKey);

  public bool CredentialsConsistent =>
    string.IsNullOrEmpty(this.AccessKey) == string.IsNullOrEmpty(this.SecretKey);

  [Required]
  public bool UseSSL { get; set; } = false;

  [Required]
  public bool EnsureBucketCreation { get; set; } = false;

  [Required]
  public string Bucket { get; set; } = string.Empty;

  [Required, AllowedValues("Private", "Public")]
  public string Policy { get; set; } = "Private";
}
