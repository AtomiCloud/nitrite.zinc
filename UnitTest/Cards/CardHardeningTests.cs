using Domain.Card;
using FluentAssertions;

namespace UnitTest.Cards;

// Review fixes on card-on-file: one place for the consent check, setup correlation,
// atomic setup quota, durable consent revocation.
public class ConsentVerificationTests
{
  private static ConsentView View(string status, string? threeDs = "AUTHENTICATED", string? by = "merchant", string? reason = "unscheduled") =>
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
      { View("VERIFIED", threeDs: "authenticated"), true, ConsentVerdict.Verified },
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
    ConsentVerification.Evaluate(view, strict).Should().Be(expected);
}

public class CardSetupHardeningTests
{
  [Fact]
  public async Task AConsentCreatedForAnotherSetupNeverActivatesThisOne()
  {
    var h = new CardHarness();
    var (setup, consent) = h.ReadyToComplete("u1");
    h.Gateway.Consents["cst_1"] = consent with { SetupRef = "ref_of_an_earlier_setup" };

    var e = CardHarness.Err(await h.Service.Complete("u1", setup.Id, "cst_1"));

    e.Code.Should().Be(CardCodes.SetupMismatch);
    h.Repo.Cards.Single().Status.Should().Be(SavedCardStatus.Pending);
  }

  [Fact]
  public async Task StrictModeRequiresTheSetupIdOnTheConsentInTheBrowserPathToo()
  {
    var h = new CardHarness();
    var (setup, consent) = h.ReadyToComplete("u1");
    h.Gateway.Consents["cst_1"] = consent with { SetupRef = null };

    var e = CardHarness.Err(await h.Service.Complete("u1", setup.Id, "cst_1"));

    e.Code.Should().Be(CardCodes.SetupMismatch);
    h.Repo.Cards.Single().Status.Should().Be(SavedCardStatus.Pending);
  }

  [Fact]
  public async Task ARejectedConsentOfAnotherSetupNeverFailsThisSetup()
  {
    var h = new CardHarness();
    var (setup, consent) = h.ReadyToComplete("u1");
    // a bad (3DS-failed) consent that belongs to an earlier setup
    h.Gateway.Consents["cst_1"] = consent with { ThreeDsResult = "FAILED", SetupRef = "ref_of_an_earlier_setup" };

    var e = CardHarness.Err(await h.Service.Complete("u1", setup.Id, "cst_1"));

    e.Code.Should().Be(CardCodes.SetupMismatch);
    h.Repo.Cards.Single().Status.Should().Be(SavedCardStatus.Pending, "it is not this setup's consent: it must not be able to fail it");
  }

  [Fact]
  public async Task TheWebhookActivatesExactlyTheSetupNamedByTheConsent()
  {
    var h = new CardHarness();
    var (setup, _) = h.ReadyToComplete("u1");

    await h.Service.HandleConsentEvent("cst_1");

    h.Repo.Cards.Single(x => x.Id == setup.Id).Status.Should().Be(SavedCardStatus.Active);
  }

  [Fact]
  public async Task TheWebhookOfAnotherSetupCannotDisplaceTheCurrentSetup()
  {
    var h = new CardHarness();
    var (setup, consent) = h.ReadyToComplete("u1");
    h.Gateway.Consents["cst_1"] = consent with { SetupRef = "ref_of_an_earlier_setup" };

    await h.Service.HandleConsentEvent("cst_1");

    h.Repo.Cards.Single(x => x.Id == setup.Id).Status.Should().Be(SavedCardStatus.Pending);
  }

  [Fact]
  public async Task TheConsentIdIsRememberedOnThePendingSetupAssoonAsTheBrowserNamesIt()
  {
    var h = new CardHarness();
    var (setup, consent) = h.ReadyToComplete("u1");
    h.Gateway.Consents["cst_1"] = consent with { Status = "PENDING_VERIFICATION" };

    await h.Service.Complete("u1", setup.Id, "cst_1");

    h.Repo.PendingConsents[setup.Id].Should().Be("cst_1", "an erasure now knows which consent to revoke");
  }

