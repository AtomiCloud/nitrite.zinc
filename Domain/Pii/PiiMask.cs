using System.Globalization;
using System.Text;

namespace Domain.Pii;

// Pure, total, unicode-safe masking of personal data. Masked output is
// deterministic (same input -> same output) and one-way: the hidden
// characters are replaced by '*', so no hidden character can be recovered.
// Every function accepts null/empty/garbage and NEVER throws; absent or blank
// input yields an empty string.
//
// Characters are counted as Unicode text elements (grapheme clusters), so a
// surrogate pair or a letter with a combining accent is never split in half.
public static class PiiMask
{
  private const char Star = '*';

  // 'LIM MEI LING' -> 'LIM M** L***'. The first word stays whole; every later
  // word keeps its first character and stars the rest. A single-word name
  // keeps its first character and shows at least three stars. Runs of
  // whitespace collapse to one space.
  public static string Name(string? value)
  {
    var words = Words(value);
    if (words.Length == 0)
      return string.Empty;

    if (words.Length == 1)
    {
      var chars = Elements(words[0]);
      return chars[0] + Stars(Math.Max(chars.Length - 1, 3));
    }

    var sb = new StringBuilder(words[0]);
    foreach (var word in words.Skip(1))
    {
      var chars = Elements(word);
      // a one-letter later word is a single star (an initial is a letter of the name);
      // longer ones keep their first character
      sb.Append(' ').Append(chars.Length == 1 ? Star.ToString() : chars[0] + Stars(chars.Length - 1));
    }
    return sb.ToString();
  }

  // 'E7612341B' -> 'E76****1B': first three and last two characters stay.
  // Anything shorter than six characters keeps only its first character.
  public static string Passport(string? value)
  {
    var chars = Elements(value?.Trim());
    if (chars.Length == 0)
      return string.Empty;
    if (chars.Length < 6)
      return chars[0] + Stars(Math.Max(chars.Length - 1, 1));
    return string.Concat(chars.Take(3)) + Stars(chars.Length - 5) + string.Concat(chars.Skip(chars.Length - 2));
  }

  // 'john@example.com' -> 'j***@e***.com': first character of the local part,
  // first character of the domain and the last domain label (the TLD) stay.
  // Input that is not shaped like an email keeps only its first character
  // followed by '***'; a malformed domain (empty, leading dot, no letter or
  // digit to keep) shows only the first character of the local part.
  public static string Email(string? value)
  {
    var text = value?.Trim();
    if (string.IsNullOrEmpty(text))
      return string.Empty;

    var at = text.LastIndexOf('@');
    if (at <= 0 || at == text.Length - 1)
      return Elements(text)[0] + "***";

    var local = Elements(text[..at]);
    var domain = text[(at + 1)..];
    var dot = domain.LastIndexOf('.');
    // the WHOLE domain must be well formed before any of its labels is shown
    if (!IsDomain(domain))
      return local[0] + "***@***";
    var host = Elements(dot > 0 ? domain[..dot] : domain);
    var tld = dot > 0 && dot < domain.Length - 1 ? domain[dot..] : string.Empty;
    return local[0] + "***@" + host[0] + "***" + tld;
  }

  private static bool IsDomain(string domain) =>
    domain.Length is > 0 and <= 253
    && domain
      .Split('.')
      .All(label =>
        label.Length is > 0 and <= 63
        && label[0] != '-'
        && label[^1] != '-'
        && label.All(c => char.IsLetterOrDigit(c) || c == '-')
      );

  // '+6591234567' -> '+659*****67': a leading '+' and up to three digits after
  // it stay, plus the last two characters; at least two characters in between
  // are always starred. Without a '+' there is no country code to keep, so
  // only the last two characters stay. Four characters or fewer are starred
  // completely. Spaces, dashes, dots and brackets are dropped first.
  public static string Phone(string? value)
  {
    var cleaned = new string(
      (value ?? string.Empty)
        .Where(c => !char.IsWhiteSpace(c) && c is not ('-' or '.' or '(' or ')'))
        .ToArray()
    );
    if (cleaned.Length == 0)
      return string.Empty;

    var plus = cleaned[0] == '+';
    var chars = Elements(plus ? cleaned[1..] : cleaned);
    var lead = plus ? "+" : string.Empty;
    if (chars.Length <= 4)
      return lead + Stars(chars.Length);

    var keepTail = 2;
    var keepHead = plus
      ? Math.Min(3, Math.Max(0, chars.Length - keepTail - 2))
      : 0;
    // only digits count as country-code characters
    keepHead = chars.Take(keepHead).TakeWhile(c => c.Length == 1 && char.IsDigit(c[0])).Count();

    return lead
      + string.Concat(chars.Take(keepHead))
      + Stars(chars.Length - keepHead - keepTail)
      + string.Concat(chars.Skip(chars.Length - keepTail));
  }

  // A PayNow payout profile name for staff: every word keeps its first character and then two
  // stars, whatever its length (so the length is not leaked): 'Tan Wei Ming' -> 'T** W** M**'.
  public static string PayNowName(string? value)
  {
    var words = Words(value);
    return string.Join(' ', words.Select(w => Elements(w)[0] + "**"));
  }

  // A PayNow payout profile phone for staff: only the last four digits stay:
  // '+6591234567' -> '+65 ****4567'. Fewer than four digits show none.
  public static string PayNowPhone(string? value)
  {
    var digits = new string((value ?? string.Empty).Where(char.IsAsciiDigit).ToArray());
    return "+65 ****" + (digits.Length >= 4 ? digits[^4..] : string.Empty);
  }

  private static string Stars(int count) => new(Star, Math.Max(count, 0));

  private static string[] Words(string? value) =>
    (value ?? string.Empty)
      .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

  private static string[] Elements(string? value)
  {
    if (string.IsNullOrEmpty(value))
      return [];
    var result = new List<string>();
    var e = StringInfo.GetTextElementEnumerator(value);
    while (e.MoveNext())
      result.Add((string)e.Current);
    return [.. result];
  }
}
