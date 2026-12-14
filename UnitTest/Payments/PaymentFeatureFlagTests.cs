using System.Security.Claims;
using App.Error.V1;
using App.Modules.Bookings.API.V1;
using App.Modules.Payments;
using App.Modules.Payments.API.V1;
using App.Modules.Withdrawals.API.V1;
using App.StartUp.Options;
using App.StartUp.Registry;
using App.StartUp.Services.Auth;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace UnitTest.Payments;

// CARD-V1 section 2.2: wallet top-up, withdrawal and wallet purchase sit behind
// flags that default to off; an off flag is a 404 "Feature disabled" even for a
// direct API call. Card stays on by default.
public class PaymentFeatureFlagTests
{
  private sealed class StubAuth(bool admin) : IAuthHelper
  {
    public bool HasAll(ClaimsPrincipal? user, string field, params string[] scopes) => admin;

    public bool HasAny(ClaimsPrincipal? user, string field, params string[] scopes) => admin;

    public IEnumerable<string> FieldToScope(ClaimsPrincipal? user, string field) =>
      admin ? [AuthRoles.Admin] : [];

    public ILogger<IAuthHelper> Logger => NullLogger<IAuthHelper>.Instance;
  }

  private static PaymentOption Opt(
    bool topUp = false,
    bool withdrawal = false,
    bool purchase = false,
    bool card = true
  ) =>
    new()
    {
      Card = new CardOption { Enabled = card },
      Wallet = new WalletOption
      {
        TopUpEnabled = topUp,
        WithdrawalEnabled = withdrawal,
        PurchaseEnabled = purchase,
      },
    };

