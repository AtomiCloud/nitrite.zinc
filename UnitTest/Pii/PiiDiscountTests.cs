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
    var service = StubProxy.Of<IDiscountService>(s =>
      s.On(
          nameof(IDiscountService.Search),
          a =>
          {
            this.lastSearch = (DiscountSearch)a[0]!;
            return Done.Of((IEnumerable<DiscountPrincipal>)[targeted, general]);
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
    res.Body.GetArrayLength().Should().Be(1, "the targeted discount is left out of a text search");
    res.Body[0].GetProperty("record").GetProperty("name").GetString().Should().Be("Early bird");
  }
}
