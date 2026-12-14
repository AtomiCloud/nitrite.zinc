using System.Text.Json;

namespace App.Modules.Payments.Airwallex;

// Parses a webhook body that is ALREADY signature-verified. Never throws: a
// valid, signed delivery of a shape we do not model must still reach the router
// (and be acknowledged), not fail binding and be retried for days.
public static class AirwallexEventParser
{
  public static AirwallexEvent? Parse(string rawBody)
  {
    try
    {
      var typed = JsonSerializer.Deserialize<AirwallexEvent>(rawBody);
      if (typed != null)
        return typed;
    }
    catch (JsonException) { }

    // the typed model rejected the shape (e.g. an amount sent as a string):
    // fall back to the minimal envelope the router needs
    try
    {
      using var doc = JsonDocument.Parse(rawBody);
      var root = doc.RootElement;
      if (root.ValueKind != JsonValueKind.Object)
        return null;
      var obj =
        root.TryGetProperty("data", out var d)
        && d.ValueKind == JsonValueKind.Object
        && d.TryGetProperty("object", out var o)
        && o.ValueKind == JsonValueKind.Object
          ? o
          : default;
      return new AirwallexEvent
      {
        Id = Str(root, "id"),
        Name = Str(root, "name"),
        Data = new AirwallexEventData
        {
          Object = new AirwallexEventDataObject
          {
            Id = Str(obj, "id"),
            RequestId = Str(obj, "request_id"),
            MerchantOrderId = Str(obj, "merchant_order_id"),
            PaymentIntentId = Str(obj, "payment_intent_id"),
            Status = Str(obj, "status"),
          },
        },
      };
    }
    catch (JsonException)
    {
      return null;
    }
  }

  private static string Str(JsonElement e, string name) =>
    e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
      ? v.ValueKind switch
      {
        JsonValueKind.String => v.GetString() ?? "",
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => v.GetRawText(),
        _ => "",
      }
      : "";
}
