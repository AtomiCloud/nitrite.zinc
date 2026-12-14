using Domain.Card;
using FluentAssertions;

namespace UnitTest.Cards;

// D2: "I have updated my card" once per card. D3: signed token + one Confirm
// click, no login; looking at the link changes nothing.
public class CardReactivateTests
{
  private static (CardHarness H, SavedCard Card) Declined(Func<CardSettings, CardSettings>? tweak = null, int reactivations = 0)
  {
    var h = new CardHarness(tweak);
    var at = new DateTime(2026, 12, 14, 3, 0, 0, 5, DateTimeKind.Utc);
    var card = h.Repo.Seed("u1", SavedCardStatus.Invalid, "cst_1", reactivations, at);
    return (h, card);
  }

  [Fact]
  public async Task SignedInUserRevivesAnInvalidCardOnce()
  {
    var (h, card) = Declined();

    var r = await h.Service.Reactivate("u1", null);

    var back = r.SuccessOrDefault()!;
    back.Id.Should().Be(card.Id);
    back.Status.Should().Be(SavedCardStatus.Active);
    back.Reactivations.Should().Be(1);
    back.InvalidAt.Should().BeNull();
    back.InvalidReason.Should().BeNull();
  }

  [Fact]
  public async Task TheSecondReactivationOfTheSameCardIsRefused()
  {
    var (h, _) = Declined();
    (await h.Service.Reactivate("u1", null)).IsSuccess().Should().BeTrue();
    // declined again
    var cur = h.Repo.Cards.Single();
    await h.Repo.MarkInvalid(cur.Id, "do_not_honor", h.Clock.GetUtcNow().UtcDateTime);

    var e = CardHarness.Err(await h.Service.Reactivate("u1", null));

    e.Kind.Should().Be(CardFailureKind.Conflict);
    e.Code.Should().Be(CardCodes.ReactivationLimit);
    h.Repo.Cards.Single().Status.Should().Be(SavedCardStatus.Invalid);
  }

  [Fact]
  public async Task ThePerCardLimitIsASetting()
  {
    var (h, _) = Declined(s => s with { ReactivationsPerCard = 2 });
    (await h.Service.Reactivate("u1", null)).IsSuccess().Should().BeTrue();
    var cur = h.Repo.Cards.Single();
    await h.Repo.MarkInvalid(cur.Id, "x", h.Clock.GetUtcNow().UtcDateTime);
    (await h.Service.Reactivate("u1", null)).IsSuccess().Should().BeTrue();
    var cur2 = h.Repo.Cards.Single();
    await h.Repo.MarkInvalid(cur2.Id, "x", h.Clock.GetUtcNow().UtcDateTime.AddSeconds(1));
    CardHarness.Err(await h.Service.Reactivate("u1", null)).Code.Should().Be(CardCodes.ReactivationLimit);
  }

  [Fact]
  public async Task ZeroReactivationsMeansANewCardIsAlwaysNeeded()
  {
    var (h, _) = Declined(s => s with { ReactivationsPerCard = 0 });
    CardHarness.Err(await h.Service.Reactivate("u1", null)).Code.Should().Be(CardCodes.ReactivationLimit);
  }

  [Fact]
  public async Task AnActiveCardCannotBeReactivated()
  {
    var h = new CardHarness();
    h.Repo.Seed("u1", SavedCardStatus.Active, "cst_1");
    var e = CardHarness.Err(await h.Service.Reactivate("u1", null));
    e.Code.Should().Be(CardCodes.NotInvalid);
  }

  [Fact]
  public async Task WithNoCardItIsNotFound()
  {
    var h = new CardHarness();
    CardHarness.Err(await h.Service.Reactivate("u1", null)).Kind.Should().Be(CardFailureKind.NotFound);
  }

  [Fact]
  public async Task NeitherLoginNorTokenIsUnauthenticated()
  {
    var h = new CardHarness();
    CardHarness.Err(await h.Service.Reactivate(null, null)).Kind.Should().Be(CardFailureKind.Unauthenticated);
    CardHarness.Err(await h.Service.Reactivate("", "  ")).Kind.Should().Be(CardFailureKind.Unauthenticated);
  }

  // ---- the email token (D3) ----

  [Fact]
  public async Task TheEmailTokenRevivesTheCardWithoutALogin()
  {
    var (h, card) = Declined();
    var token = h.Service.CreateReactivationToken(card);

    var r = await h.Service.Reactivate(null, token);

    r.SuccessOrDefault()!.Status.Should().Be(SavedCardStatus.Active);
  }

  [Fact]
  public async Task ATokenWorksOnlyOnce()
  {
    var (h, card) = Declined();
    var token = h.Service.CreateReactivationToken(card);
    (await h.Service.Reactivate(null, token)).IsSuccess().Should().BeTrue();

    var e = CardHarness.Err(await h.Service.Reactivate(null, token));

    e.Kind.Should().Be(CardFailureKind.Conflict);
    e.Code.Should().Be(CardCodes.TokenUsed);
    h.Repo.Cards.Single().Reactivations.Should().Be(1);
  }