  [Fact]
  public async Task TheWebhookRemembersTheConsentOnTheSetupBeforeActivating()
  {
    var h = new CardHarness();
    var (setup, _) = h.ReadyToComplete("u1");
    await h.Service.HandleConsentEvent("cst_1");
    h.Repo.PendingConsents.Should().ContainKey(setup.Id);
  }

  [Fact]
  public async Task AVerifiedConsentWhoseSetupIsGoneIsRevokedNotJustAcknowledged()
  {
    var h = new CardHarness();
    var (setup, _) = h.ReadyToComplete("u1");
    // the setup was failed (e.g. by an erasure) before the verified webhook arrived
    h.Repo.Put(setup with { Status = SavedCardStatus.Failed });

    (await h.Service.HandleConsentEvent("cst_1")).IsSuccess().Should().BeTrue();

    h.Gateway.Disabled.Should().Contain("cst_1");
    h.Repo.Cards.Single().Status.Should().Be(SavedCardStatus.Failed);
  }

  [Fact]
  public async Task AWebhookForAWipedUsersConsentIsRevokedAndNeverActivates()
  {
    var h = new CardHarness();
    var (setup, _) = h.ReadyToComplete("u1");
    h.Repo.WipedUsers.Add("u1");

    (await h.Service.HandleConsentEvent("cst_1")).IsSuccess().Should().BeTrue();

    h.Gateway.Disabled.Should().Contain("cst_1");
    h.Repo.Cards.Single(x => x.Id == setup.Id).Status.Should().NotBe(SavedCardStatus.Active);
  }

  [Fact]
  public async Task TheBrowserCallForAWipedUserIsRefusedAndTheConsentRevoked()
  {
    var h = new CardHarness();
    var (setup, _) = h.ReadyToComplete("u1");
    h.Repo.WipedUsers.Add("u1");

    var r = await h.Service.Complete("u1", setup.Id, "cst_1");

    r.IsFailure().Should().BeTrue();
    h.Gateway.Disabled.Should().Contain("cst_1");
  }

  [Fact]
  public async Task AConsentOfAnUnknownCustomerIsLeftAlone()
  {
    var h = new CardHarness();
    var (_, consent) = h.ReadyToComplete("u1");
    h.Gateway.Consents["cst_1"] = consent with { CustomerId = "cus_someone_else_entirely" };

    await h.Service.HandleConsentEvent("cst_1");

    h.Gateway.Disabled.Should().BeEmpty();
  }

  [Fact]
  public async Task AnAlreadyActivatedConsentIsNeverRevokedByARedelivery()
  {
    var h = new CardHarness();
    var (setup, _) = h.ReadyToComplete("u1");
    await h.Service.HandleConsentEvent("cst_1");
    await h.Service.HandleConsentEvent("cst_1");

    h.Gateway.Disabled.Should().BeEmpty();
    h.Repo.Cards.Single(x => x.Id == setup.Id).Status.Should().Be(SavedCardStatus.Active);
  }

  [Fact]
  public async Task TheWebhookIgnoresAConsentWhoseSetupBelongsToAnotherUser()
  {
    var h = new CardHarness();
    var (mine, consent) = h.ReadyToComplete("u1");
    h.Repo.Customers["u2"] = "cus_u2";
    var theirs = h.Pending("u2");
    h.Gateway.Consents["cst_1"] = consent with { SetupRef = theirs.SetupRef };

    await h.Service.HandleConsentEvent("cst_1");

    h.Repo.Cards.Single(x => x.Id == theirs.Id).Status.Should().Be(SavedCardStatus.Pending);
    h.Repo.Cards.Single(x => x.Id == mine.Id).Status.Should().Be(SavedCardStatus.Pending);
  }

  [Fact]
  public async Task TheWebhookLeavesAConsentWithoutASetupIdToTheBrowserInStrictMode()
  {
    var h = new CardHarness();
    var (setup, consent) = h.ReadyToComplete("u1");
    h.Gateway.Consents["cst_1"] = consent with { SetupRef = null };

    await h.Service.HandleConsentEvent("cst_1");

    h.Repo.Cards.Single(x => x.Id == setup.Id).Status.Should().Be(SavedCardStatus.Pending);
  }

