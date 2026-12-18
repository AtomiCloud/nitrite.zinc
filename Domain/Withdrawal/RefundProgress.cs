namespace Domain.Withdrawal;

// The fixed vocabulary of a card refund's gateway progress word. The gateway
// sends free text; only these words are ever stored or shown. Anything else is
// the single marker "UNRECOGNIZED", which keeps "the gateway said something we do
// not know" distinct from "confirmed in flight" (RECEIVED / ACCEPTED) without
// carrying the provider's own string anywhere.
public static class RefundProgress
{
  public const string Unrecognized = "UNRECOGNIZED";

  private static readonly HashSet<string> Known =
  [
    "RECEIVED",
    "ACCEPTED",
    "IN_FLIGHT",
    "SETTLED",
    "SUCCEEDED",
    "FAILED",
    "CANCELLED",
    Unrecognized,
  ];

  public static string Normalize(string? raw)
  {
    var word = raw?.Trim().ToUpperInvariant();
    return word != null && Known.Contains(word) ? word : Unrecognized;
  }

  // historical rows (stored before normalisation) projected for a reader
  public static string? Safe(string? stored) => stored == null ? null : Normalize(stored);
}
