using CSharp_Result;
using Domain.Cost;
using Domain.Discount;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace UnitTest.Pii;

// Cost/self, Cost/summary and the batch endpoint return the discounts that APPLY to the
// caller. A discount aimed at a user (alone, or combined with a role so a different
// member of that role is eligible too) must not hand its staff-typed text to anyone but
// the targeted user. The price itself is still computed from the real discount.
public class PiiCostDiscountTests : IAsyncLifetime
{
  private const string Role = "member";
  private const string Typed = "Alice Tan goodwill E7612341B";

  private PiiHost host = null!;
  private DiscountPrincipal combined = null!;
  private DiscountPrincipal noneWithUser = null!;
  private DiscountPrincipal general = null!;
  private DiscountPrincipal historical = null!;

  private static DiscountPrincipal Make(string name, DiscountMatchMode mode, params DiscountMatch[] matches) =>
    new()
    {
      Id = Guid.NewGuid(),
      Record = new DiscountRecord { Name = name, Description = "typed: " + name, Amount = 1m, Type = DiscountType.Flat },
      Status = new DiscountStatus { Disabled = false },
      Target = new DiscountTarget { MatchMode = mode, Matches = matches },
    };

  public async Task InitializeAsync()
  {
    // user OR role: any other member of the role is eligible as well
    this.combined = Make(
      Typed,
      DiscountMatchMode.Any,
      new DiscountMatch { Type = DiscountMatchType.UserId, Value = PiiKit.Victim },
      new DiscountMatch { Type = DiscountMatchType.Role, Value = Role }
    );
    // mode None matches everyone even though it carries a user entry
    this.noneWithUser = Make(
      "Bob Lee 91234567",
      DiscountMatchMode.None,
      new DiscountMatch { Type = DiscountMatchType.UserId, Value = PiiKit.Victim }
    );
    this.general = Make("Early bird", DiscountMatchMode.None);
    // an older general discount with personal text typed into it
    this.historical = Make("Promo for jane.doe@example.com E7612341B", DiscountMatchMode.None);

    var service = new CostService(
      new FakeCost(),
      new FakePolicies(),
      new FakeDiscounts([this.combined, this.noneWithUser, this.general, this.historical]),
      new DiscountMatcher(NullLogger<DiscountMatcher>.Instance),
      new DiscountCalculator(),
      NullLogger<CostService>.Instance
    );
    var users = StubProxy.Of<Domain.User.IUserService>(s =>
      s.On(nameof(Domain.User.IUserService.GetById), a => Done.Of(
          (Domain.User.User?)new Domain.User.User
          {
            Principal = PiiKit.UserOf((string)a[0]!) with { Record = PiiKit.UserOf((string)a[0]!).Record with { ExtraRoles = [Role] } },
            Wallet = null!,
          }
        ))
    );
    this.host = await PiiHost.Start(service, users);
  }

  public async Task DisposeAsync() => await this.host.DisposeAsync();

  private static void AssertHiddenFor(System.Text.Json.JsonElement discounts, Guid combinedId, Guid noneId)
  {
    var names = discounts.EnumerateArray().Select(d => d.GetProperty("name").GetString()).ToArray();
    names.Should().Contain(DiscountPrivacy.HiddenName(combinedId));
    names.Should().Contain(DiscountPrivacy.HiddenName(noneId));
    names.Should().Contain("Early bird", "a general promotion keeps its text");
    discounts.GetRawText().Should().NotContain("Alice").And.NotContain("E7612341B").And.NotContain("Bob Lee").And.NotContain("91234567").And.NotContain("jane.doe");
  }

  [Fact]
  public async Task Cost_self_hides_a_targeted_discount_from_a_different_member_of_the_role()
  {
    var other = await this.host.Get("/api/v1.0/Cost/self", "other-member", "");

    other.Status.Should().Be(200);
    AssertHiddenFor(other.Body.GetProperty("discounts"), this.combined.Id, this.noneWithUser.Id);
    other.Body.GetProperty("final").GetDecimal().Should().Be(13m - 4m, "the price still uses all four real discounts");
  }

