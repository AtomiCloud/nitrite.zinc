namespace Domain;

// Display name of the product, for user-visible text produced inside the
// domain layer (transaction descriptions, ledger account names). The App layer
// sets it once at startup from the `Brand:Name` setting; it is NOT meant to
// change at runtime. Defaults to the product name so tests and tools that
// never bootstrap the app still produce sensible text.
public static class Brand
{
  public static string Name { get; set; } = "SnatcherSeal";
}
