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
    if (Unstorable(request.Detail))
      return "detail must not contain the NUL character, a non-finite number or a number with an exponent beyond 30";
    if (DetailBytes(request.Detail) > MaxDetailBytes)
      return $"detail must be at most {MaxDetailBytes} bytes";
    return null;
  }

  // explicit character test: a regex `$` would also accept a trailing newline
  public static bool ValidReason(string? reason) =>
    reason is { Length: >= 1 and <= MaxReasonLength } && reason.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_');

  public static int DetailBytes(JsonElement detail) => JsonSerializer.SerializeToUtf8Bytes(detail, Compact).Length;

  public const int MaxExponent = 30;

  // What jsonb cannot hold or would blow up: a NUL character (refused by Postgres), a number that is not a finite
  // double, and a number written with a huge exponent (jsonb stores it expanded, so 1e-300 grows 300-fold and an
  // enormous one overflows numeric). Refused here as a 400 instead of failing the insert or growing past the bound.
  private static bool Unstorable(JsonElement e)
  {
    switch (e.ValueKind)
    {
      case JsonValueKind.String:
        return e.GetString()!.Contains('\0');
      case JsonValueKind.Number:
        return !e.TryGetDouble(out var d) || !double.IsFinite(d) || ExponentTooLarge(e.GetRawText());
      case JsonValueKind.Object:
        foreach (var p in e.EnumerateObject())
          if (p.Name.Contains('\0') || Unstorable(p.Value))
            return true;
        return false;
      case JsonValueKind.Array:
        foreach (var i in e.EnumerateArray())
          if (Unstorable(i))
            return true;
        return false;
      default:
        return false;
    }
  }

  private static bool ExponentTooLarge(string number)
  {
    var at = number.IndexOfAny(['e', 'E']);
    return at >= 0 && !(int.TryParse(number.AsSpan(at + 1), System.Globalization.NumberStyles.AllowLeadingSign,
      System.Globalization.CultureInfo.InvariantCulture, out var exponent) && Math.Abs(exponent) <= MaxExponent);
  }

  // The body is read here, not by model binding, so a wrong type or a missing field is the documented
  // 400 invalid_payment_check and not a generic binding error.
  public static Result<BookingPaymentCheckRequest> ParseRequest(JsonElement body)
  {
    // a JSON null body reaches here as a default (undefined) element
    if (body.ValueKind != JsonValueKind.Object)
      return Invalid("A payment check needs an outcome, a reason and a detail object");
    try
    {
      var request = JsonSerializer.Deserialize<BookingPaymentCheckRequest>(body.GetRawText());
      return Problem(request) is { } problem ? Invalid(problem) : request!;
    }
    catch (JsonException)
    {
      return Invalid("outcome and reason must be strings and detail a JSON object");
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
    // Tin no longer subtracts other purchases' fares (KTMB's balance view can lag): the wallet must not have moved at
    // all. The field stays in the body for compatibility and must be exactly 0.
    if (this.OtherDebitsCents != 0)
      return "otherDebitsCents must be 0";
    if (this.WalletAfterCents != this.WalletBeforeCents)
      return "walletAfterCents must equal walletBeforeCents: the wallet moved";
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

  // as BookingPaymentChecks.ParseRequest: a missing or mistyped field is the documented 400 invalid_proof
  public static Result<KtmbNotPaidProof> Parse(JsonElement body)
  {
    if (body.ValueKind != JsonValueKind.Object)
      return Invalid("The proof must be a JSON object");
    try
    {
      return JsonSerializer.Deserialize<KtmbNotPaidProof>(body.GetRawText())
        ?? (Result<KtmbNotPaidProof>)Invalid("The proof is required");
    }
    catch (JsonException e)
    {
      return Invalid("Every proof field is required and must have its documented type: " + e.Message);
    }
  }
}

public static class KtmbNotPaidRules
{
  public const int DefaultDepartureBufferMinutes = 15;

  // The attempt's train (row Date + Time, Singapore time) departs within the buffer or has departed: nothing may be
  // reopened for a train that is about to leave or gone.
  public static bool PastCutoff(DateOnly date, TimeOnly time, DateTimeOffset now, TimeSpan buffer) =>
    BookingPurchaseTiming.LeadTime(date, time, now) <= buffer;

  public const int DefaultMaxHours = 24;

  // The fence is older than the longest an unclear attempt may be resolved automatically: after that, humans decide.
  public static bool TooOld(DateTimeOffset payStartedAt, DateTimeOffset now, TimeSpan maxAge) => now > payStartedAt + maxAge;

  public static BookingSubmitException PastCutoffRefusal() => MultiSlotBooking.Refuse("past_cutoff",
    "The attempt's train departs too soon (or has departed), or the unclear payment is too old: a human must decide");

  // the state a "KTMB did not take the money" resolution may reopen; anything else is 409 stale
  public static Result<int> CheckState(BookingPrincipal b, Guid attemptId, Guid payToken) =>
    MultiSlotBooking.IsFeature(b) && b.Status.Status == BookStatus.Recovering
    && b.Complete.BookingNumber == null && attemptId != Guid.Empty && payToken != Guid.Empty
    && b.BuyAttemptId == attemptId && b.PayStartedAt != null && b.PayToken == payToken
      ? 0
      : MultiSlotBooking.Refuse("stale", "The row is not a recovering feature booking holding this attempt's pay fence");
}
