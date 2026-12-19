using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using CSharp_Result;

namespace Domain.Booking;

// One append-only line of the audit trail of "did KTMB take our money?" for one buy attempt of a feature row. Tin
// writes a line for every check it makes on its backoff schedule; nothing ever updates or deletes one.
public record BookingPaymentCheck(
  Guid Id,
  Guid BookingId,
  Guid AttemptId,
  DateTimeOffset CheckedAt,
  string Outcome,
  string Reason,
  JsonElement Detail
);

public record BookingPaymentCheckRequest(
  [property: JsonPropertyName("outcome")] string? Outcome,
  [property: JsonPropertyName("reason")] string? Reason,
  [property: JsonPropertyName("detail")] JsonElement Detail
);

public static class BookingPaymentChecks
{
  public const int MaxDetailBytes = 4096;
  public const int MaxReasonLength = 64;
  public const string NotPaid = "not_paid";
  public const string KtmbWalletUnchanged = "ktmb_wallet_unchanged";

  public static readonly IReadOnlyList<string> Outcomes =
    ["waiting", "paid", NotPaid, "money_taken", "unclear", "limit_reached"];

  private static readonly JsonSerializerOptions Compact = new()
  {
    // keep non-ASCII text as it is, so the bound is the size of the bytes tin sent, not of an escaped copy
    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
  };

  public static BookingSubmitException Invalid(string message) => new(400, "invalid_payment_check", message);

  // null = valid; otherwise the reason it is refused (a 400 invalid_payment_check)
  public static string? Problem(BookingPaymentCheckRequest? request)
  {
    if (request == null)
      return "A payment check needs an outcome, a reason and a detail object";
    if (request.Outcome == null || !Outcomes.Contains(request.Outcome))
      return $"outcome must be one of {string.Join(", ", Outcomes)}";
    if (!ValidReason(request.Reason))
      return "reason must be 1 to 64 characters of a-z, 0-9 and _";
    if (request.Detail.ValueKind != JsonValueKind.Object)
      return "detail must be a JSON object";
    if (HasNul(request.Detail))
      return "detail must not contain the NUL character";
    if (DetailBytes(request.Detail) > MaxDetailBytes)
      return $"detail must be at most {MaxDetailBytes} bytes";
    return null;
  }

  // explicit character test: a regex `$` would also accept a trailing newline
  public static bool ValidReason(string? reason) =>
    reason is { Length: >= 1 and <= MaxReasonLength } && reason.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_');

  public static int DetailBytes(JsonElement detail) => JsonSerializer.SerializeToUtf8Bytes(detail, Compact).Length;

  // Postgres jsonb cannot hold a NUL character: refuse it instead of failing the insert
  private static bool HasNul(JsonElement e)
  {
    switch (e.ValueKind)
    {
      case JsonValueKind.String:
        return e.GetString()!.Contains('\0');
      case JsonValueKind.Object:
        foreach (var p in e.EnumerateObject())
          if (p.Name.Contains('\0') || HasNul(p.Value))
            return true;
        return false;
      case JsonValueKind.Array:
        foreach (var i in e.EnumerateArray())
          if (HasNul(i))
            return true;
        return false;
      default:
        return false;
    }
  }

  public static JsonElement Parse(string json)
  {
    using var doc = JsonDocument.Parse(json);
    return doc.RootElement.Clone();
  }

  public static string Serialize(JsonElement detail) => JsonSerializer.Serialize(detail, Compact);
}

// The proof tin brings that KTMB did not take the money of a buy attempt whose Pay outcome was unclear. Every figure
// is what tin read from KTMB; zinc re-checks the arithmetic and the timing, it cannot check KTMB itself.
public record KtmbNotPaidProof
{
  [JsonRequired, JsonPropertyName("walletBeforeCents")] public long WalletBeforeCents { get; init; }

  [JsonRequired, JsonPropertyName("walletAfterCents")] public long WalletAfterCents { get; init; }

  [JsonRequired, JsonPropertyName("fareCents")] public long FareCents { get; init; }

  [JsonRequired, JsonPropertyName("otherDebitsCents")] public long OtherDebitsCents { get; init; }

  // when the wallet reading was taken
  [JsonRequired, JsonPropertyName("readingAt")] public DateTimeOffset ReadingAt { get; init; }

  // when the KTMB seat hold of the attempt ran out: nothing can be charged for it afterwards
  [JsonRequired, JsonPropertyName("holdExpiresAt")] public DateTimeOffset HoldExpiresAt { get; init; }

  // ticket-list scans (after the hold expired) that showed no ticket of this attempt
  [JsonRequired, JsonPropertyName("cleanScans")] public int CleanScans { get; init; }

  [JsonRequired, JsonPropertyName("firstCleanScanAt")] public DateTimeOffset FirstCleanScanAt { get; init; }

  [JsonRequired, JsonPropertyName("lastCleanScanAt")] public DateTimeOffset LastCleanScanAt { get; init; }

  public const int MinCleanScans = 2;
  public static readonly TimeSpan MinScanSpan = TimeSpan.FromMinutes(10);
  public static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(1);

  // null = the proof holds; otherwise the first rule it breaks (a 400 invalid_proof)
  public string? Problem(DateTimeOffset payStartedAt, DateTimeOffset now)
  {
    if (this.FareCents <= 0)
      return "fareCents must be positive";
    if (this.OtherDebitsCents < 0)
      return "otherDebitsCents must not be negative";
    // Int128: the difference of two longs can overflow a long
    if ((Int128)this.WalletAfterCents != (Int128)this.WalletBeforeCents - this.OtherDebitsCents)
      return "walletAfterCents must equal walletBeforeCents minus otherDebitsCents: the wallet changed by more than the other debits";
    if (this.CleanScans < MinCleanScans)
      return $"at least {MinCleanScans} clean scans are required";
    var latest = now + ClockSkew;
    if (!(payStartedAt <= this.HoldExpiresAt && this.HoldExpiresAt <= this.FirstCleanScanAt
      && this.FirstCleanScanAt <= this.LastCleanScanAt && this.LastCleanScanAt <= latest))
      return "the pay start, the hold expiry and the clean scans must be in that order and not in the future";
    if (this.LastCleanScanAt - this.FirstCleanScanAt < MinScanSpan)
      return $"the clean scans must span at least {(int)MinScanSpan.TotalMinutes} minutes";
    if (!(this.HoldExpiresAt <= this.ReadingAt && this.ReadingAt <= latest))
      return "the wallet reading must be taken after the hold expired and not in the future";
    return null;
  }

  public static BookingSubmitException Invalid(string message) => new(400, "invalid_proof", message);
}

public static class KtmbNotPaidRules
{
  // the state a "KTMB did not take the money" resolution may reopen; anything else is 409 stale
  public static Result<int> CheckState(BookingPrincipal b, Guid attemptId, Guid payToken) =>
    MultiSlotBooking.IsFeature(b) && b.Status.Status == BookStatus.Recovering
    && b.Complete.BookingNumber == null && attemptId != Guid.Empty && payToken != Guid.Empty
    && b.BuyAttemptId == attemptId && b.PayStartedAt != null && b.PayToken == payToken
      ? 0
      : MultiSlotBooking.Refuse("stale", "The row is not a recovering feature booking holding this attempt's pay fence");
}
