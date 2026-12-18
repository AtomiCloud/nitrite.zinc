using System.Text.RegularExpressions;

namespace Domain.Pii;

// Identifiers that come from a provider, a worker or a staff form are free text on
// the wire. These are the canonical shapes; anything else is treated as absent when
// staff read it and refused when it is written. Valid references are kept as they are
// (finance and ticket support need them).
public static partial class ProviderRefs
{
  // KTMB booking / ticket numbers: one token (2-64 chars) of letters, digits and - _ / . that
  // contains a digit (real values seen in tin: KST0001, TST0001, KTMB-K1, B-1, T-1) (a name or an email has spaces or '@' and never matches)
  [GeneratedRegex(@"^(?=[^\s]*\d)[A-Za-z0-9][A-Za-z0-9\-_/.]{1,63}$")]
  private static partial Regex RefShape();

  // Visa / Mastercard ARNs are 23 digits
  [GeneratedRegex(@"^[0-9]{23}$")]
  private static partial Regex ArnShape();

  [GeneratedRegex(@"^[0-9]{4}$")]
  private static partial Regex FourDigits();

  private static readonly HashSet<string> Brands =
  [
    "visa", "mastercard", "amex", "unionpay", "jcb", "diners", "discover",
  ];

  // the brand word of ours for the aliases a gateway uses
  private static readonly Dictionary<string, string> BrandAliases = new()
  {
    ["american express"] = "amex",
    ["american_express"] = "amex",
    ["diners club"] = "diners",
    ["diners_club"] = "diners",
    ["master"] = "mastercard",
    ["union pay"] = "unionpay",
  };

  // letter + 7 digits + letter (a passport), 8-12 digits with an optional + (a phone / PayNow)
  [GeneratedRegex(@"^[A-Za-z][0-9]{7}[A-Za-z]$|^\+?[0-9]{8,12}$")]
  private static partial Regex LooksLikePassportOrPhone();

  // Only used to check numbers a STAFF member types: the shape is a sanity check, with
  // passport-, phone- and email-shaped values refused outright. It is NOT used to decide
  // what staff may read (worker references have no established format, so staff read none).
  public static bool IsRef(string? value) =>
    value != null && RefShape().IsMatch(value) && !LooksLikePassportOrPhone().IsMatch(value);

  // null when absent or not acceptable
  public static string? Ref(string? value) => IsRef(value) ? value : null;

  public static string? Arn(string? value) => value != null && ArnShape().IsMatch(value) ? value : null;

  // a known brand word, "other" for any other text, null when there is nothing
  public static string? CardBrand(string? value)
  {
    var word = value?.Trim().ToLowerInvariant();
    if (string.IsNullOrEmpty(word))
      return null;
    word = BrandAliases.GetValueOrDefault(word, word);
    return Brands.Contains(word) ? word : "other";
  }

  public static string? Last4(string? value) => value != null && FourDigits().IsMatch(value) ? value : null;
}