  private static T WithContext<T>(T c, string sub)
    where T : ControllerBase
  {
    var http = new DefaultHttpContext
    {
      User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, sub)], "test")),
    };
    c.ControllerContext = new ControllerContext { HttpContext = http };
    return c;
  }

  private static void AssertFeatureDisabled(ActionResult? result, HttpContext http, string feature)
  {
    result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(404);
    var problem = http.Items["DomainProblemContext"].Should().BeOfType<EntityNotFound>().Subject;
    problem.Detail.Should().Be("Feature disabled");
    problem.RequestIdentifier.Should().Be(feature);
  }

  // ---- defaults ----

  [Fact]
  public void Defaults_are_card_on_wallet_off()
  {
    var o = new PaymentOption();
    o.Card.Enabled.Should().BeTrue();
    o.Card.AuthTimeoutSeconds.Should().Be(10);
    o.Card.ReactivationsPerCard.Should().Be(1);
    o.Wallet.TopUpEnabled.Should().BeFalse();
    o.Wallet.WithdrawalEnabled.Should().BeFalse();
    o.Wallet.PurchaseEnabled.Should().BeFalse();
  }

  [Fact]
  public void Settings_yaml_ships_the_same_defaults()
  {
    var cfg = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
      .AddYamlFile(
        Path.Combine(
          AppContext.BaseDirectory,
          "..",
          "..",
          "..",
          "..",
          "App",
          "Config",
          "settings.yaml"
        ),
        optional: false
      )
      .Build();
    var o = cfg.GetSection(PaymentOption.Key).Get<PaymentOption>()!;
    o.Card.Enabled.Should().BeTrue();
    o.Card.AuthTimeoutSeconds.Should().Be(10);
    o.Card.ReactivationsPerCard.Should().Be(1);
    o.Wallet.TopUpEnabled.Should().BeFalse();
    o.Wallet.WithdrawalEnabled.Should().BeFalse();
    o.Wallet.PurchaseEnabled.Should().BeFalse();
  }

  // ---- helper ----

  [Theory]
  [InlineData(true, true)]
  [InlineData(false, false)]
  public void Require_passes_only_when_enabled(bool enabled, bool ok)
  {
    PaymentFeatures.Require(enabled, "x").IsSuccess().Should().Be(ok);
  }

  [Fact]
  public void Require_failure_is_an_entity_not_found_feature_disabled()
  {
    var ex = PaymentFeatures.Require(false, PaymentFeatures.TopUp).FailureOrDefault();
    var d = ex.Should().BeOfType<App.Error.DomainProblemException>().Subject;
    d.Problem.Should().BeOfType<EntityNotFound>().Which.Detail.Should().Be("Feature disabled");
  }

  [Theory]
  [InlineData(false, false, false)]
  [InlineData(false, true, true)]
  [InlineData(true, false, true)]
  [InlineData(true, true, true)]
  public void Wallet_purchase_needs_the_flag_unless_admin(bool admin, bool flag, bool ok)
  {
    PaymentFeatures.RequireWalletPurchase(Opt(purchase: flag), admin).IsSuccess().Should().Be(ok);
  }

  [Fact]
  public void Each_wallet_flag_gates_only_its_own_feature()
  {
    PaymentFeatures.RequireTopUp(Opt(topUp: true)).IsSuccess().Should().BeTrue();
    PaymentFeatures.RequireWithdrawal(Opt(topUp: true)).IsSuccess().Should().BeFalse();
    PaymentFeatures.RequireWithdrawal(Opt(withdrawal: true)).IsSuccess().Should().BeTrue();
    PaymentFeatures.RequireTopUp(Opt(withdrawal: true)).IsSuccess().Should().BeFalse();
  }

  [Fact]
  public void Features_response_maps_every_flag()
  {
    Opt(topUp: true, withdrawal: false, purchase: true, card: false)
      .ToRes()
      .Should()
      .Be(new PaymentFeaturesRes(false, true, false, true));
    new PaymentOption().ToRes().Should().Be(new PaymentFeaturesRes(true, false, false, false));
  }

  [Fact]
  public void Features_json_uses_the_contract_field_names()
  {
    var json = System.Text.Json.JsonSerializer.Serialize(
      new PaymentFeaturesRes(true, false, false, false),
      new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
    );
    json.Should()
      .Be(
        "{\"cardEnabled\":true,\"walletTopUp\":false,\"walletWithdrawal\":false,\"walletPurchase\":false}"
      );
  }

  // ---- controllers ----

  private static PaymentController PaymentCtl(PaymentOption o) =>
    WithContext(
      new PaymentController(
        null!,
        null!,
        null!,
        null!,
        null!,
        Options.Create(o),
        new StubAuth(false)
      ),
      "u1"
    );

  [Fact]
  public void Features_endpoint_returns_the_flags()
  {
    var res = PaymentCtl(Opt(card: true, topUp: true)).Features();
    res.Result.Should()
      .BeOfType<OkObjectResult>()
      .Which.Value.Should()
      .Be(new PaymentFeaturesRes(true, true, false, false));
  }

  [Fact]
  public void Features_endpoint_is_anonymous()
  {
    var m = typeof(PaymentController).GetMethod(nameof(PaymentController.Features))!;
    m.GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true)
      .Should()
      .BeEmpty();
    m.GetCustomAttributes(typeof(HttpGetAttribute), true)
      .Cast<HttpGetAttribute>()
      .Single()
      .Template.Should()
      .Be("features");
  }

  [Fact]
  public async Task Top_up_is_404_when_disabled_even_for_a_direct_call()
  {
    var ctl = PaymentCtl(Opt(topUp: false));
    var res = await ctl.CreatePayment(Guid.NewGuid(), "u1", new CreatePaymentReq(10m, "SGD"));
    AssertFeatureDisabled(res.Result as ActionResult, ctl.HttpContext, PaymentFeatures.TopUp);
  }

  [Fact]
  public async Task Withdrawal_create_is_404_when_disabled()
  {
    var ctl = WithContext(
      new WithdrawalController(
        null!,
        null!,
        null!,
        null!,
        null!,
        null!,
        null!,
        null!,
        null!,
        null!,
        null!,
        Options.Create(Opt(withdrawal: false)),
        new StubAuth(false)
      ),
      "u1"
    );
    var res = await ctl.Create("u1", null!);
    AssertFeatureDisabled(res.Result as ActionResult, ctl.HttpContext, PaymentFeatures.Withdrawal);
  }

  [Fact]
  public async Task Wallet_purchase_by_a_non_admin_is_404_when_disabled()
  {
    var ctl = WithContext(
      new BookingController(
        null!,
        null!,
        null!,
        null!,
        null!,
        null!,
        null!,
        null!,
        null!,
        null!,
        null!,
        null!,
        null!,
        null!,
        null!,
        null!,
        null!,
        null!,
        null!,
        null!,
        null!,
        null!,
        Options.Create(Opt(purchase: false)),
        new StubAuth(false)
      ),
      "u1"
    );
    var res = await ctl.Purchase("u1", null!);
    AssertFeatureDisabled(res.Result as ActionResult, ctl.HttpContext, PaymentFeatures.Purchase);
  }
}
