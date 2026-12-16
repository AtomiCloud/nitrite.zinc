using Domain.Card;
using FluentAssertions;

namespace UnitTest.Cards;

// Review fixes on card-on-file: one place for the consent check, setup correlation,
// atomic setup quota, durable consent revocation.
public class ConsentVerificationTests
{
  private static ConsentView View(string status, string? threeDs = "Y", string? by = "merchant", string? reason = "unscheduled") =>
    new()
    {
      ConsentId = "c",
      Status = status,
      ThreeDsResult = threeDs,
      NextTriggeredBy = by,
      MerchantTriggerReason = reason,
    };

  public static TheoryData<ConsentView, bool, ConsentVerdict> Cases =>
    new()
    {
      { View("VERIFIED"), true, ConsentVerdict.Verified },
      { View("verified"), true, ConsentVerdict.Verified },
      // strict FAILS CLOSED: missing or unknown fields are never waved through
      { View("VERIFIED", by: null, reason: null), true, ConsentVerdict.Rejected },
      { View("VERIFIED", by: null), true, ConsentVerdict.Rejected },
      { View("VERIFIED", reason: null), true, ConsentVerdict.Rejected },
      { View("VERIFIED", threeDs: "SOMETHING_NEW"), true, ConsentVerdict.Rejected },
      { View("VERIFIED", threeDs: "y"), true, ConsentVerdict.Verified },
      // attempted (the issuer took liability) counts, per the default success list
      { View("VERIFIED", threeDs: "A"), true, ConsentVerdict.Verified },
      // the EMV failures never do
      { View("VERIFIED", threeDs: "N"), true, ConsentVerdict.Rejected },
      { View("VERIFIED", threeDs: "U"), true, ConsentVerdict.Rejected },
      { View("VERIFIED", threeDs: "R"), true, ConsentVerdict.Rejected },
      { View("VERIFIED", threeDs: "C"), true, ConsentVerdict.Rejected },
      { View("REQUIRES_CUSTOMER_ACTION"), true, ConsentVerdict.Pending },
      { View("PENDING_VERIFICATION"), true, ConsentVerdict.Pending },
      { View("DISABLED"), true, ConsentVerdict.Rejected },
      { View("FAILED"), true, ConsentVerdict.Rejected },
      { View("VERIFIED", threeDs: null), true, ConsentVerdict.Rejected },
      { View("VERIFIED", threeDs: "  "), true, ConsentVerdict.Rejected },
      { View("VERIFIED", threeDs: "FAILED"), true, ConsentVerdict.Rejected },
      { View("VERIFIED", by: "customer"), true, ConsentVerdict.Rejected },
      { View("VERIFIED", reason: "scheduled"), true, ConsentVerdict.Rejected },
      // the sandbox may not return the extra fields: status VERIFIED alone
      { View("VERIFIED", threeDs: null), false, ConsentVerdict.Verified },
      { View("REQUIRES_CUSTOMER_ACTION", threeDs: null), false, ConsentVerdict.Pending },
      { View("DISABLED", threeDs: null), false, ConsentVerdict.Rejected },
    };

  [Theory]
  [MemberData(nameof(Cases))]
  public void DecidesTheVerdict(ConsentView view, bool strict, ConsentVerdict expected) =>
    // Act & Assert
    ConsentVerification.Evaluate(view, strict).Should().Be(expected);

  [Theory]
  // require3ds=false relaxes ONLY the 3DS outcome: the consent kind checks stay
  [InlineData("VERIFIED", null, "merchant", "unscheduled", ConsentVerdict.Verified)]
  [InlineData("VERIFIED", "N", "merchant", "unscheduled", ConsentVerdict.Verified)]
  [InlineData("VERIFIED", null, "customer", "unscheduled", ConsentVerdict.Rejected)]
  [InlineData("VERIFIED", null, "merchant", "scheduled", ConsentVerdict.Rejected)]
  [InlineData("VERIFIED", null, null, null, ConsentVerdict.Rejected)]
  [InlineData("PENDING_VERIFICATION", null, "merchant", "unscheduled", ConsentVerdict.Pending)]
  [InlineData("DISABLED", null, "merchant", "unscheduled", ConsentVerdict.Rejected)]
  public void RequireThreeDsOffRelaxesOnlyTheThreeDsOutcome(string status, string? threeDs, string? by, string? reason, ConsentVerdict expected) =>
    ConsentVerification.Evaluate(View(status, threeDs, by, reason), strict: true, require3ds: false).Should().Be(expected);

