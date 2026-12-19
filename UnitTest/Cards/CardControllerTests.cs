using System.Security.Claims;
using App.Error.V1;
using App.Modules.Cards.API.V1;
using App.StartUp.Options;
using App.StartUp.Services.Auth;
using CSharp_Result;
using Domain.Card;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace UnitTest.Cards;

// the HTTP edge of CARD-V1 section 2.3
public class CardControllerTests
{
  private sealed class NoAuth : IAuthHelper
  {
    public bool HasAll(ClaimsPrincipal? user, string field, params string[] scopes) => false;

    public bool HasAny(ClaimsPrincipal? user, string field, params string[] scopes) => false;

    public IEnumerable<string> FieldToScope(ClaimsPrincipal? user, string field) => [];

    public ILogger<IAuthHelper> Logger => NullLogger<IAuthHelper>.Instance;
  }

  private static (CardController ctl, CardHarness h, HttpContext http) Make(
    string? sub,
    bool enabled = true
  )
  {
    var h = new CardHarness();
    var ctl = new CardController(
      h.Service,
      Options.Create(new PaymentOption { Card = new CardOption { Enabled = enabled } }),
      new NoAuth(),
      new FakeChargeRepo(TimeProvider.System),
      new CardSettlement(new FakeChargeRepo(TimeProvider.System), new FakePayGateway(), null!, Microsoft.Extensions.Logging.Abstractions.NullLogger<CardSettlement>.Instance),
      null!
    );
    var http = new DefaultHttpContext();
    if (sub != null)
      http.User = new ClaimsPrincipal(
        new ClaimsIdentity([new Claim(ClaimTypes.Name, sub)], "test")
      );
    ctl.ControllerContext = new ControllerContext { HttpContext = http };
    return (ctl, h, http);
  }

  private static CardProblem Problem(HttpContext http) =>
    http.Items["DomainProblemContext"].Should().BeOfType<CardProblem>().Subject;

  private static int Status<T>(ActionResult<T> r) =>
    r.Result switch
    {
      StatusCodeResult s => s.StatusCode,
      ObjectResult o => o.StatusCode ?? 200,
      _ => 200,
    };

  // ---- flag ----

  [Fact]
  public async Task EveryEndpointIs404WhenCardIsDisabled()
  {
    // Arrange
    var (ctl, _, http) = Make("u1", enabled: false);
    var tokenReq = new ReactivateCardReq("t");

    // Act & Assert
    Status(await ctl.Get()).Should().Be(404);
    Status(await ctl.Setup()).Should().Be(404);
    Status(await ctl.Complete(Guid.NewGuid())).Should().Be(404);
    Status(await ctl.Reactivate(tokenReq)).Should().Be(404);
    Status(await ctl.Preview("t")).Should().Be(404);
    (await ctl.Remove()).Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(404);
    // Assert
    http.Items["DomainProblemContext"].Should().BeOfType<EntityNotFound>().Which.Detail.Should().Be("Feature disabled");
  }

  // ---- the user is always the signed-in one ----

  [Fact]
  public async Task GetReturnsTheCurrentCardOrNotFound()
  {
    // Arrange
    var (ctl, h, _) = Make("u1");
    // Act
    Status(await ctl.Get()).Should().Be(404);

    // Arrange
    h.Repo.Seed("u1", SavedCardStatus.Active, "cst_1", last4: "4242");
    // Act
    var r = await ctl.Get();
    // Assert
    var card = r.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<CardRes>().Subject;
    card.Last4.Should().Be("4242");
    card.Status.Should().Be("Active");
    card.CanReactivate.Should().BeTrue();
  }

  [Fact]
  public async Task OneUserNeverSeesAnotherUsersCard()
  {
    // Arrange
    var (ctl, h, _) = Make("u2");
    h.Repo.Seed("u1", SavedCardStatus.Active, "cst_1");
    // Act & Assert
    Status(await ctl.Get()).Should().Be(404);
  }

  [Fact]
  public async Task WithoutASessionTheSignedInEndpointsAre401()
  {
    // Arrange
    var (ctl, _, http) = Make(null);
    // Act
    Status(await ctl.Get()).Should().Be(401);
    Status(await ctl.Setup()).Should().Be(401);
    // Assert
    Problem(http).Code.Should().Be(CardCodes.TokenInvalid);
  }

  // ---- setup / complete / remove ----

  [Fact]
  public async Task SetupReturnsWhatTheBrowserElementNeeds()
  {
    // Arrange
    var (ctl, _, _) = Make("u1");
    // Act
    var res = (await ctl.Setup()).Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<CardSetupRes>().Subject;
    // Assert
    res.CustomerId.Should().Be("cus_u1");
    res.ClientSecret.Should().NotBeEmpty();
    res.Currency.Should().Be("SGD");
    res.SetupId.Should().NotBeEmpty();
  }

