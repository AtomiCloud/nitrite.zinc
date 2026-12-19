using System.Security.Cryptography;
using System.Text;
using App.StartUp.Options;
using Microsoft.Extensions.Options;

namespace App.Modules.Bookings.Data;

// Bookings.PassportKey (multi-slot plan §4.3): a keyed hash of the normalized passport number. The passport guard and
// the passport lock use only this key, so erasing the passport cannot open a hole while the booking is protected.
public interface IPassportKeyer
{
  // false = Booking:PassportKeySecret is not set: Key returns null (the row stays un-keyed and blocks activation)
  bool Configured { get; }

  // a one-way identity of the configured secret (never the secret): stored next to every key it produced
  byte[]? Identity { get; }

  byte[]? Key(string? passportNumber);

  // sets PassportKey and PassportKeyId together (both null when unconfigured or the passport is blank)
  void Stamp(BookingData data);
}

public sealed class PassportKeyer(IOptions<BookingOption> options) : IPassportKeyer
{
  private readonly byte[]? secret = options.Value.PassportKeyConfigured()
    ? Encoding.UTF8.GetBytes(options.Value.PassportKeySecret!.Trim())
    : null;

  public bool Configured => this.secret != null;

  private byte[]? identity;

  public byte[]? Identity => this.secret == null ? null : this.identity ??= ComputeIdentity(this.secret);

  public void Stamp(BookingData data)
  {
    var key = this.Key(data.Passenger?.PassportNumber);
    data.PassportKey = key;
    data.PassportKeyId = key == null ? null : this.Identity;
  }

  public const int IdentityLength = 16;

  // HMAC of a fixed label: equal for equal secrets, reveals nothing about the secret, never equal to a passport key
  public static byte[] ComputeIdentity(byte[] secret) =>
    HMACSHA256.HashData(secret, "nitrite:passport-key-identity:v1"u8.ToArray())[..IdentityLength];

  // null for a blank (erased) passport: it cannot be keyed
  public byte[]? Key(string? passportNumber) =>
    this.secret == null || string.IsNullOrWhiteSpace(passportNumber) ? null : Compute(this.secret, passportNumber);

  // trim, upper-case (invariant), drop whitespace and '-' so "a1234567", " A123 4567" and "A1234-567" share a key.
  // Over-normalizing can only merge two passports (fail closed: busy), never split one.
  public static string Normalize(string passportNumber)
  {
    var b = new StringBuilder(passportNumber.Length);
    foreach (var c in passportNumber.Trim().ToUpperInvariant())
      if (!char.IsWhiteSpace(c) && c != '-')
        b.Append(c);
    return b.ToString();
  }

  public static byte[] Compute(byte[] secret, string passportNumber) =>
    HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(Normalize(passportNumber)));
}
