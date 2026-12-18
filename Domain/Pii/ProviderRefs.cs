using System.Text.RegularExpressions;

namespace Domain.Pii;

// Identifiers that come from a provider, a worker or a staff form are free text on
// the wire. These are the canonical shapes; anything else is treated as absent when
// staff read it and refused when it is written. Valid references are kept as they are
// (finance and ticket support need them).
public static partial class ProviderRefs
{
  // KTMB references, established from every production row (BunnyBooker, 42,150 rows,
  // no variants): booking number = "KST" + 12 digits, ticket number = "TST" + 12 digits.
  // ANCHORED: nothing else is a reference, so a passport, a phone number, an email or a
  // name can never pass for one.
  [GeneratedRegex("^KST[0-9]{12}$")]
  private static partial Regex BookingNoShape();

  [GeneratedRegex("^TST[0-9]{12}$")]
  private static partial Regex TicketNoShape();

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

  public static bool IsBookingNo(string? value) => value != null && BookingNoShape().IsMatch(value);

  public static bool IsTicketNo(string? value) => value != null && TicketNoShape().IsMatch(value);

  // null when absent or not exactly that shape
  public static string? BookingNo(string? value) => IsBookingNo(value) ? value : null;

  public static string? TicketNo(string? value) => IsTicketNo(value) ? value : null;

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