  [Fact]
  public async Task Cost_self_keeps_the_text_for_the_targeted_user()
  {
    var targeted = await this.host.Get("/api/v1.0/Cost/self", PiiKit.Victim, "");

    targeted.Body.GetProperty("discounts").EnumerateArray().Select(d => d.GetProperty("name").GetString())
      .Should().Contain(Typed);
  }

  [Fact]
  public async Task Cost_summary_and_the_batch_endpoint_hide_it_too()
  {
    var summary = await this.host.Get("/api/v1.0/Cost/summary?date=15-07-2026&time=08:30:00&direction=JToW", "other-member", "");
    var batch = await this.host.Get("/api/v1.0/Cost/summary/batch?date=15-07-2026&direction=JToW&times=08:30:00,12:45:00", "other-member", "");

    summary.Status.Should().Be(200);
    AssertHiddenFor(summary.Body.GetProperty("discounts"), this.combined.Id, this.noneWithUser.Id);
    batch.Status.Should().Be(200);
    batch.Raw.Should().NotContain("Alice").And.NotContain("E7612341B").And.NotContain("Bob Lee").And.NotContain("91234567");
    foreach (var slot in batch.Body.EnumerateArray())
      AssertHiddenFor(slot.GetProperty("discounts"), this.combined.Id, this.noneWithUser.Id);
  }

  [Fact]
  public void The_domain_helper_hides_for_everyone_but_the_targeted_user()
  {
    DiscountPrivacy.ForViewer(this.combined, PiiKit.Victim).Name.Should().Be(Typed);
    DiscountPrivacy.ForViewer(this.combined, "someone").Name.Should().Be(DiscountPrivacy.HiddenName(this.combined.Id));
    DiscountPrivacy.ForViewer(this.combined, null).Description.Should().Be(DiscountPrivacy.HiddenDescription);
    DiscountPrivacy.ForViewer(this.general, "someone").Name.Should().Be("Early bird");
  }

  [Fact]
  public void A_shared_user_target_never_shows_its_text_even_to_one_of_the_users()
  {
    var shared = Make(
      "Team goodwill",
      DiscountMatchMode.Any,
      new DiscountMatch { Type = DiscountMatchType.UserId, Value = PiiKit.Victim },
      new DiscountMatch { Type = DiscountMatchType.UserId, Value = "bob.lee@@example.com" }
    );

    DiscountPrivacy.ForViewer(shared, PiiKit.Victim).Name.Should().Be(DiscountPrivacy.HiddenName(shared.Id));
    DiscountPrivacy.IsOnlyTargetedAt(shared.Target, PiiKit.Victim).Should().BeFalse();
    DiscountPrivacy.IsOnlyTargetedAt(this.combined.Target, PiiKit.Victim).Should().BeTrue("the role entry is not a user");
  }

  [Fact]
  public async Task The_discount_list_shows_the_id_instead_of_a_typed_user_match_value()
  {
    var discounts = StubProxy.Of<IDiscountService>(s =>
      s.On(nameof(IDiscountService.Search), _ => Done.Of((IEnumerable<DiscountPrincipal>)[this.combined]))
    );
    await using var host = await PiiHost.Start(discounts);

    var staff = await host.Get("/api/v1.0/Discount", PiiKit.Staff, "admin");

    staff.Raw.Should().NotContain(PiiKit.Victim);
    var matches = staff.Body[0].GetProperty("target").GetProperty("matches").EnumerateArray().ToArray();
    matches.Single(m => m.GetProperty("matchType").GetString() == "UserId").GetProperty("value").GetString()
      .Should().Be(this.combined.Id.ToString());
    matches.Single(m => m.GetProperty("matchType").GetString() == "Role").GetProperty("value").GetString().Should().Be(Role);
  }