  [Fact]
  public async Task TheSandboxFallbackNeedsAtLeastACreationTimeNewerThanTheSetup()
  {
    var h = new CardHarness(s => s with { StrictConsentChecks = false });
    var (setup, consent) = h.ReadyToComplete("u1");
    // no setup id, no creation time: cannot be tied to the setup
    h.Gateway.Consents["cst_1"] = consent with { SetupRef = null, CreatedAt = null };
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
    var h = new CardHarness();
    var (setup, consent) = h.ReadyToComplete("u1");
    h.Gateway.Consents["cst_1"] = consent with { Status = "REQUIRES_CUSTOMER_ACTION" };

    await h.Service.HandleConsentEvent("cst_1");

    h.Repo.Cards.Single(x => x.Id == setup.Id).Status.Should().Be(SavedCardStatus.Pending);
  }

  [Fact]
  public async Task LooseModeAcceptsAVerifiedConsentWithoutTheExtraFields()
  {
    var h = new CardHarness(s => s with { StrictConsentChecks = false });
    var (setup, _) = h.ReadyToComplete("u1");
    h.Gateway.Verified("cus_u1", "cst_1", threeDs: null);

    var r = await h.Service.Complete("u1", setup.Id, "cst_1");

    r.SuccessOrDefault()!.Status.Should().Be(SavedCardStatus.Active);
  }

  [Fact]
  public async Task TheDailySetupLimitIsDecidedByTheAtomicRepositoryCall()
  {
    var h = new CardHarness(s => s with { MaxSetupsPerDay = 2 });
    h.Repo.Customers["u1"] = "cus_u1";

    (await h.Service.Setup("u1")).IsSuccess().Should().BeTrue();
    (await h.Service.Setup("u1")).IsSuccess().Should().BeTrue();
    var third = CardHarness.Err(await h.Service.Setup("u1"));

    third.Kind.Should().Be(CardFailureKind.TooManyRequests);
    h.Repo.Cards.Count(x => x.Status == SavedCardStatus.Pending).Should().Be(1);
  }

  [Fact]
  public async Task RemovingACardQueuesTheRevocationAndARepeatedDeleteRetriesIt()
  {
    var h = new CardHarness();
    h.Repo.Seed("u1", SavedCardStatus.Active, consent: "cst_x");
    h.Gateway.DisableFails = true;

    (await h.Service.Remove("u1")).IsSuccess().Should().BeTrue();
    h.Repo.Jobs.Should().ContainSingle(j => !j.Done && j.Attempts == 1, "the gateway was down: still queued");

    h.Gateway.DisableFails = false;
    var again = CardHarness.Err(await h.Service.Remove("u1"));

    again.Code.Should().Be(CardCodes.NoCard);
    h.Gateway.Disabled.Should().Contain("cst_x", "the repeated delete retried the revocation");
    h.Repo.Jobs.Should().ContainSingle(j => j.Done);
  }

  [Fact]
  public async Task ReplacingACardQueuesTheOldConsentRevocationOnce()
  {
    var h = new CardHarness();
    h.Repo.Seed("u1", SavedCardStatus.Active, consent: "cst_old");
    var (setup, _) = h.ReadyToComplete("u1", "cst_new");

    (await h.Service.Complete("u1", setup.Id, "cst_new")).IsSuccess().Should().BeTrue();

    h.Gateway.Disabled.Should().Equal("cst_old");
    h.Repo.Jobs.Should().ContainSingle(j => j.ConsentId == "cst_old" && j.Done);
  }

  [Fact]
  public async Task TheWorkerStyleDrainDeliversEverythingThatIsStillQueued()
  {
    var h = new CardHarness();
    h.Repo.Seed("u1", SavedCardStatus.Active, consent: "cst_a");
    h.Gateway.DisableFails = true;
    await h.Service.Remove("u1");
    h.Gateway.DisableFails = false;

    (await h.Service.DrainConsentDisables(10)).Should().Be(1);
    (await h.Service.DrainConsentDisables(10)).Should().Be(0);
  }
}