  [Fact]
  public void TheSuccessValuesAreConfigurable()
  {
    ConsentVerification.Evaluate(View("VERIFIED", threeDs: "A"), true, ["Y"]).Should().Be(ConsentVerdict.Rejected, "attempted removed from the list");
    ConsentVerification.Evaluate(View("VERIFIED", threeDs: "Y"), true, ["y"]).Should().Be(ConsentVerdict.Verified);
  }

  [Theory]
  [InlineData("Y", null, "Y")]
  [InlineData("a", null, "A")]
  [InlineData(null, "05", "Y")]
  [InlineData(null, "02", "Y")]
  [InlineData(null, "06", "A")]
  [InlineData(null, "01", "A")]
  [InlineData(null, "00", "N")]
  [InlineData(null, "07", null)]
  [InlineData("", "", null)]
  [InlineData(null, null, null)]
  [InlineData("Z", "05", "Y")]
  [InlineData("N", "05", "N")]
  public void TheOutcomeIsTheEmvStatusThenTheEci(string? paResStatus, string? eci, string? expected) =>
    ThreeDs.Summarize(paResStatus, eci).Should().Be(expected);
}

public class CardSetupHardeningTests
{
  [Fact]
  public async Task ASetupForAUserWithNoRowIsRefusedBeforeAnyGatewayCall()
  {
    var h = new CardHarness();
    h.Repo.UnregisteredUsers.Add("ghost");

    var e = CardHarness.Err(await h.Service.Setup("ghost"));

    e.Kind.Should().Be(CardFailureKind.Conflict);
    e.Code.Should().Be(CardCodes.UserNotRegistered);
    h.Gateway.CustomersCreated.Should().Be(0, "no Airwallex customer is created for somebody who cannot have one");
    h.Repo.Cards.Should().BeEmpty();
  }

  [Fact]
  public async Task StrictWithoutRequire3dsActivatesACardWhoseConsentHasNoThreeDsOutcome()
  {
    var h = new CardHarness(s => s with { Require3ds = false });
    var (setup, consent) = h.ReadyToComplete("u1");
    h.Gateway.Consents["cst_1"] = consent with { ThreeDsResult = null };

    var card = (await h.Service.Complete("u1", setup.Id, "cst_1")).SuccessOrDefault();

    card.Should().NotBeNull();
    h.Gateway.LastRead3ds.Should().BeFalse("nothing needs the 3DS outcome, so the initial payment is not read");
  }

  [Fact]
  public async Task StrictWithRequire3dsReadsTheOutcomeAndRejectsAConsentWithoutOne()
  {
    var h = new CardHarness();
    var (setup, consent) = h.ReadyToComplete("u1");
    h.Gateway.Consents["cst_1"] = consent with { ThreeDsResult = null };

    var e = CardHarness.Err(await h.Service.Complete("u1", setup.Id, "cst_1"));

    e.Code.Should().Be(CardCodes.NotVerified);
    h.Gateway.LastRead3ds.Should().BeTrue();
  }

  [Fact]
  public async Task AConsentCreatedForAnotherSetupNeverActivatesThisOne()
  {
    // Arrange
    var h = new CardHarness();
    var (setup, consent) = h.ReadyToComplete("u1");
    h.Gateway.Consents["cst_1"] = consent with { SetupRef = "ref_of_an_earlier_setup" };

    // Act
    var e = CardHarness.Err(await h.Service.Complete("u1", setup.Id, "cst_1"));

    // Assert
    e.Code.Should().Be(CardCodes.SetupMismatch);
    h.Repo.Cards.Single().Status.Should().Be(SavedCardStatus.Pending);
  }