  [Fact]
  public async Task SixthSetupOfTheDayIs429()
  {
    // Arrange
    var (ctl, h, http) = Make("u1");
    // Act & Assert: five setups that each reached the card network
    for (var i = 0; i < 5; i++)
    {
      var ok = (await ctl.Setup()).Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<CardSetupRes>().Subject;
      h.Gateway.Attempt(h.Repo.Cards.Single(x => x.Id == ok.SetupId).IntentId!);
    }
    Status(await ctl.Setup()).Should().Be(429);
    // Assert: the problem and the Retry-After header say when to come back (24 h after the oldest attempt)
    var problem = Problem(http);
    problem.Code.Should().Be(CardCodes.SetupLimit);
    problem.RetryAfter.Should().Be(new DateTimeOffset(h.Repo.Cards.Min(x => x.CreatedAt).AddDays(1), TimeSpan.Zero));
    int.Parse(http.Response.Headers.RetryAfter.ToString()).Should().BeInRange(1, 24 * 3600);
  }

  [Fact]
  public async Task SetupsAbandonedBeforeAnyCardAttemptNeverReach429()
  {
    // Arrange
    var (ctl, _, _) = Make("u1");
    // Act & Assert: the hosted page opened and left, over and over
    for (var i = 0; i < 8; i++)
      Status(await ctl.Setup()).Should().Be(200);
  }

  [Fact]
  public async Task CompleteActivatesAndReturnsTheCard()
  {
    // Arrange
    var (ctl, h, _) = Make("u1");
    var (setup, _) = h.ReadyToComplete("u1");

    // Act
    h.Confirmed(setup.Id, "u1", "cst_1");
    var r = await ctl.Complete(setup.Id);

    // Assert
    r.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<CardRes>().Which.Status.Should().Be("Active");
  }

  [Fact]
  public async Task CompleteBeforeTheCustomerFinishedTheHostedPageIs409()
  {
    // Arrange: the amount-0 intent was created but not confirmed
    var (ctl, h, http) = Make("u1");
    var (setup, _) = h.ReadyToComplete("u1");
    h.Gateway.SetupIntents[setup.IntentId!] = new SetupIntentView { Id = setup.IntentId!, Status = "REQUIRES_PAYMENT_METHOD", Amount = 0m, CustomerId = "cus_u1", SetupRef = setup.SetupRef };
    // Act & Assert
    Status(await ctl.Complete(setup.Id)).Should().Be(409);
    Problem(http).Code.Should().Be(CardCodes.NotVerified);
  }

  [Fact]
  public async Task SetupAnswersWithTheIntentTheHostedPageNeeds()
  {
    // Arrange
    var (ctl, h, _) = Make("u1");
    h.Repo.Customers["u1"] = "cus_u1";
    // Act
    var r = (await ctl.Setup()).Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<CardSetupRes>().Subject;
    // Assert
    r.IntentId.Should().Be($"int_{r.SetupRef}");
    r.ClientSecret.Should().Be($"secret_int_{r.SetupRef}");
    r.CountryCode.Should().Be("SG");
    r.Currency.Should().Be("SGD");
    r.CustomerId.Should().Be("cus_u1");
  }

  [Fact]
  public async Task CompleteStillInThreeDsIs409()
  {
    // Arrange
    var (ctl, h, http) = Make("u1");
    var (setup, consent) = h.ReadyToComplete("u1");
    h.Gateway.Consents["cst_1"] = consent with { Status = "PENDING_VERIFICATION" };

    // Act
    h.Confirmed(setup.Id, "u1", "cst_1");
    Status(await ctl.Complete(setup.Id)).Should().Be(409);
    // Assert
    Problem(http).Code.Should().Be(CardCodes.NotVerified);
  }

  [Fact]
  public async Task CompleteForAnotherUsersSetupIs404()
  {
    // Arrange
    var (ctl, h, _) = Make("u2");
    var (setup, _) = h.ReadyToComplete("u1");
    // Act & Assert
    Status(await ctl.Complete(setup.Id)).Should().Be(404);
  }

  [Fact]
  public async Task GatewayOutageIs503()
  {
    // Arrange
    var (ctl, h, _) = Make("u1");
    h.Gateway.Down = true;
    // Act & Assert
    Status(await ctl.Setup()).Should().Be(503);
  }

  [Fact]
  public async Task RemoveIs204AndThen404()
  {
    // Arrange
    var (ctl, h, _) = Make("u1");
    h.Repo.Seed("u1", SavedCardStatus.Active, "cst_1");
    // Act
    (await ctl.Remove()).Should().BeOfType<NoContentResult>();
    // Assert
    (await ctl.Remove()).Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(404);
  }

  // ---- reactivate: logged in, or anonymous with the token (D3) ----

  [Fact]
  public async Task ReactivateWithTheEmailTokenNeedsNoLogin()
  {
    // Arrange
    var (ctl, h, _) = Make(null);
    var card = h.Repo.Seed("u1", SavedCardStatus.Invalid, "cst_1", invalidAt: new DateTime(2026, 12, 14, 3, 0, 0, DateTimeKind.Utc));
    var token = h.Service.CreateReactivationToken(card);

    // Act
    var r = await ctl.Reactivate(new ReactivateCardReq(token));

    // Assert
    r.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<CardRes>().Which.Status.Should().Be("Active");
  }

