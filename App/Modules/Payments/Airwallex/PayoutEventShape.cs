using System.Text;
using System.Text.Json;

namespace App.Modules.Payments.Airwallex;

// What a payout.transfer.* webhook body tells us, read WITHOUT trusting a fixed layout (the real layout was not
// documented when this was written): the key names only (never values, so it is safe to log) and any transfer id /
// request id found under data.object, data or the root. Money state is never taken from the body: the ids are only
// used to know WHICH payout to look up at the gateway.
public record PayoutEventShape(string Layout, string? TransferId, string? RequestId)
{
  private const int MaxDepth = 5;
  private const int MaxLayout = 1500;

  public static PayoutEventShape Read(string? rawBody)
  {
    if (string.IsNullOrWhiteSpace(rawBody))
      return new PayoutEventShape("(empty)", null, null);
    try
    {
      using var doc = JsonDocument.Parse(rawBody);
      var root = doc.RootElement;
      var sb = new StringBuilder();
      Keys(root, sb, 0);
      var layout = sb.Length > MaxLayout ? sb.ToString(0, MaxLayout) + "..." : sb.ToString();

      string? transferId = null;
      string? requestId = null;
      foreach (var scope in Scopes(root))
      {
        transferId ??= Str(scope, "id") ?? Str(scope, "transfer_id");
        requestId ??= Str(scope, "request_id");
      }
      // the root: only request_id / transfer_id, read by name (the root id is the EVENT id, never a transfer id)
      if (root.ValueKind == JsonValueKind.Object)
      {
        transferId ??= Str(root, "transfer_id");
        requestId ??= Str(root, "request_id");
      }
      return new PayoutEventShape(layout, transferId, requestId);
    }
    catch (JsonException)
    {
      return new PayoutEventShape("(not json)", null, null);
    }
  }

  // data.object first (the documented envelope), then data, then the root itself (the root id is the EVENT id, so
  // only request_id / transfer_id are read there)
  private static IEnumerable<JsonElement> Scopes(JsonElement root)
  {
    if (root.ValueKind != JsonValueKind.Object)
      yield break;
    if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
    {
      if (data.TryGetProperty("object", out var obj) && obj.ValueKind == JsonValueKind.Object)
        yield return obj;
      yield return data;
    }
  }

  private static string? Str(JsonElement e, string name) =>
    e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())
      ? v.GetString()
      : null;

  // "id,name,data{id,request_id,beneficiary{bank_details{...}}}": names only, bounded depth
  private static void Keys(JsonElement e, StringBuilder sb, int depth)
  {
    if (e.ValueKind == JsonValueKind.Array)
    {
      sb.Append("[]");
      if (e.GetArrayLength() > 0 && depth < MaxDepth)
        Keys(e[0], sb, depth + 1);
      return;
    }
    if (e.ValueKind != JsonValueKind.Object)
      return;
    var first = true;
    foreach (var p in e.EnumerateObject())
    {
      if (!first)
        sb.Append(',');
      first = false;
      sb.Append(p.Name);
      if (depth < MaxDepth && p.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
      {
        sb.Append('{');
        Keys(p.Value, sb, depth + 1);
        sb.Append('}');
      }
    }
  }
}