  [Fact]
  public async Task StrictModeRequiresTheSetupIdOnTheConsentInTheBrowserPathToo()
  {
    // Arrange
    var h = new CardHarness();
    var (setup, consent) = h.ReadyToComplete("u1");
    h.Gateway.Consents["cst_1"] = consent with { SetupRef = null };

    // Act
    var e = CardHarness.Err(await h.Service.Complete("u1", setup.Id, "cst_1"));

    // Assert
    e.Code.Should().Be(CardCodes.SetupMismatch);
    h.Repo.Cards.Single().Status.Should().Be(SavedCardStatus.Pending);
  }

  [Fact]
  public async Task ARejectedConsentOfAnotherSetupNeverFailsThisSetup()
  {
    // Arrange
    var h = new CardHarness();
    var (setup, consent) = h.ReadyToComplete("u1");
    // a bad (3DS-failed) consent that belongs to an earlier setup
    h.Gateway.Consents["cst_1"] = consent with { ThreeDsResult = "FAILED", SetupRef = "ref_of_an_earlier_setup" };

    // Act
    var e = CardHarness.Err(await h.Service.Complete("u1", setup.Id, "cst_1"));

    // Assert
    e.Code.Should().Be(CardCodes.SetupMismatch);
    h.Repo.Cards.Single().Status.Should().Be(SavedCardStatus.Pending, "it is not this setup's consent: it must not be able to fail it");
  }

  [Fact]
  public async Task TheWebhookActivatesExactlyTheSetupNamedByTheConsent()
  {
    // Arrange
    var h = new CardHarness();
    var (setup, _) = h.ReadyToComplete("u1");

    // Act
    await h.Service.HandleConsentEvent("cst_1");

    // Assert
    h.Repo.Cards.Single(x => x.Id == setup.Id).Status.Should().Be(SavedCardStatus.Active);
  }

  [Fact]
  public async Task TheWebhookOfAnotherSetupCannotDisplaceTheCurrentSetup()
  {
    // Arrange
    var h = new CardHarness();
    var (setup, consent) = h.ReadyToComplete("u1");
    h.Gateway.Consents["cst_1"] = consent with { SetupRef = "ref_of_an_earlier_setup" };

    // Act
    await h.Service.HandleConsentEvent("cst_1");

    // Assert
    h.Repo.Cards.Single(x => x.Id == setup.Id).Status.Should().Be(SavedCardStatus.Pending);
  }

  [Fact]
  public async Task TheConsentIdIsRememberedOnThePendingSetupAssoonAsTheBrowserNamesIt()
  {
    // Arrange
    var h = new CardHarness();
    var (setup, consent) = h.ReadyToComplete("u1");
    h.Gateway.Consents["cst_1"] = consent with { Status = "PENDING_VERIFICATION" };

    // Act
    await h.Service.Complete("u1", setup.Id, "cst_1");

    // Assert
    h.Repo.Ledger.Should().ContainKey("cst_1", "an erasure now knows which consent to revoke");
  }

  [Fact]
  public async Task TheWebhookRemembersTheConsentOnTheSetupBeforeActivating()
  {
    // Arrange
    var h = new CardHarness();
    var (_, _) = h.ReadyToComplete("u1");
    // Act
    await h.Service.HandleConsentEvent("cst_1");
    // Assert
    h.Repo.Ledger.Should().ContainKey("cst_1");
  }

  [Fact]
  public async Task AVerifiedConsentWhoseSetupIsGoneIsRevokedNotJustAcknowledged()
  {
    // Arrange
    var h = new CardHarness();
    var (setup, _) = h.ReadyToComplete("u1");
    // the setup was failed (e.g. by an erasure) before the verified webhook arrived
    h.Repo.Put(setup with { Status = SavedCardStatus.Failed });

    // Act & Assert
    (await h.Service.HandleConsentEvent("cst_1")).IsSuccess().Should().BeTrue();

    // Assert
    h.Gateway.Disabled.Should().Contain("cst_1");
    h.Repo.Cards.Single().Status.Should().Be(SavedCardStatus.Failed);
  }

  [Fact]
  public async Task AWebhookForAWipedUsersConsentIsRevokedAndNeverActivates()
  {
    // Arrange
    var h = new CardHarness();
    var (setup, _) = h.ReadyToComplete("u1");
    h.Repo.WipedUsers.Add("u1");

    // Act & Assert
    (await h.Service.HandleConsentEvent("cst_1")).IsSuccess().Should().BeTrue();

    // Assert
    h.Gateway.Disabled.Should().Contain("cst_1");
    h.Repo.Cards.Single(x => x.Id == setup.Id).Status.Should().NotBe(SavedCardStatus.Active);
  }

