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

  // Existing environments must keep working when this code ships: legacy wallet
  // paths ON and the (not yet built) card flow OFF unless configured.
  [Fact]
  public void Defaults_keep_legacy_wallet_paths_on_and_card_off()
  {
    var o = new PaymentOption();
    o.Card.Enabled.Should().BeFalse();
    o.Card.AuthTimeoutSeconds.Should().Be(10);
    o.Card.ReactivationsPerCard.Should().Be(1);
    o.Wallet.TopUpEnabled.Should().BeTrue();
    o.Wallet.WithdrawalEnabled.Should().BeTrue();
    o.Wallet.PurchaseEnabled.Should().BeTrue();
  }

  private static PaymentOption FromYaml(params string[] files)
  {
    var b = new ConfigurationBuilder();
    foreach (var f in files)
      b.AddYamlFile(
        Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "App", "Config", f),
        optional: false
      );
    return b.Build().GetSection(PaymentOption.Key).Get<PaymentOption>()!;
  }

  [Fact]
  public void Settings_yaml_ships_legacy_on_card_off()
  {
    var o = FromYaml("settings.yaml");
    o.Card.Enabled.Should().BeFalse();
    o.Card.AuthTimeoutSeconds.Should().Be(10);
    o.Card.ReactivationsPerCard.Should().Be(1);
    o.Wallet.TopUpEnabled.Should().BeTrue();
    o.Wallet.WithdrawalEnabled.Should().BeTrue();
    o.Wallet.PurchaseEnabled.Should().BeTrue();
  }

  [Fact]
  public void Local_settings_apply_the_card_v1_flags_explicitly()
  {
    var o = FromYaml("settings.yaml", "settings.local.yaml");
    o.Card.Enabled.Should().BeTrue();
    o.Wallet.TopUpEnabled.Should().BeFalse();
    o.Wallet.WithdrawalEnabled.Should().BeFalse();
    o.Wallet.PurchaseEnabled.Should().BeFalse();
  }

  [Fact]
  public void Local_webhook_key_satisfies_the_airwallex_validation()
  {
    var o = FromYaml("settings.yaml", "settings.local.yaml");
    var results = new List<System.ComponentModel.DataAnnotations.ValidationResult>();
    System
      .ComponentModel.DataAnnotations.Validator.TryValidateObject(
        o.Airwallex,
        new System.ComponentModel.DataAnnotations.ValidationContext(o.Airwallex),
        results,
        validateAllProperties: true
      )
      .Should()
      .BeTrue(string.Join("; ", results.Select(r => r.ErrorMessage)));
  }

  [Theory]
  [InlineData("x", false)]
  [InlineData("0123456789abcde", false)]
  [InlineData("0123456789abcdef", true)]
  [InlineData("a-realistic-airwallex-webhook-secret-of-some-length", true)]
  public void Webhook_key_must_be_at_least_16_characters(string key, bool ok)
  {
    var o = new AirwallexOption
    {
      BaseAddress = "https://api.airwallex.com",
      ClientId = "c",
      ApiKey = "k",
      WebhookKey = key,
    };
    System
      .ComponentModel.DataAnnotations.Validator.TryValidateObject(
        o,
        new System.ComponentModel.DataAnnotations.ValidationContext(o),
        [],
        validateAllProperties: true
      )
      .Should()
      .Be(ok);
  }

  [Fact]
  public void Schema_json_requires_a_16_char_webhook_key()
  {
    var schema = System.Text.Json.JsonDocument.Parse(
      File.ReadAllText(
        Path.Combine(
          AppContext.BaseDirectory,
          "..",
          "..",
          "..",
          "..",
          "App",
          "Config",
          "schema.json"
        )
      )
    );
    var key = schema
      .RootElement.GetProperty("definitions")
      .GetProperty("Payment")
      .GetProperty("definitions")
      .GetProperty("AirwallexOption")
      .GetProperty("properties")
      .GetProperty("WebhookKey");
    key.GetProperty("minLength").GetInt32().Should().Be(16);
    key.TryGetProperty("maxLength", out _).Should().BeFalse();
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
    new PaymentOption().ToRes().Should().Be(new PaymentFeaturesRes(false, true, true, true));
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

  // ---- priority upgrade (a wallet debit) ----

  public class ServiceRecorder : System.Reflection.DispatchProxy
  {
    public bool? AllowWalletDebit;
    public int Calls;

    protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? args)
    {
      if (m!.Name != "Prioritize")
        throw new NotImplementedException(m.Name);
      Calls++;
      AllowWalletDebit = (bool)args![3]!;
      return Task.FromResult(
        (CSharp_Result.Result<Domain.Booking.BookingPrincipal?>)
          (Exception)new Domain.Exceptions.NotFoundException(typeof(object), "x")
      );
    }
  }

  private static (BookingController ctl, ServiceRecorder rec) PrioritizeCtl(
    PaymentOption o,
    bool admin
  )
  {
    var svc = System.Reflection.DispatchProxy.Create<
      Domain.Booking.IBookingService,
      ServiceRecorder
    >();
    var rec = (ServiceRecorder)(object)svc;
    var ctl = WithContext(
      new BookingController(
        svc,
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
        Options.Create(o),
        new StubAuth(admin)
      ),
      "u1"
    );
    return (ctl, rec);
  }

  [Theory]
  [InlineData(false, false, false)]
  [InlineData(false, true, true)]
  [InlineData(true, false, true)]
  [InlineData(true, true, true)]
  public async Task Prioritize_only_allows_the_wallet_debit_for_admins_or_when_the_wallet_is_on(
    bool admin,
    bool walletPurchase,
    bool expectAllowed
  )
  {
    var (ctl, rec) = PrioritizeCtl(Opt(purchase: walletPurchase), admin);
    await ctl.Prioritize(Guid.NewGuid(), "u1");
    rec.Calls.Should().Be(1);
    rec.AllowWalletDebit.Should().Be(expectAllowed);
  }
}
