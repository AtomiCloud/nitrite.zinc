using System.Text.Json;
using App.Modules.Payments;
using App.StartUp.Options;
using Microsoft.Extensions.Configuration;

namespace UnitTest.PayNow;

// Payment:PayNow:* — everything defaults OFF, Enabled needs the Airwallex provider, and
// GET Payment/features reports the two PayNow booleans additively.
public class PayNowOptionTests
{
  private static string ConfigPath(params string[] parts) =>
    Path.Combine([AppContext.BaseDirectory, "..", "..", "..", "..", .. parts]);

  [Fact]
  public void Defaults_are_all_off_with_a_ten_minute_order_ttl()
  {
    var o = new PaymentOption().PayNow;

    o.Enabled.Should().BeFalse();
    o.BookingsEnabled.Should().BeFalse();
    o.AutoRefundEnabled.Should().BeFalse();
    o.OrderTtlMinutes.Should().Be(10);
  }

  [Theory]
  [InlineData("App/Config/settings.yaml")]
  [InlineData("infra/api_chart/app/settings.yaml")]
  [InlineData("infra/migration_chart/app/settings.yaml")]
  public void Shipped_settings_keep_paynow_off(string file)
  {
    var o = new ConfigurationBuilder()
      .AddYamlFile(ConfigPath(file.Split('/')), optional: false)
      .Build()
      .GetSection(PaymentOption.Key)
      .Get<PaymentOption>()!;

    o.PayNow.Enabled.Should().BeFalse();
    o.PayNow.BookingsEnabled.Should().BeFalse();
    o.PayNow.AutoRefundEnabled.Should().BeFalse();
    o.PayNow.OrderTtlMinutes.Should().Be(10);
  }

  [Fact]
  public void The_schema_knows_the_paynow_block()
  {
    using var schema = JsonDocument.Parse(File.ReadAllText(ConfigPath("App", "Config", "schema.json")));
    var payment = schema.RootElement.GetProperty("definitions").GetProperty("Payment");

    payment.GetProperty("properties").GetProperty("PayNow").GetProperty("$ref").GetString()
      .Should().Be("#/definitions/Payment/definitions/PayNowOption");
    var props = payment.GetProperty("definitions").GetProperty("PayNowOption").GetProperty("properties");
    props.EnumerateObject().Select(p => p.Name)
      .Should().BeEquivalentTo("Enabled", "BookingsEnabled", "AutoRefundEnabled", "OrderTtlMinutes");
  }

  public static TheoryData<bool, bool, bool> ProviderCases =>
    new()
    {
      { false, false, true },
      { true, false, false },
      { true, true, true },
      { false, true, true },
    };

  [Theory]
  [MemberData(nameof(ProviderCases))]
  public void PayNow_enabled_needs_the_airwallex_provider(bool paynow, bool airwallex, bool valid)
  {
    var o = new PaymentOption
    {
      PayNow = new PayNowOption { Enabled = paynow },
      Airwallex = new AirwallexOption { Enabled = airwallex },
    };

    PaymentOption.PayNowHasProvider(o).Should().Be(valid);
  }

  [Theory]
  [InlineData(0, false)]
  [InlineData(-5, false)]
  [InlineData(1, true)]
  [InlineData(10, true)]
  [InlineData(120, true)]
  [InlineData(121, false)]
  public void The_order_ttl_is_range_checked_at_startup(int minutes, bool valid)
  {
    var o = new PaymentOption { PayNow = new PayNowOption { OrderTtlMinutes = minutes } };

    PaymentOption.PayNowTtlInRange(o).Should().Be(valid);
    PaymentOption.PayNowTtlMessage.Should().Contain("Payment:PayNow:OrderTtlMinutes");
  }

  [Fact]
  public void The_validation_message_names_both_settings()
  {
    PaymentOption.PayNowNeedsAirwallexMessage.Should().Contain("Payment:PayNow:Enabled")
      .And.Contain("Payment:Airwallex:Enabled");
  }

  // ---- GET Payment/features ----

  [Theory]
  [InlineData(false, false, false, false)]
  [InlineData(false, true, false, false)] // bookings needs the profile feature too
  [InlineData(true, false, true, false)]
  [InlineData(true, true, true, true)]
  public void Features_report_paynow_and_paynow_bookings(bool enabled, bool bookings, bool expectEnabled, bool expectBookings)
  {
    var res = new PaymentOption { PayNow = new PayNowOption { Enabled = enabled, BookingsEnabled = bookings } }.ToRes();

    res.PayNowEnabled.Should().Be(expectEnabled);
    res.PayNowBookings.Should().Be(expectBookings);
  }

  [Fact]
  public void Features_wire_shape_is_additive_with_the_new_fields_last()
  {
    var res = new PaymentOption
    {
      Card = new CardOption { Enabled = true, BookingsEnabled = true },
      PayNow = new PayNowOption { Enabled = true, BookingsEnabled = true },
    }.ToRes();

    JsonSerializer.Serialize(res, new JsonSerializerOptions(JsonSerializerDefaults.Web)).Should().Be(
      "{\"cardEnabled\":true,\"walletTopUp\":false,\"walletWithdrawal\":false,\"walletPurchase\":false,"
        + "\"cardBookings\":true,\"payNowEnabled\":true,\"payNowBookings\":true,"
        + "\"multiTripSubmit\":false,\"maxLinesPerSubmit\":0}"
    );
  }

  [Fact]
  public void Features_the_old_card_fields_are_unchanged_by_paynow()
  {
    var res = new PaymentOption { PayNow = new PayNowOption { Enabled = true, BookingsEnabled = true } }.ToRes();

    res.CardEnabled.Should().BeFalse();
    res.CardBookings.Should().BeFalse();
  }

  [Fact]
  public void Feature_names_and_the_require_helper()
  {
    PaymentFeatures.PayNow.Should().Be("paynow");
    PaymentFeatures.PayNowBookings.Should().Be("paynow.bookings");

    PaymentFeatures.RequirePayNow(new PaymentOption()).IsSuccess().Should().BeFalse();
    PaymentFeatures.RequirePayNow(new PaymentOption { PayNow = new PayNowOption { Enabled = true } })
      .IsSuccess().Should().BeTrue();
  }
}
