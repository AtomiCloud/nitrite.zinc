namespace Domain.Discount;

// A discount aimed at specific users can carry staff-typed text about them. No pattern
// finds every such text, so the rule is structural: for any discount with a UserId target,
// everyone who is not one of the targeted users gets the id and a fixed text instead of
// the name and description (list, detail, cost quotes and the price lines they feed).
public static class DiscountPrivacy
{
  public const string HiddenDescription = "Targeted discount (details hidden)";

  public static bool IsUserTargeted(DiscountTarget target) =>
    target.Matches.Any(m => m.Type == DiscountMatchType.UserId);

  public static bool IsTargetedAt(DiscountTarget target, string? viewer) =>
    !string.IsNullOrEmpty(viewer)
    && target.Matches.Any(m => m.Type == DiscountMatchType.UserId && m.Value == viewer);

  // the viewer is the ONLY user this discount is aimed at: nobody else's value is in it, so
  // its typed text can only be about them
  public static bool IsOnlyTargetedAt(DiscountTarget target, string? viewer) =>
    !string.IsNullOrEmpty(viewer)
    && target.Matches.Where(m => m.Type == DiscountMatchType.UserId).All(m => m.Value == viewer)
    && IsUserTargeted(target);

  public static string HiddenName(Guid id) => $"Discount {id}";

  // the record a viewer may read (the math always uses the real one): a targeted user sees
  // their own discount as typed; for everyone else a user-targeted discount is the id and
  // a fixed text, and any other discount has emails, passports and phone numbers masked
  // (older rows were written when the text was only length-checked)
  public static DiscountRecord ForViewer(DiscountPrincipal d, string? viewer) =>
    IsUserTargeted(d.Target)
      ? IsOnlyTargetedAt(d.Target, viewer)
        ? d.Record
        : d.Record with { Name = HiddenName(d.Id), Description = HiddenDescription }
      : d.Record with { Name = Pii.PiiText.SafeText(d.Record.Name), Description = Pii.PiiText.SafeText(d.Record.Description) };
}