  [Fact]
  public async Task ReactivateWithoutTokenOrLoginIs401()
  {
    // Arrange
    var (ctl, _, _) = Make(null);
    // Act
    Status(await ctl.Reactivate(null)).Should().Be(401);
    // Assert
    Status(await ctl.Reactivate(new ReactivateCardReq(null))).Should().Be(401);
  }

  [Fact]
  public async Task ReactivateSignedInWithoutTokenUsesTheSessionUser()
  {
    // Arrange
    var (ctl, h, _) = Make("u1");
    h.Repo.Seed("u1", SavedCardStatus.Invalid, "cst_1", invalidAt: new DateTime(2026, 12, 14, 3, 0, 0, DateTimeKind.Utc));
    // Act & Assert
    Status(await ctl.Reactivate(new ReactivateCardReq(null))).Should().Be(200);
  }

  [Fact]
  public async Task SecondReactivationOfTheSameCardIs409()
  {
    // Arrange
    var (ctl, h, http) = Make("u1");
    h.Repo.Seed("u1", SavedCardStatus.Invalid, "cst_1", reactivations: 1, invalidAt: new DateTime(2026, 12, 14, 3, 0, 0, DateTimeKind.Utc));
    // Act
    Status(await ctl.Reactivate(null)).Should().Be(409);
    // Assert
    Problem(http).Code.Should().Be(CardCodes.ReactivationLimit);
  }

  [Fact]
  public async Task AReusedOrExpiredOrBadTokenIsRefused()
  {
    // Arrange
    var (ctl, h, http) = Make(null);
    var card = h.Repo.Seed("u1", SavedCardStatus.Invalid, "cst_1", invalidAt: new DateTime(2026, 12, 14, 3, 0, 0, DateTimeKind.Utc));
    var token = h.Service.CreateReactivationToken(card);

    // Act & Assert
    Status(await ctl.Reactivate(new ReactivateCardReq("junk"))).Should().Be(400);
    Status(await ctl.Reactivate(new ReactivateCardReq(token))).Should().Be(200);
    Status(await ctl.Reactivate(new ReactivateCardReq(token))).Should().Be(409);
    Problem(http).Code.Should().Be(CardCodes.TokenUsed);
    h.Clock.Advance(TimeSpan.FromDays(20));
    Status(await ctl.Reactivate(new ReactivateCardReq(token))).Should().Be(400);
    Problem(http).Code.Should().Be(CardCodes.TokenExpired);
  }

  // D3: the GET behind the email link only reads

  [Fact]
  public async Task PreviewShowsTheCardAndChangesNothing()
  {
    // Arrange
    var (ctl, h, _) = Make(null);
    var card = h.Repo.Seed("u1", SavedCardStatus.Invalid, "cst_1", invalidAt: new DateTime(2026, 12, 14, 3, 0, 0, DateTimeKind.Utc));
    var token = h.Service.CreateReactivationToken(card);

    // Act
    var r = await ctl.Preview(token);

    // Assert
    r.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<CardTokenPreviewRes>().Which.Last4.Should().Be("4242");
    h.Repo.Cards.Single().Status.Should().Be(SavedCardStatus.Invalid);
    h.Repo.Cards.Single().Reactivations.Should().Be(0);
  }

  [Fact]
  public async Task PreviewWithABadTokenIs400()
  {
    // Arrange
    var (ctl, _, _) = Make(null);
    // Act
    Status(await ctl.Preview("junk")).Should().Be(400);
    // Assert
    Status(await ctl.Preview(null)).Should().Be(400);
  }
}

public class CardOptionDefaultsTests
{
  [Fact]
  public void NewCardSettingsHaveSafeDefaults()
  {
    // Arrange
    var o = new CardOption();
    // Assert
    o.MaxSetupsPerDay.Should().Be(5);
    o.EmailTokenValidDays.Should().Be(14);
    o.EmailTokenKey.Should().BeEmpty();
    o.ReactivationsPerCard.Should().Be(1);
  }

  [Fact]
  public void SettingsYamlShipsTheNewKnobsAndLocalHasAKey()
  {
    // Arrange
    var b = new ConfigurationBuilder();
    foreach (var f in new[] { "settings.yaml", "settings.local.yaml" })
      b.AddYamlFile(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "App", "Config", f), optional: false);
    // Act
    var o = b.Build().GetSection(PaymentOption.Key).Get<PaymentOption>()!;
    // Assert
    o.Card.MaxSetupsPerDay.Should().Be(5);
    o.Card.EmailTokenValidDays.Should().Be(14);
    o.Card.EmailTokenKey.Length.Should().BeGreaterThanOrEqualTo(16);
  }
}
