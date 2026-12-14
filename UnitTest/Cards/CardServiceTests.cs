using Domain.Card;
using FluentAssertions;

namespace UnitTest.Cards;

// CARD-V1 section 2.3: save a card once (3DS), one current card per user
public class CardServiceSetupTests
{
  [Fact]
  public async Task SetupCreatesTheCustomerOnceAndAPendingCard()
  {
    // Arrange
    var h = new CardHarness();
    // Act
    var a = await h.Service.Setup("u1");
    var b = await h.Service.Setup("u1");

    // Assert
    a.IsSuccess().Should().BeTrue();
    a.SuccessOrDefault()!.CustomerId.Should().Be("cus_u1");
    a.SuccessOrDefault()!.ClientSecret.Should().Be("secret_cus_u1");
    a.SuccessOrDefault()!.Currency.Should().Be("SGD");
    h.Gateway.CustomersCreated.Should().Be(1, "the customer is stored and reused");
    b.SuccessOrDefault()!.SetupId.Should().NotBe(a.SuccessOrDefault()!.SetupId);
  }

  [Fact]
  public async Task OnlyOneLiveSetupPerUser()
  {
    // Arrange
    var h = new CardHarness();
    // Act
    var first = (await h.Service.Setup("u1")).SuccessOrDefault()!;
    var second = (await h.Service.Setup("u1")).SuccessOrDefault()!;

    // Assert
    h.Repo.Cards.Single(x => x.Id == first.SetupId).Status.Should().Be(SavedCardStatus.Failed);
    h.Repo.Cards.Single(x => x.Id == second.SetupId).Status.Should().Be(SavedCardStatus.Pending);
  }

  [Fact]
  public async Task AtMostFiveSetupsPerUserPerDay()
  {
    // Arrange
    var h = new CardHarness();
    // Act & Assert
    for (var i = 0; i < 5; i++)
      (await h.Service.Setup("u1")).IsSuccess().Should().BeTrue();

    // Act
    var sixth = await h.Service.Setup("u1");
    var e = CardHarness.Err(sixth);
    // Assert
    e.Kind.Should().Be(CardFailureKind.TooManyRequests);
    e.Code.Should().Be(CardCodes.SetupLimit);

    // Arrange
    // another user is unaffected; a day later the same user may try again
    // Act & Assert
    (await h.Service.Setup("u2")).IsSuccess().Should().BeTrue();
    h.Clock.Advance(TimeSpan.FromHours(24.1));
    (await h.Service.Setup("u1")).IsSuccess().Should().BeTrue();
  }

  [Fact]
  public async Task AGatewayOutageLeavesNoPendingRowAndBurnsNoAllowance()
  {
    // Arrange
    var h = new CardHarness();
    h.Gateway.Down = true;
    // Act
    var r = await h.Service.Setup("u1");
    // Assert
    CardHarness.Err(r).Kind.Should().Be(CardFailureKind.Unavailable);
    h.Repo.Cards.Should().BeEmpty();
  }
}

public class CardServiceCompleteTests
{
  [Fact]
  public async Task AVerifiedConsentActivatesTheCardWithItsDetails()
  {
    // Arrange
    var h = new CardHarness();
    var (setup, consent) = h.ReadyToComplete("u1");

    // Act
    var r = await h.Service.Complete("u1", setup.Id, consent.ConsentId);

    // Assert
    var card = r.SuccessOrDefault()!;
    card.Status.Should().Be(SavedCardStatus.Active);
    card.ConsentId.Should().Be("cst_1");
    card.Last4.Should().Be("4242");
    card.Brand.Should().Be("visa");
    card.ExpMonth.Should().Be(12);
    card.ThreeDsResult.Should().Be("AUTHENTICATED");
    (await h.Service.GetCurrent("u1")).SuccessOrDefault()!.Id.Should().Be(setup.Id);
  }

  [Fact]
  public async Task ANewCardReplacesTheOldAndDisablesItsConsent()
  {
    // Arrange
    var h = new CardHarness();
    var (s1, c1) = h.ReadyToComplete("u1", "cst_old");
    await h.Service.Complete("u1", s1.Id, c1.ConsentId);

    // Arrange
    var s2 = h.Pending("u1");
    h.Gateway.Verified("cus_u1", "cst_new", "0002", setupRef: s2.SetupRef);
    // Act
    var r = await h.Service.Complete("u1", s2.Id, "cst_new");

    // Assert
    r.SuccessOrDefault()!.Last4.Should().Be("0002");
    h.Repo.Cards.Single(x => x.Id == s1.Id).Status.Should().Be(SavedCardStatus.Removed);
    h.Repo.Cards.Count(x => x.UserId == "u1" && x.Status == SavedCardStatus.Active).Should().Be(1);
    h.Gateway.Disabled.Should().Equal("cst_old");
  }

