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

  public const int MinLength = 2;
  public const int MaxLength = 140;

  // generous bound before any work is done on a hostile string
  private const int MaxInput = 1000;

  [GeneratedRegex("^[\\p{L}\\p{M} .,'\\-/@()]+$")]
  private static partial Regex Allowed();

  // a name is not just punctuation or stray combining marks
  [GeneratedRegex("\\p{L}")]
  private static partial Regex HasLetter();

  // trim, collapse runs of whitespace to one space, 2..140 chars of letters / marks / space . , ' - / @ ( )
  public static string? Normalize(string? raw)
  {
    if (raw == null || raw.Length > MaxInput)
      return null;
    var words = raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
    var collapsed = string.Join(' ', words);
    // the character check first: it also rejects lone surrogates, which Normalize would throw on
    if (!Allowed().IsMatch(collapsed))
      return null;
    var name = collapsed.Normalize(NormalizationForm.FormC);
    if (name.Length is < MinLength or > MaxLength)
      return null;
    return HasLetter().IsMatch(name) ? name : null;
  }
}
