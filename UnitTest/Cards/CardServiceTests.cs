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
    // the hosted page confirms an amount-0 intent created for this setup: its id and client secret come back
    a.SuccessOrDefault()!.IntentId.Should().Be($"int_{a.SuccessOrDefault()!.SetupRef}");
    a.SuccessOrDefault()!.ClientSecret.Should().Be($"secret_int_{a.SuccessOrDefault()!.SetupRef}");
    a.SuccessOrDefault()!.Currency.Should().Be("SGD");
    a.SuccessOrDefault()!.CountryCode.Should().Be("SG");
    h.Repo.Cards.Single(x => x.Id == a.SuccessOrDefault()!.SetupId).IntentId.Should().Be(a.SuccessOrDefault()!.IntentId);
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
    // Act & Assert: each one reaches the card network (a card was typed on the hosted page)
    var first = (await h.Service.Setup("u1")).SuccessOrDefault()!;
    h.Gateway.Attempt(first.IntentId);
    for (var i = 1; i < 5; i++)
    {
      var s = (await h.Service.Setup("u1")).SuccessOrDefault()!;
      h.Gateway.Attempt(s.IntentId);
    }

    // Act
    var sixth = await h.Service.Setup("u1");
    var e = CardHarness.Err(sixth);
    // Assert
    e.Kind.Should().Be(CardFailureKind.TooManyRequests);
    e.Code.Should().Be(CardCodes.SetupLimit);
    // it says when the oldest attempt leaves the 24 h window
    e.RetryAfter.Should().Be(h.Repo.Cards.Single(x => x.IntentId == first.IntentId).CreatedAt.AddDays(1));

    // Arrange
    // another user is unaffected; a day later the same user may try again
    // Act & Assert
    (await h.Service.Setup("u2")).IsSuccess().Should().BeTrue();
    h.Clock.Advance(TimeSpan.FromHours(24.1));
    (await h.Service.Setup("u1")).IsSuccess().Should().BeTrue();
  }

  [Fact]
  public async Task SetupsAbandonedBeforeAnyCardAttemptDoNotUseTheAllowance()
  {
    // Arrange
    var h = new CardHarness();
    // Act: the hosted page is opened and left, again and again (more than the allowance of 5)
    for (var i = 0; i < 8; i++)
      (await h.Service.Setup("u1")).IsSuccess().Should().BeTrue();

    // Assert: still free to start another
    (await h.Service.Setup("u1")).IsSuccess().Should().BeTrue();
  }

  [Fact]
  public async Task OnlyRealAttemptsCountAndTheRetryTimeIsWhenTheOldestOneLeavesTheWindow()
  {
    // Arrange
    var h = new CardHarness();
    var attempted = new List<(string Intent, DateTime At)>();
    // Act: 5 real attempts an hour apart, each preceded by an abandoned setup
    for (var i = 0; i < 5; i++)
    {
      (await h.Service.Setup("u1")).IsSuccess().Should().BeTrue();
      var real = (await h.Service.Setup("u1")).SuccessOrDefault()!;
      h.Gateway.Attempt(real.IntentId);
      attempted.Add((real.IntentId, h.Clock.GetUtcNow().UtcDateTime));
      h.Clock.Advance(TimeSpan.FromHours(1));
    }

    // Assert: the allowance is used up, and the answer names the 1st attempt's expiry
    var refused = CardHarness.Err(await h.Service.Setup("u1"));
    refused.Code.Should().Be(CardCodes.SetupLimit);
    refused.RetryAfter.Should().Be(new DateTimeOffset(attempted[0].At.AddDays(1), TimeSpan.Zero));

    // Act: a second before that moment it is still refused, AT that moment it is allowed (the boundary is exclusive)
    h.Clock.Advance(refused.RetryAfter!.Value - h.Clock.GetUtcNow() - TimeSpan.FromSeconds(1));
    CardHarness.Err(await h.Service.Setup("u1")).Code.Should().Be(CardCodes.SetupLimit);
    h.Clock.Advance(TimeSpan.FromSeconds(1));
    // Assert
    h.Clock.GetUtcNow().Should().Be(refused.RetryAfter!.Value);
    (await h.Service.Setup("u1")).IsSuccess().Should().BeTrue();
  }

  [Fact]
  public async Task ASavedCardCountsWithoutAskingTheGateway()
  {
    // Arrange: 5 finished setups (a card was saved, then replaced)
    var h = new CardHarness();
    for (var i = 0; i < 5; i++)
      h.Repo.Seed("u1", SavedCardStatus.Removed, consent: $"cst_{i}");
    var reads = h.Gateway.SetupIntentReads;

    // Act
    var e = CardHarness.Err(await h.Service.Setup("u1"));

    // Assert
    e.Code.Should().Be(CardCodes.SetupLimit);
    e.RetryAfter.Should().NotBeNull();
    h.Gateway.SetupIntentReads.Should().Be(reads);
  }

  [Fact]
  public async Task AFullWindowOfUnjudgeableSetupsKeepsCounting()
  {
    // Arrange: 5 setups, the gateway cannot say whether a card was tried on any of them
    var h = new CardHarness();
    for (var i = 0; i < 5; i++)
      (await h.Service.Setup("u1")).IsSuccess().Should().BeTrue();
    h.Gateway.Down = true;

    // Act
    var e = CardHarness.Err(await h.Service.Setup("u1"));

    // Assert: refused, never loosened on a guess (and the outage is not reported as a throttle with no retry time)
    e.Code.Should().Be(CardCodes.SetupLimit);
    e.RetryAfter.Should().NotBeNull();
  }

  [Fact]
  public async Task ANewSetupCancelsTheUnattemptedIntentItReplacesButNotAnAttemptedOne()
  {
    // Arrange
    var h = new CardHarness();
    var abandoned = (await h.Service.Setup("u1")).SuccessOrDefault()!;
    var tried = (await h.Service.Setup("u1")).SuccessOrDefault()!;
    h.Gateway.CancelledSetupIntents.Should().Equal(abandoned.IntentId);
    h.Gateway.SetupIntents[abandoned.IntentId].Cancelled.Should().BeTrue();
    h.Gateway.Attempt(tried.IntentId);

    // Act: the customer started a card on `tried`, then opens a third setup
    var third = (await h.Service.Setup("u1")).SuccessOrDefault()!;

    // Assert: the one with a card attempt is left alone (it may be finishing 3DS), and only the live one is open
    h.Gateway.CancelledSetupIntents.Should().Equal(abandoned.IntentId);
    h.Gateway.SetupIntents[tried.IntentId].Cancelled.Should().BeFalse();
    h.Gateway.SetupIntents.Values.Count(v => !v.Cancelled && !v.HasAttempt).Should().Be(1);
    h.Gateway.SetupIntents[third.IntentId].Cancelled.Should().BeFalse();
  }

  [Fact]
  public async Task AReplacedIntentThatCouldNotBeCancelledStillCounts()
  {
    // Arrange: the gateway refuses every cancel, so each replaced intent stays open (a stale tab could confirm it)
    var h = new CardHarness();
    h.Gateway.CancelFails = true;
    for (var i = 0; i < 5; i++)
      (await h.Service.Setup("u1")).IsSuccess().Should().BeTrue();
    // 4 replaced-and-open + the live one = 4 counted: one allowance left
    (await h.Service.Setup("u1")).IsSuccess().Should().BeTrue();

    // Act: now 5 replaced-and-open intents count
    var e = CardHarness.Err(await h.Service.Setup("u1"));

    // Assert
    e.Code.Should().Be(CardCodes.SetupLimit);
    e.RetryAfter.Should().NotBeNull();
  }

  [Fact]
  public async Task AnIntentTheGatewayDoesNotKnowCountsBecauseNothingProvesItWasNeverTried()
  {
    // Arrange: 5 setups; the gateway answers "no such intent" (or a 404 from a bad URL) for each
    var h = new CardHarness();
    for (var i = 0; i < 5; i++)
      (await h.Service.Setup("u1")).IsSuccess().Should().BeTrue();
    h.Gateway.SetupIntents.Clear();

    // Act & Assert
    CardHarness.Err(await h.Service.Setup("u1")).Code.Should().Be(CardCodes.SetupLimit);
  }

  [Fact]
  public async Task ALostRaceAtTheCapThenADatabaseOutageIsADependencyFailureNotARetrylessThrottle()
  {
    // Arrange: the first look at the window passes; the atomic insert refuses (a parallel request took the slot);
    // the second look at the window fails
    var h = new CardHarness();
    h.Repo.ForceCapRefusal = true;
    h.Repo.FailListFromCall = 2;

    // Act
    var e = CardHarness.Err(await h.Service.Setup("u1"));

    // Assert
    e.Kind.Should().Be(CardFailureKind.Unavailable);
    e.RetryAfter.Should().BeNull();
  }

  [Fact]
  public async Task UnattemptedSetupsAreCappedToo()
  {
    // Arrange: a loose safety valve on gateway calls: starts are capped at 2x the allowance
    var h = new CardHarness(s => s with { MaxSetupsPerDay = 2 });
    var started = new List<DateTime>();
    for (var i = 0; i < 4; i++)
    {
      (await h.Service.Setup("u1")).IsSuccess().Should().BeTrue();
      started.Add(h.Clock.GetUtcNow().UtcDateTime);
      h.Clock.Advance(TimeSpan.FromMinutes(10));
    }

    // Act
    var e = CardHarness.Err(await h.Service.Setup("u1"));

    // Assert
    e.Kind.Should().Be(CardFailureKind.TooManyRequests);
    e.RetryAfter.Should().Be(new DateTimeOffset(started[0].AddDays(1), TimeSpan.Zero));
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
    var r = await h.Complete("u1", setup.Id, consent.ConsentId);

    // Assert
    var card = r.SuccessOrDefault()!;
    card.Status.Should().Be(SavedCardStatus.Active);
    card.ConsentId.Should().Be("cst_1");
    card.Last4.Should().Be("4242");
    card.Brand.Should().Be("visa");
    card.ExpMonth.Should().Be(12);
    card.ThreeDsResult.Should().Be("Y");
    (await h.Service.GetCurrent("u1")).SuccessOrDefault()!.Id.Should().Be(setup.Id);
  }

  [Fact]
  public async Task ANewCardReplacesTheOldAndDisablesItsConsent()
  {
    // Arrange
    var h = new CardHarness();
    var (s1, c1) = h.ReadyToComplete("u1", "cst_old");
    await h.Complete("u1", s1.Id, c1.ConsentId);

    // Arrange
    var s2 = h.Pending("u1");
    h.Gateway.Verified("cus_u1", "cst_new", "0002", setupRef: s2.SetupRef);
    // Act
    var r = await h.Complete("u1", s2.Id, "cst_new");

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
    var r = await h.Complete("u1", s.Id, "cst_good");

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
    var e = CardHarness.Err(await h.Complete("u1", setup.Id, "cst_1"));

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
    var e = CardHarness.Err(await h.Complete("u1", setup.Id, "cst_1"));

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
    var e = CardHarness.Err(await h.Complete("u1", setup.Id, "cst_1"));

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
    var e = CardHarness.Err(await h.Complete("u1", setup.Id, "cst_1"));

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
    var e = CardHarness.Err(await h.Complete("u1", setup.Id, "cst_missing"));
    // Assert
    e.Kind.Should().Be(CardFailureKind.NotFound);
  }

  [Fact]
  public async Task CompleteBeforeTheHostedPageFinishedIsNotAnErrorJustNotYet()
  {
    // Arrange: the intent exists but the customer has not confirmed it
    var h = new CardHarness();
    var (setup, _) = h.ReadyToComplete("u1");
    h.Gateway.SetupIntents[setup.IntentId!] = new SetupIntentView { Id = setup.IntentId!, Status = "REQUIRES_PAYMENT_METHOD", Amount = 0m, CustomerId = "cus_u1", SetupRef = setup.SetupRef };
    // Act & Assert
    var e = CardHarness.Err(await h.Service.Complete("u1", setup.Id));
    e.Kind.Should().Be(CardFailureKind.Conflict);
    e.Code.Should().Be(CardCodes.NotVerified);
  }

  [Fact]
  public async Task ACancelledSetupIntentIsNotAVerifiedCard()
  {
    var h = new CardHarness();
    var (setup, _) = h.ReadyToComplete("u1");
    h.Gateway.SetupIntents[setup.IntentId!] = new SetupIntentView { Id = setup.IntentId!, Status = "CANCELLED", Amount = 0m, CustomerId = "cus_u1", SetupRef = setup.SetupRef };
    CardHarness.Err(await h.Service.Complete("u1", setup.Id)).Code.Should().Be(CardCodes.NotVerified);
    h.Repo.Cards.Single(x => x.Id == setup.Id).Status.Should().Be(SavedCardStatus.Pending);
  }

  [Fact]
  public async Task OnlyTheConsentOfTheSetupsOwnIntentActivates()
  {
    // Arrange: the intent says consent cst_other, which a DIFFERENT intent created (same customer, same setup_ref)
    var h = new CardHarness();
    var (setup, _) = h.ReadyToComplete("u1");
    h.Gateway.Verified("cus_u1", "cst_other", setupRef: setup.SetupRef, intentId: "int_someone_else");
    h.Gateway.SetupIntents[setup.IntentId!] = new SetupIntentView { Id = setup.IntentId!, Status = "SUCCEEDED", Amount = 0m, CustomerId = "cus_u1", SetupRef = setup.SetupRef, ConsentId = "cst_other" };
    // Act
    var e = CardHarness.Err(await h.Service.Complete("u1", setup.Id));
    // Assert
    e.Code.Should().Be(CardCodes.SetupMismatch);
    h.Repo.Cards.Single(x => x.Id == setup.Id).Status.Should().Be(SavedCardStatus.Pending);
  }

  [Fact]
  public async Task AnIntentOfAnotherSetupOrWithAnAmountOrAnotherCustomerIsRefused()
  {
    var h = new CardHarness();
    var (setup, consent) = h.ReadyToComplete("u1");
    SetupIntentView Ok() => new() { Id = setup.IntentId!, Status = "SUCCEEDED", Amount = 0m, CustomerId = "cus_u1", SetupRef = setup.SetupRef, ConsentId = consent.ConsentId };

    h.Gateway.SetupIntents[setup.IntentId!] = Ok() with { SetupRef = "ref_other" };
    CardHarness.Err(await h.Service.Complete("u1", setup.Id)).Code.Should().Be(CardCodes.SetupMismatch);
    h.Gateway.SetupIntents[setup.IntentId!] = Ok() with { Amount = 5m };
    CardHarness.Err(await h.Service.Complete("u1", setup.Id)).Code.Should().Be(CardCodes.SetupMismatch);
    h.Gateway.SetupIntents[setup.IntentId!] = Ok() with { CustomerId = "cus_u2" };
    CardHarness.Err(await h.Service.Complete("u1", setup.Id)).Code.Should().Be(CardCodes.ConsentMismatch);
    // paid but its consent is not visible yet: retryable (409), never a failure
    h.Gateway.SetupIntents[setup.IntentId!] = Ok() with { ConsentId = null };
    var notYet = CardHarness.Err(await h.Service.Complete("u1", setup.Id));
    notYet.Code.Should().Be(CardCodes.NotVerified);
    notYet.Kind.Should().Be(CardFailureKind.Conflict);
    // the gateway did not state the amount: never taken for 0
    h.Gateway.SetupIntents[setup.IntentId!] = Ok() with { Amount = null };
    CardHarness.Err(await h.Service.Complete("u1", setup.Id)).Code.Should().Be(CardCodes.SetupMismatch);
    h.Repo.Cards.Single(x => x.Id == setup.Id).Status.Should().Be(SavedCardStatus.Pending);

    // all fine -> activates
    h.Gateway.SetupIntents[setup.IntentId!] = Ok();
    (await h.Service.Complete("u1", setup.Id)).IsSuccess().Should().BeTrue();
  }

  [Fact]
  public async Task AReplacedSetupWhoseCustomerStillPaidHasItsConsentRevoked()
  {
    // Arrange: a newer setup replaced this one, but the customer finished the hosted page of the old one
    var h = new CardHarness();
    var (old, _) = h.ReadyToComplete("u1", "cst_old");
    h.Repo.Put(old with { Status = SavedCardStatus.Failed });
    // Act
    var e = CardHarness.Err(await h.Complete("u1", old.Id, "cst_old"));
    // Assert: refused, and the consent that can never be used is revoked
    e.Code.Should().Be(CardCodes.SetupNotPending);
    h.Gateway.Disabled.Should().Contain("cst_old");
    h.Repo.GetCurrent("u1").Result.SuccessOrDefault().Should().BeNull();
  }

  [Fact]
  public async Task AReplacedSetupThatWasNeverPaidJustSaysItIsNoLongerPending()
  {
    var h = new CardHarness();
    var (old, _) = h.ReadyToComplete("u1", "cst_old");
    h.Repo.Put(old with { Status = SavedCardStatus.Failed });
    h.Gateway.SetupIntents[old.IntentId!] = new SetupIntentView { Id = old.IntentId!, Status = "REQUIRES_PAYMENT_METHOD", Amount = 0m, CustomerId = "cus_u1", SetupRef = old.SetupRef };
    CardHarness.Err(await h.Service.Complete("u1", old.Id)).Code.Should().Be(CardCodes.SetupNotPending);
    h.Gateway.Disabled.Should().BeEmpty();
  }

  [Fact]
  public async Task ASetupWithoutAnIntentCannotBeCompleted()
  {
    // Arrange: an old Pending row from before hosted setups
    var h = new CardHarness();
    h.Repo.Customers["u1"] = "cus_u1";
    var old = h.Repo.Seed("u1", SavedCardStatus.Pending);
    // Act & Assert
    var e = CardHarness.Err(await h.Service.Complete("u1", old.Id));
    e.Code.Should().Be(CardCodes.SetupNotPending);
    h.Gateway.SetupIntents.Should().BeEmpty();
  }

  [Fact]
  public async Task ABrowserThatNamesNoConsentStillCompletesWhenAWebhookAlreadyActivated()
  {
    // Arrange
    var h = new CardHarness();
    var (setup, consent) = h.ReadyToComplete("u1");
    (await h.Service.HandleConsentEvent(consent.ConsentId)).IsSuccess().Should().BeTrue();
    // Act
    var r = await h.Service.Complete("u1", setup.Id);
    // Assert
    r.SuccessOrDefault()!.Status.Should().Be(SavedCardStatus.Active);
  }

  [Fact]
  public async Task NobodyCanCompleteSomeoneElsesSetup()
  {
    // Arrange
    var h = new CardHarness();
    var (setup, _) = h.ReadyToComplete("u1");
    h.Repo.Customers["u2"] = "cus_u2";

    // Act
    var e = CardHarness.Err(await h.Complete("u2", setup.Id, "cst_1"));

    // Assert
    e.Kind.Should().Be(CardFailureKind.NotFound);
    e.Code.Should().Be(CardCodes.SetupNotFound);
    CardHarness.Err(await h.Service.Complete("u1", Guid.NewGuid())).Code.Should().Be(CardCodes.SetupNotFound);
  }

  [Fact]
  public async Task CompletingTwiceIsIdempotent()
  {
    // Arrange
    var h = new CardHarness();
    var (setup, _) = h.ReadyToComplete("u1");
    // Act
    var a = await h.Complete("u1", setup.Id, "cst_1");
    var b = await h.Complete("u1", setup.Id, "cst_1");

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
    var e = CardHarness.Err(await h.Complete("u1", old.Id, "cst_1"));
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
    await h.Complete("u1", s1.Id, "cst_shared");
    // Arrange
    h.Repo.Customers["u2"] = "cus_u2";
    var s2 = h.Pending("u2");
    h.Gateway.Consents["cst_shared"] = h.Gateway.Consents["cst_shared"] with { CustomerId = "cus_u2", SetupRef = s2.SetupRef, InitialPaymentIntentId = s2.IntentId };

    // Act
    var e = CardHarness.Err(await h.Complete("u2", s2.Id, "cst_shared"));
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
    await h.Complete("u1", s.Id, "cst_1");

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
    var late = await h.Complete("u1", setup.Id, "cst_1");
    late.SuccessOrDefault()!.Status.Should().Be(SavedCardStatus.Active);
  }

  [Fact]
  public async Task WebhookAfterCompleteChangesNothing()
  {
    // Arrange
    var h = new CardHarness();
    var (setup, _) = h.ReadyToComplete("u1");
    await h.Complete("u1", setup.Id, "cst_1");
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
    await h.Complete("u1", setup.Id, "cst_1");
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
