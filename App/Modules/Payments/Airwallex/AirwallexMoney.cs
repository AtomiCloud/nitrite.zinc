using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace App.Modules.Payments.Airwallex;

// Every amount zinc sends to Airwallex goes on the wire with exactly two decimal places.
// Postgres numeric hands decimals back at the column scale (S$14 reads as 14.00000000) and
// System.Text.Json writes a decimal at its own scale, so without this a S$14 PayNow refund was sent as
// "transfer_amount": 14.00000000 and transfers/create refused it with 400 validation_failed
// (SnatcherSeal staging, 2026-12-19; the demo gateway accepts 0.01 and refuses 0.01000000).
// An amount with real sub-cent digits is never rounded (rounding would pay an amount the ledger never
// recorded) and never throws here (a throw inside the HTTP send would look like an unknown outcome): it is
// written as it is, so the gateway refuses it with a 4xx exactly as before. The payout and card-refund
// gateways refuse it earlier, before anything is sent. The same fix as BunnyBooker (nitroso.zinc PR 103).
public static class AirwallexMoney
{
  public static bool IsWireSafe(decimal amount) => amount > 0 && decimal.Round(amount, 2) == amount;

  public static string Format(decimal amount) =>
    decimal.Round(amount, 2) == amount
      ? amount.ToString("0.00", CultureInfo.InvariantCulture)
      : amount.ToString(CultureInfo.InvariantCulture);
}

public sealed class AirwallexMoneyJsonConverter : JsonConverter<decimal>
{
  public override decimal Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
    reader.TokenType == JsonTokenType.String
      ? decimal.Parse(reader.GetString()!, NumberStyles.Number, CultureInfo.InvariantCulture)
      : reader.GetDecimal();

  public override void Write(Utf8JsonWriter writer, decimal value, JsonSerializerOptions options) =>
    writer.WriteRawValue(AirwallexMoney.Format(value), skipInputValidation: false);
}

// the same for an optional amount (a partial capture); null stays null
public sealed class AirwallexNullableMoneyJsonConverter : JsonConverter<decimal?>
{
  public override bool HandleNull => true;

  public override decimal? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
    reader.TokenType switch
    {
      JsonTokenType.Null => null,
      JsonTokenType.String => decimal.Parse(reader.GetString()!, NumberStyles.Number, CultureInfo.InvariantCulture),
      _ => reader.GetDecimal(),
    };

  public override void Write(Utf8JsonWriter writer, decimal? value, JsonSerializerOptions options)
  {
    if (value is { } v)
      writer.WriteRawValue(AirwallexMoney.Format(v), skipInputValidation: false);
    else
      writer.WriteNullValue();
  }
}
