namespace Domain.Payment;

// The gateway sends the status and the currency of a deposit as free text. Only a
// fixed vocabulary is stored for new events and shown to staff; anything else is
// the single marker "UNRECOGNIZED" (status) or "XXX" (currency, the ISO 4217
// code for "no currency"). Credit and replay decisions use the verified
// "SUCCEEDED" status and are unaffected.
public static class PaymentVocabulary
{
  public const string Unrecognized = "UNRECOGNIZED";
  public const string UnknownCurrency = "XXX";

  public static readonly IReadOnlyList<string> KnownStatuses =
  [
    "REQUIRES_PAYMENT_METHOD",
    "REQUIRES_CUSTOMER_ACTION",
    "REQUIRES_CAPTURE",
    "PENDING",
    "PENDING_REVIEW",
    "AUTHORIZED",
    "CAPTURE_REQUESTED",
    "PAID",
    "SUCCEEDED",
    "CANCELLED",
    "EXPIRED",
    "FAILED",
    Unrecognized,
  ];

  private static readonly HashSet<string> Statuses = new(KnownStatuses);

  // ISO 4217 codes a deposit can plausibly be made in
  private static readonly HashSet<string> Currencies =
  [
    "SGD", "MYR", "USD", "EUR", "GBP", "AUD", "NZD", "CAD", "HKD", "JPY", "CNY", "THB", "IDR",
    "PHP", "VND", "INR", "KRW", "TWD", "CHF", "SEK", "NOK", "DKK", "AED", "SAR", "ZAR", "BRL",
    "MXN", "ILS", "PLN", "CZK", "HUF", "TRY",
  ];

  public static string Status(string? raw)
  {
    var word = raw?.Trim().ToUpperInvariant();
    return word != null && Statuses.Contains(word) ? word : Unrecognized;
  }

  public static string Currency(string? raw)
  {
    var code = raw?.Trim().ToUpperInvariant();
    return code != null && Currencies.Contains(code) ? code : UnknownCurrency;
  }

  // status history keyed by status: projected keys can collide (two unknown words
  // both become UNRECOGNIZED), the latest time wins
  public static Dictionary<string, T> History<T>(IEnumerable<KeyValuePair<string, T>> stored)
    where T : IComparable<T> =>
    stored
      .GroupBy(x => Status(x.Key))
      .ToDictionary(g => g.Key, g => g.Select(x => x.Value).Max()!);
}
