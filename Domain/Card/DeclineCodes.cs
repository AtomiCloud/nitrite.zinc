namespace Domain.Card;

// A decline code reaches staff screens (Card/charges). The gateway's own value is
// provider free text, so only codes from this fixed set are ever stored or shown;
// anything else is the single word "other".
public static class DeclineCodes
{
  public const string Other = "other";

  private static readonly HashSet<string> Known =
  [
    // ours
    "late_ticket_unpaid", "capture_shortfall", "intent_cancelled", "intent_expired", "intent_mismatch",
    "intent_reference_missing", "no_intent", "partial_authorization", "attempt_unverified",
    "authentication_required", "pending_review", "declined", "capture_declined",
    // the gateway's / issuers' usual reasons
    "card_declined", "issuer_declined", "do_not_honor", "insufficient_funds", "expired_card",
    "incorrect_cvc", "invalid_card_number", "card_not_supported", "lost_card", "stolen_card",
    "suspected_fraud", "authentication_failed", "withdrawal_limit_exceeded", "amount_above_limit",
    "invalid_expiry", "restricted_card", "processing_error", "do_not_retry", "try_again_later",
    Other,
  ];

  // null stays null (nothing recorded); unknown text becomes "other"
  public static string? Safe(string? code)
  {
    var word = code?.Trim().ToLowerInvariant();
    return string.IsNullOrEmpty(word) ? null : Known.Contains(word) ? word : Other;
  }
}
