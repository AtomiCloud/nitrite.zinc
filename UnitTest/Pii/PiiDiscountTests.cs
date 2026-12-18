using CSharp_Result;
using Domain.Discount;
using FluentAssertions;
using Xunit;

namespace UnitTest.Pii;

// Discount text is staff-typed and can name a customer. The rule is structural: a
// discount aimed at specific users shows no free text to anyone else.
public class PiiDiscountTests : IAsyncLifetime
{
  private const string Admin = "admin";
  private PiiHost host = null!;
  private DiscountSearch? lastSearch;

  private static DiscountPrincipal Discount(string name, string description, params DiscountMatch[] matches) =>
    new()
    {
      Id = Guid.NewGuid(),
      Record = new DiscountRecord { Name = name, Description = description, Amount = 5m, Type = DiscountType.Flat },
      Status = new DiscountStatus { Disabled = false },
      Target = new DiscountTarget { MatchMode = DiscountMatchMode.Any, Matches = matches },
    };

  public async Task InitializeAsync()
  {
    var targeted = Discount(
      "Alice Tan goodwill",
      "Passport E7612341B, call 91234567",
      new DiscountMatch { Type = DiscountMatchType.UserId, Value = PiiKit.Victim }
    );
    var general = Discount("Early bird", "10 off weekday trains", new DiscountMatch { Type = DiscountMatchType.Role, Value = "member" });
    // written before the validator checked the text: personal details typed into a general discount
    var historical = Discount(
      "Promo for jane.doe@example.com passport E7612341B",
      "call 91234567 to claim",
      new DiscountMatch { Type = DiscountMatchType.Role, Value = "jane.doe@example.com" }
    );
    var service = StubProxy.Of<IDiscountService>(s =>
      s.On(
          nameof(IDiscountService.Search),
          a =>
          {
            this.lastSearch = (DiscountSearch)a[0]!;
            return Done.Of((IEnumerable<DiscountPrincipal>)[targeted, general, historical]);
          }
        )
        .On(nameof(IDiscountService.Get), _ => Done.Of((DiscountPrincipal?)targeted))
    );
    this.host = await PiiHost.Start(service);
  }

  public async Task DisposeAsync() => await this.host.DisposeAsync();

  [Fact]
  public async Task A_user_targeted_discount_shows_staff_its_id_and_no_free_text()
  {
    var res = await this.host.Get("/api/v1.0/Discount", PiiKit.Staff, Admin);

    res.Status.Should().Be(200);
    res.Raw.Should().NotContain("Alice").And.NotContain("E7612341B").And.NotContain("91234567");
    var targeted = res.Body[0].GetProperty("record");
    targeted.GetProperty("name").GetString().Should().StartWith("Discount ");
    targeted.GetProperty("description").GetString().Should().Be(App.Modules.Pii.PiiMasking.TargetedDiscountText);
    res.Body[1].GetProperty("record").GetProperty("name").GetString().Should().Be("Early bird", "a general promotion keeps its text");
  }

  [Fact]
  public async Task Older_general_and_role_discounts_have_typed_personal_text_masked_on_read()
  {
    var res = await this.host.Get("/api/v1.0/Discount", PiiKit.Staff, Admin);

    res.Raw.Should().NotContain("jane.doe").And.NotContain("E7612341B").And.NotContain("91234567");
    var old = res.Body[2];
    old.GetProperty("record").GetProperty("name").GetString().Should().StartWith("Promo for j").And.Contain("***");
    old.GetProperty("target").GetProperty("matches")[0].GetProperty("value").GetString().Should().Contain("***");
    res.Body[1].GetProperty("record").GetProperty("description").GetString().Should().Be("10 off weekday trains", "clean text is unchanged");
  }

  [Fact]
  public void A_match_target_filter_that_looks_personal_is_refused()
  {
    var v = new App.Modules.Discounts.API.V1.DiscountSearchQueryValidator();

    v.Validate(new App.Modules.Discounts.API.V1.DiscountSearchQuery(null, null, null, ["jane.doe@example.com"], null)).IsValid.Should().BeFalse();
    v.Validate(new App.Modules.Discounts.API.V1.DiscountSearchQuery(null, null, null, ["E7612341B"], null)).IsValid.Should().BeFalse();
    v.Validate(new App.Modules.Discounts.API.V1.DiscountSearchQuery(null, null, null, ["member", "user_2abc"], null)).IsValid.Should().BeTrue();
  }

  [Fact]
  public async Task The_detail_is_hidden_the_same_way_but_the_targeted_user_keeps_the_text()
  {
    var path = $"/api/v1.0/Discount/{Guid.NewGuid()}";

    var staff = await this.host.Get(path, PiiKit.Staff, Admin);
    var targetedUser = await this.host.Get(path, PiiKit.Victim, Admin);

    staff.Raw.Should().NotContain("Alice");
    targetedUser.Body.GetProperty("record").GetProperty("name").GetString().Should().Be("Alice Tan goodwill");
  }

  [Fact]
  public async Task A_text_search_is_never_an_oracle_over_the_hidden_text_of_targeted_discounts()
  {
    var res = await this.host.Get("/api/v1.0/Discount?search=Alice", PiiKit.Staff, Admin);

    res.Status.Should().Be(200);
    this.lastSearch!.Search.Should().Be("Alice");
    res.Body.GetArrayLength().Should().Be(2, "the targeted discount is left out of a text search");
    res.Body[0].GetProperty("record").GetProperty("name").GetString().Should().Be("Early bird");
  }
}
