using NJsonSchema;

namespace App.StartUp.Options;

// Makes the generated config schema conditional per Transport, mirroring SmtpTransportPolicy.Shape:
// both: FromEmail/FromName; Smtp (Transport absent or "Smtp"): Host/Port/Username/Password; Ses
// (Transport "Ses"): Region. NJsonSchema cannot derive this from the class, so it is applied after
// generation (Utils.RegisterOption caller) and pinned against schema.json by a unit test.
public static class SmtpOptionSchema
{
  public const string Definition = "SmtpOption";

  // JSON Schema patterns are unanchored: this matches any string with a non-whitespace character
  public const string NonBlank = "\\S";

  public static void Apply(JsonSchema dictionarySchema)
  {
    var option = dictionarySchema.Definitions[Definition];

    option.RequiredProperties.Clear();
    option.RequiredProperties.Add("FromEmail");
    option.RequiredProperties.Add("FromName");

    // same rule as the runtime (IsNullOrWhiteSpace): at least one non-whitespace character
    option.Properties["FromName"].MinLength = null;
    option.Properties["FromName"].Pattern = NonBlank;

    option.Properties["Transport"].Enumeration.Clear();
    option.Properties["Transport"].Enumeration.Add(SmtpTransports.Smtp);
    option.Properties["Transport"].Enumeration.Add(SmtpTransports.Ses);

    var smtp = Branch(SmtpTransports.Smtp);
    // Ses-only key: the SMTP relay branch allows it only when unset/empty (SmtpTransportPolicy.Shape rejects it)
    smtp.Properties["FromEmailAddressIdentityArn"] = new JsonSchemaProperty
    {
      Type = JsonObjectType.String | JsonObjectType.Null,
      MaxLength = 0,
    };
    // Port is not required: an omitted Port binds the 587 default, as at runtime
    foreach (var required in new[] { "Host", "Username", "Password" })
      smtp.RequiredProperties.Add(required);
    foreach (var text in new[] { "Host", "Username", "Password" })
      smtp.Properties[text] = new JsonSchemaProperty { Type = JsonObjectType.String, Pattern = NonBlank };
    // the Port range only applies to the SMTP relay; the Ses transport ignores Port
    smtp.Properties["Port"] = new JsonSchemaProperty
    {
      Type = JsonObjectType.Integer,
      Format = "int32",
      Minimum = 1,
      Maximum = 65535,
    };

    var ses = Branch(SmtpTransports.Ses);
    ses.RequiredProperties.Add("Transport");
    ses.RequiredProperties.Add("Region");
    ses.Properties["Region"] = new JsonSchemaProperty
    {
      Type = JsonObjectType.String,
      Pattern = SmtpTransportPolicy.RegionPattern,
    };
    // optional delegated-sending identity ARN (empty = unset); the region-equals-Region rule is runtime-only
    ses.Properties["FromEmailAddressIdentityArn"] = new JsonSchemaProperty
    {
      Type = JsonObjectType.String | JsonObjectType.Null,
      Pattern = "^$|" + SmtpTransportPolicy.IdentityArnPattern,
    };

    option.OneOf.Clear();
    option.OneOf.Add(smtp);
    option.OneOf.Add(ses);
  }

  private static JsonSchema Branch(string transport)
  {
    var branch = new JsonSchema { Type = JsonObjectType.Object };
    var t = new JsonSchemaProperty { Type = JsonObjectType.String };
    t.Enumeration.Add(transport);
    branch.Properties["Transport"] = t;
    return branch;
  }
}