  [Fact]
  public async Task SavingANewCardReplacesAnInvalidOneToo()
  {
    // Arrange
    var h = new CardHarness();
    h.Repo.Customers["u1"] = "cus_u1";
    var bad = h.Repo.Seed("u1", SavedCardStatus.Invalid, "cst_bad", invalidAt: h.Clock.GetUtcNow().UtcDateTime);
    var s = h.Pending("u1");
    h.Gateway.Verified("cus_u1", "cst_good", setupRef: s.SetupRef);

    // Act
    var r = await h.Service.Complete("u1", s.Id, "cst_good");

    // Assert
    r.SuccessOrDefault()!.Status.Should().Be(SavedCardStatus.Active);
    h.Repo.Cards.Single(x => x.Id == bad.Id).Status.Should().Be(SavedCardStatus.Removed);
    h.Gateway.Disabled.Should().Contain("cst_bad");
  }

  [Fact]
  public async Task AConsentStillInThreeDsIsNotActivatedAndMayBeRetried()
  {
    // Arrange
    var h = new CardHarness();
    var (setup, consent) = h.ReadyToComplete("u1");
    h.Gateway.Consents["cst_1"] = consent with { Status = "PENDING_VERIFICATION" };

    // Act
    var e = CardHarness.Err(await h.Service.Complete("u1", setup.Id, "cst_1"));

    // Assert
    e.Kind.Should().Be(CardFailureKind.Conflict);
    e.Code.Should().Be(CardCodes.NotVerified);
    h.Repo.Cards.Single().Status.Should().Be(SavedCardStatus.Pending, "the browser may still finish 3DS");
  }

  [Fact]
  public async Task ADisabledOrFailedConsentFailsTheSetup()
  {
    // Arrange
    var h = new CardHarness();
    var (setup, consent) = h.ReadyToComplete("u1");
    h.Gateway.Consents["cst_1"] = consent with { Status = "DISABLED" };

    // Act
    var e = CardHarness.Err(await h.Service.Complete("u1", setup.Id, "cst_1"));

    // Assert
    e.Kind.Should().Be(CardFailureKind.Invalid);
    h.Repo.Cards.Single().Status.Should().Be(SavedCardStatus.Failed);
  }

  [Fact]
  public async Task AVerifiedConsentWithoutAThreeDsResultDoesNotActivate()
  {
    // Arrange
    var h = new CardHarness();
    var (setup, _) = h.ReadyToComplete("u1");
    h.Gateway.Verified("cus_u1", "cst_1", threeDs: null, setupRef: setup.SetupRef);

    // Act
    var e = CardHarness.Err(await h.Service.Complete("u1", setup.Id, "cst_1"));

    // Assert
    e.Code.Should().Be(CardCodes.NotVerified);
    h.Repo.Cards.Single().Status.Should().Be(SavedCardStatus.Failed);
    (await h.Service.GetCurrent("u1")).SuccessOrDefault().Should().BeNull();
  }

  [Fact]
  public async Task AnotherCustomersConsentIsRefused()
  {
    // Arrange
    var h = new CardHarness();
    var (setup, _) = h.ReadyToComplete("u1");
    h.Gateway.Verified("cus_someone_else", "cst_1");

    // Act
    var e = CardHarness.Err(await h.Service.Complete("u1", setup.Id, "cst_1"));

    // Assert
    e.Code.Should().Be(CardCodes.ConsentMismatch);
    h.Repo.Cards.Single().Status.Should().Be(SavedCardStatus.Pending);
  }

  [Fact]
  public async Task AnUnknownConsentIsNotFound()
  {
    // Arrange
    var h = new CardHarness();
    var (setup, _) = h.ReadyToComplete("u1");
    // Act
    var e = CardHarness.Err(await h.Service.Complete("u1", setup.Id, "cst_missing"));
    // Assert
    e.Kind.Should().Be(CardFailureKind.NotFound);
  }

