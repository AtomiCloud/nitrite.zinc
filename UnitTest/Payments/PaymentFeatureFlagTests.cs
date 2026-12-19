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
    bool card = true,
    bool? cardBookings = null
  ) =>
    new()
    {
      // card bookings follow the card flag unless a test says otherwise
      Card = new CardOption { Enabled = card, BookingsEnabled = cardBookings ?? card },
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

  // SnatcherSeal is card-only: every wallet path is OFF unless an environment turns it on
  // explicitly, and the card flow stays off until configured.
  [Fact]
  public void Defaults_are_wallet_off_and_card_off()
  {
    var o = new PaymentOption();
    o.Card.Enabled.Should().BeFalse();
    o.Card.AuthTimeoutSeconds.Should().Be(10);
    o.Card.ReactivationsPerCard.Should().Be(1);
    o.Wallet.TopUpEnabled.Should().BeFalse();
    o.Wallet.WithdrawalEnabled.Should().BeFalse();
    o.Wallet.PurchaseEnabled.Should().BeFalse();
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
  public void Settings_yaml_ships_wallet_off_card_off()
  {
    var o = FromYaml("settings.yaml");
    o.Card.Enabled.Should().BeFalse();
    o.Card.AuthTimeoutSeconds.Should().Be(10);
    o.Card.ReactivationsPerCard.Should().Be(1);
    o.Wallet.TopUpEnabled.Should().BeFalse();
    o.Wallet.WithdrawalEnabled.Should().BeFalse();
    o.Wallet.PurchaseEnabled.Should().BeFalse();
  }

  // every landscape layered over the base keeps the wallet off (none may switch it back on)
  [Theory]
  [InlineData("lapras")]
  [InlineData("pichu")]
  [InlineData("pikachu")]
  [InlineData("raichu")]
  [InlineData("tauros")]
  [InlineData("local")]
  public void Every_landscape_keeps_the_wallet_off(string landscape)
  {
    var o = FromYaml("settings.yaml", $"settings.{landscape}.yaml");
    o.Wallet.TopUpEnabled.Should().BeFalse();
    o.Wallet.WithdrawalEnabled.Should().BeFalse();
    o.Wallet.PurchaseEnabled.Should().BeFalse();
  }

  // the chart copies must carry the same defaults (drift would ship the old wallet-on settings)
  [Theory]
  [InlineData("api_chart")]
  [InlineData("migration_chart")]
  public void Chart_settings_copies_carry_the_wallet_off_defaults(string chart)
  {
    var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "infra", chart, "app", "settings.yaml");
    var o = new ConfigurationBuilder().AddYamlFile(path, optional: false).Build()
      .GetSection(PaymentOption.Key).Get<PaymentOption>()!;
    o.Wallet.TopUpEnabled.Should().BeFalse();
    o.Wallet.WithdrawalEnabled.Should().BeFalse();
    o.Wallet.PurchaseEnabled.Should().BeFalse();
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
      Enabled = true,
      BaseAddress = "https://api.airwallex.com",
      ClientId = "c",
      ApiKey = "k",
      WebhookKey = key,
    };
    o.Validate(new System.ComponentModel.DataAnnotations.ValidationContext(o))
      .Should()
      .HaveCount(ok ? 0 : 1);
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
    new PaymentOption().ToRes().Should().Be(new PaymentFeaturesRes(false, false, false, false));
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
        "{\"cardEnabled\":true,\"walletTopUp\":false,\"walletWithdrawal\":false,\"walletPurchase\":false,\"cardBookings\":false,\"payNowEnabled\":false,\"payNowBookings\":false,\"multiTripSubmit\":false,\"maxLinesPerSubmit\":0}"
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
  public async Task Features_endpoint_returns_the_flags()
  {
    var res = await PaymentCtl(Opt(card: true, topUp: true)).Features();
    res.Result.Should()
      .BeOfType<OkObjectResult>()
      .Which.Value.Should()
      .Be(new PaymentFeaturesRes(true, true, false, false, true));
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
        null!,
        Options.Create(Opt(purchase: false)),
        new StubAuth(false)
      ),
      "u1"
    );
    var res = await ctl.Purchase("u1", null!, null!, null!);
    AssertFeatureDisabled(res.Result as ActionResult, ctl.HttpContext, PaymentFeatures.Purchase);
  }

  // ---- CARD-V1 WP5: purchase with paymentMethod = card ----

  private static BookingController BookingCtl(PaymentOption o) =>
    WithContext(
      new BookingController(
        null!, null!, new CreateBookingReqValidator(), null!, null!, null!, null!, null!, null!, null!, null!,
        null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!,
        null!,
        Options.Create(o),
        new StubAuth(false)
      ),
      "u1"
    );

  private static CreateBookingReq CardReq() =>
    new(
      "03-01-2027",
      "08:00:00",
      "WToJ",
      new BookingPassengerReq("Test User", "M", "01-01-2040", "A1234567"),
      null,
      "card"
    );

  [Fact]
  public async Task Card_purchase_is_404_when_card_BOOKINGS_are_not_rolled_out_even_if_cards_can_be_saved()
  {
    var ctl = BookingCtl(Opt(card: true, cardBookings: false));
    var res = await ctl.Purchase("u1", CardReq(), new UnitTest.Cards.SpyCardService(), null!);
    AssertFeatureDisabled(res.Result as ActionResult, ctl.HttpContext, PaymentFeatures.CardBookings);
  }

  [Fact]
  public async Task An_unknown_payment_method_is_a_400_never_the_wallet_path()
  {
    var ctl = BookingCtl(Opt(card: true, purchase: true));
    var req = CardReq() with { PaymentMethod = "bitcoin" };
    var res = await ctl.Purchase("u1", req, new UnitTest.Cards.SpyCardService(), null!);
    (res.Result as StatusCodeResult)!.StatusCode.Should().Be(400);
  }

  [Fact]
  public void Features_report_card_bookings_only_when_both_flags_are_on()
  {
    new PaymentOption { Card = new CardOption { Enabled = true } }.ToRes().CardBookings.Should().BeFalse();
    new PaymentOption { Card = new CardOption { Enabled = true, BookingsEnabled = true } }
      .ToRes()
      .CardBookings.Should()
      .BeTrue();
  }

  // the cart (several trips, one card payment) is shown only when zinc would accept it: the multi-trip flag AND
  // card bookings, the same rule as the quote-lines/submit-lines gate
  [Theory]
  [InlineData(false, true, true, false, 0)]
  [InlineData(true, false, true, false, 0)]
  [InlineData(true, true, false, false, 0)]
  [InlineData(true, true, true, true, 10)]
  public void Features_report_multi_trip_only_when_the_gate_would_pass(
    bool multiTrip, bool card, bool cardBookings, bool expected, int max
  )
  {
    var res = Opt(card: card, cardBookings: cardBookings)
      .ToRes(new BookingOption { MultiTripSubmitEnabled = multiTrip });
    res.MultiTripSubmit.Should().Be(expected);
    res.MaxLinesPerSubmit.Should().Be(max);
  }

  [Fact]
  public void Features_multi_trip_limit_follows_the_setting_and_never_exceeds_ten()
  {
    Opt(card: true)
      .ToRes(new BookingOption { MultiTripSubmitEnabled = true, MaxLinesPerSubmit = 4 })
      .MaxLinesPerSubmit.Should().Be(4);
    Opt(card: true)
      .ToRes(new BookingOption { MultiTripSubmitEnabled = true, MaxLinesPerSubmit = 99 })
      .MaxLinesPerSubmit.Should().Be(10);
    Opt(card: true).ToRes((BookingOption?)null).MultiTripSubmit.Should().BeFalse();
  }

  [Fact]
  public async Task Features_endpoint_reports_multi_trip_from_the_booking_options()
  {
    var res = await PaymentCtl(Opt(card: true))
      .Features(Options.Create(new BookingOption { MultiTripSubmitEnabled = true, MaxLinesPerSubmit = 6 }));
    res.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<PaymentFeaturesRes>()
      .Which.Should().Match<PaymentFeaturesRes>(r => r.MultiTripSubmit && r.MaxLinesPerSubmit == 6);
  }

  private sealed class SlotGate(bool enabled) : App.Modules.Bookings.IMultiSlotGate
  {
    public Task<Domain.Booking.SlotAdmission> Current() => Task.FromResult(enabled
      ? new Domain.Booking.SlotAdmission(true, true, 3)
      : Domain.Booking.SlotAdmission.Off);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task Features_endpoint_preserves_the_cart_gate_while_adding_the_slot_gate(bool slots)
  {
    var response = await PaymentCtl(Opt(card: true)).Features(
      Options.Create(new BookingOption { MultiTripSubmitEnabled = true, MaxLinesPerSubmit = 6 }),
      new SlotGate(slots));
    var result = response.Result.Should().BeOfType<OkObjectResult>().Which.Value
      .Should().BeOfType<PaymentFeaturesRes>().Subject;
    result.MultiTripSubmit.Should().BeTrue();
    result.MaxLinesPerSubmit.Should().Be(6);
    result.MultiSlot.Should().Be(slots ? true : null);
    result.PartyTogether.Should().Be(slots ? true : null);
    result.MaxSlotsPerLine.Should().Be(slots ? 3 : null);
  }

  [Fact]
  public async Task Card_purchase_is_404_when_the_card_flag_is_off()
  {
    var ctl = BookingCtl(Opt(card: false, purchase: true));
    var res = await ctl.Purchase("u1", CardReq(), new UnitTest.Cards.SpyCardService(), null!);
    AssertFeatureDisabled(res.Result as ActionResult, ctl.HttpContext, PaymentFeatures.Card);
  }

  [Fact]
  public async Task Card_purchase_ignores_the_wallet_purchase_flag_and_needs_an_active_card()
  {
    // wallet purchase is OFF for non-admins, card is ON: the wallet flag must not 404 a card booking
    var ctl = BookingCtl(Opt(card: true, purchase: false));
    var cards = new UnitTest.Cards.SpyCardService { Current = null };

    var res = await ctl.Purchase("u1", CardReq(), cards, null!);

    (res.Result as StatusCodeResult)!.StatusCode.Should().Be(422);
    ctl.HttpContext.Items["DomainProblemContext"].Should().BeOfType<CardProblem>().Which.Code.Should().Be("card_required");
  }

  [Fact]
  public async Task A_purchase_without_an_idempotency_key_never_touches_the_idempotency_service()
  {
    var ctl = BookingCtl(Opt(card: true));
    var cards = new UnitTest.Cards.SpyCardService { Current = null };
    var rig = new UnitTest.Bookings.BookingSubmitTests.Rig();

    var res = await ctl.Purchase("u1", CardReq(), cards, rig.Service);

    (res.Result as StatusCodeResult)!.StatusCode.Should().Be(422);
    rig.SubmissionStub.Calls.Should().BeEmpty();
  }

  [Fact]
  public async Task Card_purchase_with_a_declined_card_is_422_until_the_card_is_fixed()
  {
    var ctl = BookingCtl(Opt(card: true));
    var now = DateTime.UtcNow;
    var cards = new UnitTest.Cards.SpyCardService
    {
      Current = new Domain.Card.SavedCard
      {
        Id = Guid.NewGuid(),
        UserId = "u1",
        Status = Domain.Card.SavedCardStatus.Invalid,
        CreatedAt = now,
        UpdatedAt = now,
      },
    };

    var res = await ctl.Purchase("u1", CardReq(), cards, null!);

    (res.Result as StatusCodeResult)!.StatusCode.Should().Be(422);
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
