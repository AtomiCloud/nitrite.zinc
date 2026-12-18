using System.Text.RegularExpressions;
using Domain.Transaction;

namespace Domain.Pii;

// Makes stored free text safe to show to someone who is not the data's owner.
// Ledger descriptions are written for the customer ("...to the PayNow account
// 91234567") and staff can also type free text into transfers; both can carry
// personal details, including rows written long before masking existed. This
// runs at READ time, so it covers history and anything typed later.
public static partial class PiiText
{
  public const string AdjustmentText = "Administrative balance adjustment (details hidden)";

  [GeneratedRegex(@"PayNow account\s+(\S+?)(?=[\s.,;:]|$)", RegexOptions.IgnoreCase)]
  private static partial Regex PayNowAccount();

  [GeneratedRegex(@"[^\s@<>()]+@[^\s@<>()]+\.[^\s@<>()]+")]
  private static partial Regex EmailLike();

  [GeneratedRegex(@"\+?\d[\d \-]{6,}\d")]
  private static partial Regex LongNumber();

  // letter + 7 digits + letter, as on a passport
  [GeneratedRegex(@"(?<![A-Za-z0-9])[A-Za-z][0-9]{7}[A-Za-z](?![A-Za-z0-9])")]
  private static partial Regex PassportLike();

  public const string BookingRequestText = "Booking service purchased (passenger details hidden)";
  public const string PriorityFeeChargeText = "Priority queue fee charged (passenger details hidden)";
  public const string PriorityFeeRefundText = "Priority queue fee refunded (passenger details hidden)";

  // `name` is the entry's fixed title; it only tells a priority fee charge from its refund
  // staff-typed free text that is not a ledger entry (discount names, descriptions): emails
  // and long numbers are masked. A bare name cannot be recognised by pattern, so such text
  // is also refused at write time (LooksPersonal); this read-side scrub covers older rows.
  public static string SafeText(string? text)
  {
    var value = text ?? string.Empty;
    value = EmailLike().Replace(value, m => PiiMask.Email(m.Value));
    value = PassportLike().Replace(value, m => PiiMask.Passport(m.Value));
    return LongNumber().Replace(value, m => PiiMask.Phone(m.Value));
  }

  public static bool LooksPersonal(string? text) =>
    !string.IsNullOrEmpty(text)
    && (EmailLike().IsMatch(text) || LongNumber().IsMatch(text) || PassportLike().IsMatch(text));

  public static string SafeTransactionDescription(string? description, TransactionType type, string? name = null)
  {
    // Zinc <= v1.75.2 wrote the passenger's full name into these descriptions. A name
    // cannot be recognised by pattern, so the whole text is replaced by a fixed one
    // per kind (the amount, direction and date stay available on the booking).
    if (type == TransactionType.BookingRequest)
      return BookingRequestText;
    if (type == TransactionType.PriorityFee)
      return name != null && name.Contains("Refund", StringComparison.OrdinalIgnoreCase)
        ? PriorityFeeRefundText
        : PriorityFeeChargeText;

    // staff-typed text: replaced outright, it cannot be scrubbed reliably
    if (type is TransactionType.Transfer or TransactionType.Promotional)
      return AdjustmentText;

    var text = description ?? string.Empty;
    text = PayNowAccount().Replace(text, m => m.Value[..(m.Groups[1].Index - m.Index)] + PiiMask.Phone(m.Groups[1].Value));
    text = EmailLike().Replace(text, m => PiiMask.Email(m.Value));
    text = LongNumber().Replace(text, m => PiiMask.Phone(m.Value));
    return text;
  }
}