  [Fact]
  public async Task CompleteNeedsTheConsentId()
  {
    // Arrange
    var h = new CardHarness();
    var (setup, _) = h.ReadyToComplete("u1");
    // Act & Assert
    CardHarness.Err(await h.Service.Complete("u1", setup.Id, null)).Kind.Should().Be(CardFailureKind.Invalid);
  }

  [Fact]
  public async Task NobodyCanCompleteSomeoneElsesSetup()
  {
    // Arrange
    var h = new CardHarness();
    var (setup, _) = h.ReadyToComplete("u1");
    h.Repo.Customers["u2"] = "cus_u2";

    // Act
    var e = CardHarness.Err(await h.Service.Complete("u2", setup.Id, "cst_1"));

    // Assert
    e.Kind.Should().Be(CardFailureKind.NotFound);
    e.Code.Should().Be(CardCodes.SetupNotFound);
    CardHarness.Err(await h.Service.Complete("u1", Guid.NewGuid(), "cst_1")).Code.Should().Be(CardCodes.SetupNotFound);
  }

  [Fact]
  public async Task CompletingTwiceIsIdempotent()
  {
    // Arrange
    var h = new CardHarness();
    var (setup, _) = h.ReadyToComplete("u1");
    // Act
    var a = await h.Service.Complete("u1", setup.Id, "cst_1");
    var b = await h.Service.Complete("u1", setup.Id, "cst_1");

    // Assert
    b.SuccessOrDefault()!.Id.Should().Be(a.SuccessOrDefault()!.Id);
    h.Gateway.Disabled.Should().BeEmpty();
  }

  [Fact]
  public async Task AFailedOrReplacedSetupCannotBeCompleted()
  {
    // Arrange
    var h = new CardHarness();
    var (old, _) = h.ReadyToComplete("u1");
    await h.Service.Setup("u1"); // older Pending row becomes Failed
    // Act
    var e = CardHarness.Err(await h.Service.Complete("u1", old.Id, "cst_1"));
    // Assert
    e.Kind.Should().Be(CardFailureKind.Conflict);
    e.Code.Should().Be(CardCodes.SetupNotPending);
  }

  [Fact]
  public async Task ACardConsentCannotBeAttachedToTwoCards()
  {
    // Arrange
    var h = new CardHarness();
    var (s1, _) = h.ReadyToComplete("u1", "cst_shared");
    await h.Service.Complete("u1", s1.Id, "cst_shared");
    // Arrange
    h.Repo.Customers["u2"] = "cus_u2";
    var s2 = h.Pending("u2");
    h.Gateway.Consents["cst_shared"] = h.Gateway.Consents["cst_shared"] with { CustomerId = "cus_u2", SetupRef = s2.SetupRef };

    // Act
    var e = CardHarness.Err(await h.Service.Complete("u2", s2.Id, "cst_shared"));
    // Assert
    e.Kind.Should().Be(CardFailureKind.Conflict);
  }
}

public class CardServiceRemoveTests
{
  [Fact]
  public async Task RemovingTheCurrentCardDisablesItsConsent()
  {
    // Arrange
    var h = new CardHarness();
    var (s, _) = h.ReadyToComplete("u1");
    await h.Service.Complete("u1", s.Id, "cst_1");

    // Act
    (await h.Service.Remove("u1")).IsSuccess().Should().BeTrue();

    // Assert
    h.Repo.Cards.Single().Status.Should().Be(SavedCardStatus.Removed);
    h.Gateway.Disabled.Should().Equal("cst_1");
    (await h.Service.GetCurrent("u1")).SuccessOrDefault().Should().BeNull();
  }

  [Fact]
  public async Task RemovingAnInvalidCardWorksToo()
  {
    // Arrange
    var h = new CardHarness();
    h.Repo.Seed("u1", SavedCardStatus.Invalid, "cst_x", invalidAt: DateTime.UtcNow);
    // Act & Assert
    (await h.Service.Remove("u1")).IsSuccess().Should().BeTrue();
    // Assert
    h.Gateway.Disabled.Should().Equal("cst_x");
  }

  [Fact]
  public async Task WithNoCardItIsNotFound()
  {
    // Arrange
    var h = new CardHarness();
    // Act
    var e = CardHarness.Err(await h.Service.Remove("u1"));
    // Assert
    e.Kind.Should().Be(CardFailureKind.NotFound);
    e.Code.Should().Be(CardCodes.NoCard);
  }
}

