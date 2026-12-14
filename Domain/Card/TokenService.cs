using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Domain.Card;

public enum CardTokenError
{
  None,
  Invalid,
  Expired,
}

public record CardToken(string UserId, Guid CardId, DateTime InvalidAt);

// CARD-V1 section 2.7: HMAC-SHA256 over (userId, cardId, invalidAt) with
// Payment:Card:EmailTokenKey, valid 14 days. It only works while that card is
// still Invalid at that invalidAt, so it is single-use (checked by the caller).
public class CardTokenSigner(CardSettings settings, TimeProvider clock)
{
  private sealed record Payload(string U, Guid C, long I, long E);

  private static string B64(byte[] b) =>
    Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

  private static byte[]? UnB64(string s)
  {
    try
    {
      var t = s.Replace('-', '+').Replace('_', '/');
      t = t.PadRight(t.Length + ((4 - (t.Length % 4)) % 4), '=');
      return Convert.FromBase64String(t);
    }
    catch (FormatException)
    {
      return null;
    }
  }

  private byte[] Sign(string body) =>
    HMACSHA256.HashData(Encoding.UTF8.GetBytes(settings.EmailTokenKey), Encoding.UTF8.GetBytes(body));

  public string Create(string userId, Guid cardId, DateTime invalidAt)
  {
    if (string.IsNullOrEmpty(settings.EmailTokenKey))
      throw new InvalidOperationException("Payment:Card:EmailTokenKey is not configured");
    var exp = clock.GetUtcNow().AddDays(settings.TokenValidDays).ToUnixTimeMilliseconds();
    var payload = new Payload(
      userId,
      cardId,
      new DateTimeOffset(DateTime.SpecifyKind(invalidAt, DateTimeKind.Utc)).ToUnixTimeMilliseconds(),
      exp
    );
    var body = B64(JsonSerializer.SerializeToUtf8Bytes(payload));
    return $"{body}.{B64(this.Sign(body))}";
  }

  public (CardToken? Token, CardTokenError Error) Verify(string? token)
  {
    if (string.IsNullOrEmpty(settings.EmailTokenKey) || string.IsNullOrWhiteSpace(token))
      return (null, CardTokenError.Invalid);
    var parts = token.Trim().Split('.');
    if (parts.Length != 2)
      return (null, CardTokenError.Invalid);
    var sig = UnB64(parts[1]);
    if (sig == null || !CryptographicOperations.FixedTimeEquals(sig, this.Sign(parts[0])))
      return (null, CardTokenError.Invalid);
    var raw = UnB64(parts[0]);
    Payload? p;
    try
    {
      p = raw == null ? null : JsonSerializer.Deserialize<Payload>(raw);
    }
    catch (JsonException)
    {
      return (null, CardTokenError.Invalid);
    }
    if (p == null || string.IsNullOrEmpty(p.U) || p.C == Guid.Empty)
      return (null, CardTokenError.Invalid);
    if (clock.GetUtcNow().ToUnixTimeMilliseconds() > p.E)
      return (null, CardTokenError.Expired);
    return (
      new CardToken(p.U, p.C, DateTimeOffset.FromUnixTimeMilliseconds(p.I).UtcDateTime),
      CardTokenError.None
    );
  }
}
