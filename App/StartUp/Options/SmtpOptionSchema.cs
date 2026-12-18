using NJsonSchema;

namespace App.StartUp.Options;

// Makes the generated config schema conditional per Transport, mirroring SmtpTransportPolicy.Shape:
// both: FromEmail/FromName; Smtp (Transport absent or "Smtp"): Host/Port/Username/Password; Ses
// (Transport "Ses"): Region. NJsonSchema cannot derive this from the class, so it is applied after
// generation (Utils.RegisterOption caller) and pinned against schema.json by a unit test.
public static class SmtpOptionSchema
{
  public const string Definition = "SmtpOption";

  public static void Apply(JsonSchema dictionarySchema)
  {
    var option = dictionarySchema.Definitions[Definition];

    option.RequiredProperties.Clear();
    option.RequiredProperties.Add("FromEmail");
    option.RequiredProperties.Add("FromName");

    option.Properties["Transport"].Enumeration.Clear();
    option.Properties["Transport"].Enumeration.Add(SmtpTransports.Smtp);
    option.Properties["Transport"].Enumeration.Add(SmtpTransports.Ses);

    var smtp = Branch(SmtpTransports.Smtp);
    foreach (var required in new[] { "Host", "Port", "Username", "Password" })
      smtp.RequiredProperties.Add(required);
    foreach (var text in new[] { "Host", "Username", "Password" })
      smtp.Properties[text] = new JsonSchemaProperty { Type = JsonObjectType.String, MinLength = 1 };

    var ses = Branch(SmtpTransports.Ses);
    ses.RequiredProperties.Add("Transport");
    ses.RequiredProperties.Add("Region");
    ses.Properties["Region"] = new JsonSchemaProperty
    {
      Type = JsonObjectType.String,
      Pattern = SmtpTransportPolicy.RegionPattern,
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
