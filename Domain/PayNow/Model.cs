using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CSharp_Result;

namespace Domain.PayNow;

// The user's PayNow PAYOUT profile: refunds for a PayNow-paid booking are sent to this target, so
// the writer is the owner only. At most one per user.
public record PayNowProfile
{
  public required string UserId { get; init; }

  // the account holder's legal name as shown on their bank account (normalised, see PayNowLegalName)
  public required string LegalName { get; init; }

  // Singapore mobile in the one stored shape +65XXXXXXXX (see PayNowPhone)
  public required string Phone { get; init; }

  public required DateTime UpdatedAt { get; init; }
}

public interface IPayNowProfileRepository
{
  // null when the user has no profile
  Task<Result<PayNowProfile?>> Get(string userId);

  // insert or replace, stamping UpdatedAt; the values must already be normalised
  Task<Result<PayNowProfile>> Upsert(string userId, string legalName, string phone);

  // idempotent: deleting a missing profile is a success
  Task<Result<Unit>> Delete(string userId);
}

// Singapore mobile numbers: 8 digits starting 8 or 9, with an optional 65 / +65 country code.
public static partial class PayNowPhone
{
  public const string Message = "Enter a Singapore mobile number (8 digits, starts with 8 or 9)";

  // generous bound before any work is done on a hostile string
  private const int MaxInput = 40;

  [GeneratedRegex("^(?:\\+?65)?([89][0-9]{7})$")]
  private static partial Regex Mobile();

  // "91234567" | "+6591234567" | "6591234567" | "+65 9123 4567" | "9123-4567" -> "+6591234567";
  // anything else -> null
  public static string? Normalize(string? raw)
  {
    if (raw == null || raw.Length > MaxInput)
      return null;
    var compact = new string(raw.Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray());
    var m = Mobile().Match(compact);
    return m.Success ? "+65" + m.Groups[1].Value : null;
  }
}

// The name on the bank account. Letters (any script), marks and a few punctuation marks only.
public static partial class PayNowLegalName
{
  public const string Message = "Enter your full legal name as shown on your bank account";

  // counted in Unicode characters (runes), not UTF-16 units: a letter outside the BMP counts once
  public const int MinLength = 2;
  public const int MaxLength = 140;

  // generous bound before any work is done on a hostile string
  private const int MaxInput = 1000;

  private const string Punctuation = " .,'-/@()";

  private static bool IsLetter(Rune r) =>
    Rune.GetUnicodeCategory(r)
      is UnicodeCategory.UppercaseLetter
        or UnicodeCategory.LowercaseLetter
        or UnicodeCategory.TitlecaseLetter
        or UnicodeCategory.ModifierLetter
        or UnicodeCategory.OtherLetter;

  private static bool IsMark(Rune r) =>
    Rune.GetUnicodeCategory(r)
      is UnicodeCategory.NonSpacingMark
        or UnicodeCategory.SpacingCombiningMark
        or UnicodeCategory.EnclosingMark;

  // trim, collapse runs of whitespace to one space, 2..140 chars of letters / marks / space . , ' - / @ ( )
  public static string? Normalize(string? raw)
  {
    if (raw == null || raw.Length > MaxInput)
      return null;
    var words = raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
    var collapsed = string.Join(' ', words);
    // the character check first: a lone surrogate enumerates as U+FFFD (a symbol, rejected), and
    // Normalize would throw on one
    if (!AllAllowed(collapsed))
      return null;
    var name = collapsed.Normalize(NormalizationForm.FormC);
    var runes = name.EnumerateRunes().Count();
    if (runes is < MinLength or > MaxLength)
      return null;
    // a name is not just punctuation or stray combining marks
    return name.EnumerateRunes().Any(IsLetter) ? name : null;
  }

  private static bool AllAllowed(string s) =>
    s.EnumerateRunes().All(r => IsLetter(r) || IsMark(r) || (r.IsAscii && Punctuation.Contains((char)r.Value)));
}