  [Fact]
  public async Task TheBrowserCallForAWipedUserIsRefusedAndTheConsentRevoked()
  {
    // Arrange
    var h = new CardHarness();
    var (setup, _) = h.ReadyToComplete("u1");
    h.Repo.WipedUsers.Add("u1");

    // Act
    var r = await h.Service.Complete("u1", setup.Id, "cst_1");

    // Assert
    r.IsFailure().Should().BeTrue();
    h.Gateway.Disabled.Should().Contain("cst_1");
  }

  [Fact]
  public async Task AConsentOfAnUnknownCustomerIsLeftAlone()
  {
    // Arrange
    var h = new CardHarness();
    var (_, consent) = h.ReadyToComplete("u1");
    h.Gateway.Consents["cst_1"] = consent with { CustomerId = "cus_someone_else_entirely" };

    // Act
    await h.Service.HandleConsentEvent("cst_1");

    // Assert
    h.Gateway.Disabled.Should().BeEmpty();
  }

  [Fact]
  public async Task AnAlreadyActivatedConsentIsNeverRevokedByARedelivery()
  {
    // Arrange
    var h = new CardHarness();
    var (setup, _) = h.ReadyToComplete("u1");
    // Act
    await h.Service.HandleConsentEvent("cst_1");
    await h.Service.HandleConsentEvent("cst_1");

    // Assert
    h.Gateway.Disabled.Should().BeEmpty();
    h.Repo.Cards.Single(x => x.Id == setup.Id).Status.Should().Be(SavedCardStatus.Active);
  }

  [Fact]
  public async Task TheWebhookIgnoresAConsentWhoseSetupBelongsToAnotherUser()
  {
    // Arrange
    var h = new CardHarness();
    var (mine, consent) = h.ReadyToComplete("u1");
    h.Repo.Customers["u2"] = "cus_u2";
    var theirs = h.Pending("u2");
    h.Gateway.Consents["cst_1"] = consent with { SetupRef = theirs.SetupRef };

    // Act
    await h.Service.HandleConsentEvent("cst_1");

    // Assert
    h.Repo.Cards.Single(x => x.Id == theirs.Id).Status.Should().Be(SavedCardStatus.Pending);
    h.Repo.Cards.Single(x => x.Id == mine.Id).Status.Should().Be(SavedCardStatus.Pending);
  }

  [Fact]
  public async Task TheWebhookLeavesAConsentWithoutASetupIdToTheBrowserInStrictMode()
  {
    // Arrange
    var h = new CardHarness();
    var (setup, consent) = h.ReadyToComplete("u1");
    h.Gateway.Consents["cst_1"] = consent with { SetupRef = null };

    // Act
    await h.Service.HandleConsentEvent("cst_1");

    // Assert
    h.Repo.Cards.Single(x => x.Id == setup.Id).Status.Should().Be(SavedCardStatus.Pending);
  }

  [Fact]
  public async Task TheSandboxFallbackNeedsAtLeastACreationTimeNewerThanTheSetup()
  {
    // Arrange
    var h = new CardHarness(s => s with { StrictConsentChecks = false });
    var (setup, consent) = h.ReadyToComplete("u1");
    // no setup id, no creation time: cannot be tied to the setup
    h.Gateway.Consents["cst_1"] = consent with { SetupRef = null, CreatedAt = null };
    // Act & Assert
    CardHarness.Err(await h.Service.Complete("u1", setup.Id, "cst_1")).Code.Should().Be(CardCodes.SetupMismatch);
    // created before the setup started: an earlier setup's consent
    h.Gateway.Consents["cst_1"] = consent with { SetupRef = null, CreatedAt = new DateTime(2026, 12, 14, 2, 0, 0, DateTimeKind.Utc) };
    CardHarness.Err(await h.Service.Complete("u1", setup.Id, "cst_1")).Code.Should().Be(CardCodes.ConsentPredatesSetup);
    // created after: accepted
    h.Gateway.Consents["cst_1"] = consent with { SetupRef = null };
    (await h.Service.Complete("u1", setup.Id, "cst_1")).IsSuccess().Should().BeTrue();
  }