// the payment_consent.* webhook runs the same code as complete
public class CardServiceConsentWebhookTests
{
  [Fact]
  public async Task WebhookActivatesThePendingSetupWithoutTheBrowserCall()
  {
    // Arrange
    var h = new CardHarness();
    var (setup, _) = h.ReadyToComplete("u1");

    // Act
    (await h.Service.HandleConsentEvent("cst_1")).IsSuccess().Should().BeTrue();

    // Assert
    h.Repo.Cards.Single(x => x.Id == setup.Id).Status.Should().Be(SavedCardStatus.Active);
    // and the browser call that arrives afterwards just reports the card
    var late = await h.Service.Complete("u1", setup.Id, "cst_1");
    late.SuccessOrDefault()!.Status.Should().Be(SavedCardStatus.Active);
  }

  [Fact]
  public async Task WebhookAfterCompleteChangesNothing()
  {
    // Arrange
    var h = new CardHarness();
    var (setup, _) = h.ReadyToComplete("u1");
    await h.Service.Complete("u1", setup.Id, "cst_1");
    var before = h.Repo.Cards.ToList();

    // Act
    (await h.Service.HandleConsentEvent("cst_1")).IsSuccess().Should().BeTrue();
    (await h.Service.HandleConsentEvent("cst_1")).IsSuccess().Should().BeTrue();

    // Assert
    h.Repo.Cards.Should().BeEquivalentTo(before);
    h.Gateway.Disabled.Should().BeEmpty();
  }

  public static TheoryData<string> UnknownConsentsAreAcknowledgedData =>
    new()
    {
      { "cst_unknown" },
      { "" },
    };

  [Theory]
  [MemberData(nameof(UnknownConsentsAreAcknowledgedData))]
  public async Task UnknownConsentsAreAcknowledged(string id)
  {
    // Arrange
    var h = new CardHarness();
    // Act & Assert
    (await h.Service.HandleConsentEvent(id)).IsSuccess().Should().BeTrue();
    // Assert
    h.Repo.Cards.Should().BeEmpty();
  }

  [Fact]
  public async Task AConsentOfAnUnknownCustomerOrWithoutASetupIsIgnored()
  {
    // Arrange
    var h = new CardHarness();
    h.Gateway.Verified("cus_stranger", "cst_a");
    // Act & Assert
    (await h.Service.HandleConsentEvent("cst_a")).IsSuccess().Should().BeTrue();

    // Arrange
    h.Repo.Customers["u1"] = "cus_u1";
    h.Gateway.Verified("cus_u1", "cst_b");
    // Act & Assert
    (await h.Service.HandleConsentEvent("cst_b")).IsSuccess().Should().BeTrue();
    h.Repo.Cards.Should().BeEmpty("no pending setup: nothing to activate");
  }

  [Fact]
  public async Task AConsentNotYetVerifiedIsIgnored()
  {
    // Arrange
    var h = new CardHarness();
    var (setup, consent) = h.ReadyToComplete("u1");
    h.Gateway.Consents["cst_1"] = consent with { Status = "PENDING_VERIFICATION" };
    // Act
    (await h.Service.HandleConsentEvent("cst_1")).IsSuccess().Should().BeTrue();
    // Assert
    h.Repo.Cards.Single(x => x.Id == setup.Id).Status.Should().Be(SavedCardStatus.Pending);
  }

  [Fact]
  public async Task ADisabledConsentTurnsTheCurrentCardOff()
  {
    // Arrange
    var h = new CardHarness();
    var (setup, _) = h.ReadyToComplete("u1");
    await h.Service.Complete("u1", setup.Id, "cst_1");
    h.Gateway.Consents["cst_1"] = h.Gateway.Consents["cst_1"] with { Status = "DISABLED" };

    // Act
    (await h.Service.HandleConsentEvent("cst_1")).IsSuccess().Should().BeTrue();

    // Assert
    var card = h.Repo.Cards.Single();
    card.Status.Should().Be(SavedCardStatus.Invalid, "Invalid pauses its card bookings; Removed would just lose the card");
    card.InvalidReason.Should().Be(CardCodes.ConsentDisabled);
    h.Service.CanReactivate(card).Should().BeFalse("a disabled consent can never be revived by a click");
  }

  [Fact]
  public async Task AGatewayErrorMakesTheWebhookRetryable()
  {
    // Arrange
    var h = new CardHarness();
    h.ReadyToComplete("u1");
    h.Gateway.Down = true;
    // Act & Assert
    (await h.Service.HandleConsentEvent("cst_1")).IsFailure().Should().BeTrue();
  }
}