  [Theory]
  [InlineData("jane.doe@example.com", false)]
  [InlineData("E7612341B", false)]
  [InlineData("91234567", false)]
  [InlineData("member", true)]
  public void A_role_value_that_looks_personal_is_refused_at_write(string value, bool valid)
  {
    var v = new App.Modules.Discounts.API.V1.DiscountMatchReqValidator();

    v.Validate(new App.Modules.Discounts.API.V1.DiscountMatchReq(value, "Role")).IsValid.Should().Be(valid);
    v.Validate(new App.Modules.Discounts.API.V1.DiscountMatchReq(value, "UserId")).IsValid.Should().BeTrue("user ids are ids, not typed text");
  }

  [Fact]
  public void A_quote_made_for_someone_else_hides_discount_names_that_are_not_public_and_keeps_the_math()
  {
    var line = new Domain.Booking.BookingLineQuote(
      0,
      new Domain.Booking.BookingPriceBreakdown
      {
        BaseCost = 13m,
        Final = 10m,
        Lines =
        [
          new Domain.Booking.BookingPriceLine { Kind = "policy", Name = "Peak", Delta = 2m },
          new Domain.Booking.BookingPriceLine { Kind = "discount", Name = Typed, Delta = -3m },
          new Domain.Booking.BookingPriceLine { Kind = "discount", Name = "Early bird", Delta = -1m },
        ],
      },
      0m,
      "10.00",
      []
    );
    var quote = new Domain.Booking.BookingLinesQuote([line], "10.00", "1 separate bookings");
    var failure = new Domain.Booking.BookingSubmitException(409, "price_changed", "changed", [line]);
    var names = new HashSet<string> { "Early bird" };

    var shown = App.Modules.Pii.PiiMasking.HideDiscountNames(quote, names);
    var failed = App.Modules.Pii.PiiMasking.HideDiscountNames(failure, names);

    foreach (var lines in new[] { shown.Lines[0].Price.Lines, failed.Lines[0].Price.Lines })
    {
      lines.Select(l => l.Name).Should().Equal("Peak", App.Modules.Pii.PiiMasking.HiddenDiscountLine, "Early bird");
      lines.Select(l => l.Delta).Should().Equal(2m, -3m, -1m);
    }
    shown.Lines[0].Price.Final.Should().Be(10m);
    failed.Code.Should().Be("price_changed");
  }

  private sealed class FakeCost : ICostRepository
  {
    public Task<Result<CostPrincipal?>> GetCurrent() =>
      Task.FromResult(
        (Result<CostPrincipal?>)new CostPrincipal { Id = Guid.NewGuid(), CreatedAt = DateTime.UtcNow, Record = new CostRecord { Cost = 13m } }
      );

    public Task<Result<IEnumerable<CostPrincipal>>> History() => throw new NotImplementedException();

    public Task<Result<CostPrincipal>> Create(CostRecord record) => throw new NotImplementedException();
  }

  private sealed class FakePolicies : ICostPolicyRepository
  {
    public Task<Result<IEnumerable<CostPolicyPrincipal>>> List() =>
      Task.FromResult((Result<IEnumerable<CostPolicyPrincipal>>)Array.Empty<CostPolicyPrincipal>());

    public Task<Result<CostPolicyPrincipal>> Create(CostPolicyRecord record) => throw new NotImplementedException();

    public Task<Result<CostPolicyPrincipal?>> Update(Guid id, CostPolicyRecord record) => throw new NotImplementedException();

    public Task<Result<Unit?>> Delete(Guid id) => throw new NotImplementedException();
  }

  private sealed class FakeDiscounts(IEnumerable<DiscountPrincipal> all) : IDiscountRepository
  {
    public Task<Result<IEnumerable<DiscountPrincipal>>> Search(DiscountSearch search) =>
      Task.FromResult((Result<IEnumerable<DiscountPrincipal>>)all.ToArray());

    public Task<Result<DiscountPrincipal?>> Get(Guid id) => throw new NotImplementedException();

    public Task<Result<DiscountPrincipal>> Create(DiscountRecord record, DiscountTarget target) => throw new NotImplementedException();

    public Task<Result<DiscountPrincipal?>> Update(Guid id, DiscountStatus? status, DiscountRecord? record, DiscountTarget? target) =>
      throw new NotImplementedException();

    public Task<Result<Unit?>> Delete(Guid id) => throw new NotImplementedException();
  }
}