  [Fact]
  public async Task AnUnverifiedConsentInCustomerActionStaysPendingForTheWebhookToo()
  {
    // Arrange
    var h = new CardHarness();
    var (setup, consent) = h.ReadyToComplete("u1");
    h.Gateway.Consents["cst_1"] = consent with { Status = "REQUIRES_CUSTOMER_ACTION" };

    // Act
    await h.Service.HandleConsentEvent("cst_1");

    // Assert
    h.Repo.Cards.Single(x => x.Id == setup.Id).Status.Should().Be(SavedCardStatus.Pending);
  }

  [Fact]
  public async Task LooseModeAcceptsAVerifiedConsentWithoutTheExtraFields()
  {
    // Arrange
    var h = new CardHarness(s => s with { StrictConsentChecks = false });
    var (setup, _) = h.ReadyToComplete("u1");
    h.Gateway.Verified("cus_u1", "cst_1", threeDs: null);

    // Act
    var r = await h.Service.Complete("u1", setup.Id, "cst_1");

    // Assert
    r.SuccessOrDefault()!.Status.Should().Be(SavedCardStatus.Active);
  }

  [Fact]
  public async Task TheDailySetupLimitIsDecidedByTheAtomicRepositoryCall()
  {
    // Arrange
    var h = new CardHarness(s => s with { MaxSetupsPerDay = 2 });
    h.Repo.Customers["u1"] = "cus_u1";

    // Act
    (await h.Service.Setup("u1")).IsSuccess().Should().BeTrue();
    (await h.Service.Setup("u1")).IsSuccess().Should().BeTrue();
    var third = CardHarness.Err(await h.Service.Setup("u1"));

    // Assert
    third.Kind.Should().Be(CardFailureKind.TooManyRequests);
    h.Repo.Cards.Count(x => x.Status == SavedCardStatus.Pending).Should().Be(1);
  }

  [Fact]
  public async Task RemovingACardQueuesTheRevocationAndARepeatedDeleteRetriesIt()
  {
    // Arrange
    var h = new CardHarness();
    h.Repo.Seed("u1", SavedCardStatus.Active, consent: "cst_x");
    h.Gateway.DisableFails = true;

    // Act
    (await h.Service.Remove("u1")).IsSuccess().Should().BeTrue();
    // Assert
    h.Repo.Jobs.Should().ContainSingle(j => !j.Done && j.Attempts == 1, "the gateway was down: still queued");

    // Arrange
    h.Gateway.DisableFails = false;
    // Act
    var again = CardHarness.Err(await h.Service.Remove("u1"));

    // Assert
    again.Code.Should().Be(CardCodes.NoCard);
    h.Gateway.Disabled.Should().Contain("cst_x", "the repeated delete retried the revocation");
    h.Repo.Jobs.Should().ContainSingle(j => j.Done);
  }

  [Fact]
  public async Task ReplacingACardQueuesTheOldConsentRevocationOnce()
  {
    // Arrange
    var h = new CardHarness();
    h.Repo.Seed("u1", SavedCardStatus.Active, consent: "cst_old");
    var (setup, _) = h.ReadyToComplete("u1", "cst_new");

    // Act
    (await h.Service.Complete("u1", setup.Id, "cst_new")).IsSuccess().Should().BeTrue();

    // Assert
    h.Gateway.Disabled.Should().Equal("cst_old");
    h.Repo.Jobs.Should().ContainSingle(j => j.ConsentId == "cst_old" && j.Done);
  }

  [Fact]
  public async Task TheWorkerStyleDrainDeliversEverythingThatIsStillQueued()
  {
    // Arrange
    var h = new CardHarness();
    h.Repo.Seed("u1", SavedCardStatus.Active, consent: "cst_a");
    h.Gateway.DisableFails = true;
    await h.Service.Remove("u1");
    h.Gateway.DisableFails = false;

    // Act & Assert
    (await h.Service.DrainConsentDisables(10)).Should().Be(1);
    (await h.Service.DrainConsentDisables(10)).Should().Be(0);
  }
}
