namespace App.Modules.Bookings.Data;

// Case-sensitive ticket identifiers, with the Unicode White_Space set trimmed at
// either end. Keep the SQL function and C# character set identical; do not rely
// on the database locale or btrim's default (ASCII space only).
public static class KtmbTicketIdentifier
{
  public const string Whitespace = "\u0009\u000a\u000b\u000c\u000d\u0020\u0085\u00a0\u1680\u2000\u2001\u2002\u2003\u2004\u2005\u2006\u2007\u2008\u2009\u200a\u2028\u2029\u202f\u205f\u3000";
  private static readonly char[] TrimCharacters = Whitespace.ToCharArray();

  public static string Normalize(string? value) => (value ?? "").Trim(TrimCharacters);

  public const string FunctionSql = """
    CREATE OR REPLACE FUNCTION booking_ticket_identifier(text) RETURNS text
    LANGUAGE sql IMMUTABLE PARALLEL SAFE AS $$
      SELECT btrim(coalesce($1, ''), U&'\0009\000a\000b\000c\000d\0020\0085\00a0\1680\2000\2001\2002\2003\2004\2005\2006\2007\2008\2009\200a\2028\2029\202f\205f\3000');
    $$;
    """;
}
