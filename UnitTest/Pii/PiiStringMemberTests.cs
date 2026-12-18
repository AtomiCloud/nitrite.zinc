using System.Reflection;
using App.Modules.Bookings.API.V1;
using FluentAssertions;
using Xunit;

namespace UnitTest.Pii;

// A growth guard: every response member that can hold free text or an identifier
// (by its name) has to be reviewed. The list below is that review. A NEW member
// whose name looks like free text fails this test until someone either masks it
// (PiiMasking / ProviderRefs / PiiText) or adds it here with the reason it is safe.
public class PiiStringMemberTests
{
  private static readonly string[] FreeTextWords =
    ["name", "description", "note", "message", "error", "reason", "text", "title", "label", "identity",
     "email", "address", "phone", "brand", "reference", "number", "no", "link", "url", "diagnostic", "status", "code"];

  private static IEnumerable<Type> ResponseTypes() =>
    typeof(BookingController)
      .Assembly.GetTypes()
      .Where(t => t.IsClass && t.Namespace is { } ns && ns.StartsWith("App.Modules.") && ns.Contains(".API.V1"))
      .Where(t => !t.Name.EndsWith("Req") && !t.Name.EndsWith("Query") && !t.Name.EndsWith("Validator")
        && !t.Name.EndsWith("Controller") && !t.Name.EndsWith("Mapper") && !t.Name.Contains('<'))
      .Where(t => t.GetProperties().Length > 0);

  private static bool LooksFreeText(string member)
  {
    // split PascalCase into words
    var words = System.Text.RegularExpressions.Regex.Matches(member, "[A-Z][a-z0-9]*|[a-z0-9]+").Select(m => m.Value.ToLowerInvariant());
    return words.Any(w => FreeTextWords.Contains(w));
  }

  // "Type.Member": reviewed, with the reason it carries no customer free text
  private static readonly HashSet<string> Reviewed = ReviewedMembers.All;

  [Fact]
  public void Every_free_text_looking_response_string_is_reviewed_or_masked()
  {
    var found = ResponseTypes()
      .SelectMany(t => t.GetProperties().Where(p => p.PropertyType == typeof(string)).Select(p => $"{t.Name}.{p.Name}"))
      .Where(x => LooksFreeText(x.Split('.')[1]))
      .Order()
      .ToArray();

    found.Length.Should().BeGreaterThan(30, "the scan must actually see the response surface");
    var unreviewed = found.Where(x => !Reviewed.Contains(x)).ToArray();

    unreviewed.Should().BeEmpty(
      "a new free-text-looking response member must be masked (PiiMasking, ProviderRefs, PiiText) or reviewed in ReviewedMembers"
    );
  }

  [Fact]
  public void The_reviewed_list_has_no_stale_entries()
  {
    var present = ResponseTypes()
      .SelectMany(t => t.GetProperties().Where(p => p.PropertyType == typeof(string)).Select(p => $"{t.Name}.{p.Name}"))
      .ToHashSet();

    Reviewed.Where(x => !present.Contains(x)).Should().BeEmpty("remove entries for members that no longer exist");
  }
}