  [Fact]
  public async Task AnOldTokenDoesNotWorkAfterTheCardIsDeclinedAgain()
  {
    var (h, card) = Declined(s => s with { ReactivationsPerCard = 5 });
    var first = h.Service.CreateReactivationToken(card);
    (await h.Service.Reactivate(null, first)).IsSuccess().Should().BeTrue();
    // second decline = a new invalidAt = a new token
    await h.Repo.MarkInvalid(card.Id, "x", h.Clock.GetUtcNow().UtcDateTime.AddMinutes(5));

    var e = CardHarness.Err(await h.Service.Reactivate(null, first));

    e.Code.Should().Be(CardCodes.TokenUsed);
    h.Repo.Cards.Single().Status.Should().Be(SavedCardStatus.Invalid);
  }

  [Fact]
  public async Task AnExpiredTokenIsRefused()
  {
    var (h, card) = Declined();
    var token = h.Service.CreateReactivationToken(card);
    h.Clock.Advance(TimeSpan.FromDays(15));
    var e = CardHarness.Err(await h.Service.Reactivate(null, token));
    e.Code.Should().Be(CardCodes.TokenExpired);
    h.Repo.Cards.Single().Status.Should().Be(SavedCardStatus.Invalid);
  }

  [Fact]
  public async Task AForgedOrGarbageTokenIsRefused()
  {
    var (h, card) = Declined();
    var other = new CardTokenSigner(new CardSettings { EmailTokenKey = "some-other-key-some-other-key" }, h.Clock);
    var forged = other.Create(card.UserId, card.Id, card.InvalidAt!.Value);

    CardHarness.Err(await h.Service.Reactivate(null, forged)).Code.Should().Be(CardCodes.TokenInvalid);
    CardHarness.Err(await h.Service.Reactivate(null, "nonsense")).Code.Should().Be(CardCodes.TokenInvalid);
    h.Repo.Cards.Single().Status.Should().Be(SavedCardStatus.Invalid);
  }

  [Fact]
  public async Task ATokenForAnotherUsersCardIsRefused()
  {
    var (h, card) = Declined();
    // a correctly signed token that names a different user for this card
    var token = h.Signer.Create("u_other", card.Id, card.InvalidAt!.Value);
    CardHarness.Err(await h.Service.Reactivate(null, token)).Code.Should().Be(CardCodes.TokenInvalid);
    h.Repo.Cards.Single().Status.Should().Be(SavedCardStatus.Invalid);
  }

  [Fact]
  public async Task ATokenForARemovedCardIsRefused()
  {
    var (h, card) = Declined();
    var token = h.Service.CreateReactivationToken(card);
    await h.Service.Remove("u1");
    CardHarness.Err(await h.Service.Reactivate(null, token)).Code.Should().Be(CardCodes.TokenUsed);
    h.Repo.Cards.Single().Status.Should().Be(SavedCardStatus.Removed);
  }

  [Fact]
  public async Task ATokenIsRefusedOnceTheCardHasUsedItsReactivation()
  {
    var (h, card) = Declined(reactivations: 1);
    var token = h.Service.CreateReactivationToken(card);
    CardHarness.Err(await h.Service.Reactivate(null, token)).Code.Should().Be(CardCodes.ReactivationLimit);
    h.Repo.Cards.Single().Status.Should().Be(SavedCardStatus.Invalid);
  }

  [Fact]
  public async Task TheTokenWinsOverASignedInUser()
  {
    // an anonymous click carries the token, never a user; with both, the token's card is used
    var (h, card) = Declined();
    var token = h.Service.CreateReactivationToken(card);
    (await h.Service.Reactivate("u_someone_else", token)).SuccessOrDefault()!.Id.Should().Be(card.Id);
  }

  // ---- looking at the link must not change anything (mail scanners GET it) ----

  [Fact]
  public async Task PeekingAtATokenChangesNothing()
  {
    var (h, card) = Declined();
    var token = h.Service.CreateReactivationToken(card);
    var before = h.Repo.Cards.ToList();

    var p1 = await h.Service.PeekToken(token);
    var p2 = await h.Service.PeekToken(token);

    p1.SuccessOrDefault()!.Last4.Should().Be("4242");
    p2.IsSuccess().Should().BeTrue();
    h.Repo.Cards.Should().BeEquivalentTo(before);
    // still usable afterwards
    (await h.Service.Reactivate(null, token)).IsSuccess().Should().BeTrue();
  }

  [Fact]
  public async Task PeekingAtAUsedOrBadTokenSaysSo()
  {
    var (h, card) = Declined();
    var token = h.Service.CreateReactivationToken(card);
    await h.Service.Reactivate(null, token);
    CardHarness.Err(await h.Service.PeekToken(token)).Code.Should().Be(CardCodes.TokenUsed);
    CardHarness.Err(await h.Service.PeekToken("bad")).Code.Should().Be(CardCodes.TokenInvalid);
  }

  [Fact]
  public void CanReactivateFollowsThePerCardCounter()
  {
    var h = new CardHarness();
    h.Service.CanReactivate(h.Repo.Seed("u", SavedCardStatus.Invalid, reactivations: 0)).Should().BeTrue();
    h.Service.CanReactivate(h.Repo.Seed("v", SavedCardStatus.Invalid, reactivations: 1)).Should().BeFalse();
  }
}
