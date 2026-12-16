using System.ComponentModel.DataAnnotations;

namespace App.StartUp.Options;

public class EncryptionOption
{
  public const string Key = "Encryption";

  public const string MissingMessage =
    "Encryption:Secret is not set. Provide it through the environment variable Atomi_Encryption__Secret "
    + "(a secret value of exactly 16, 24 or 32 ASCII characters); it has no default and must never be committed.";

  // empty by default on purpose: every deployment must supply its own
  public string Secret { get; set; } = string.Empty;

  public bool IsSet => !string.IsNullOrWhiteSpace(this.Secret);

  // AES-128/192/256 key sizes, as UTF-8 bytes (what the Encryptor uses)
  public bool IsValidKeyLength => System.Text.Encoding.UTF8.GetByteCount(this.Secret) is 16 or 24 or 32;
}
