using App.StartUp.Options;
using App.StartUp.Smtp;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;
using NJsonSchema;
using Xunit;

namespace UnitTest.Common;

// Delegated SES sending: optional Smtp:<mailbox>:FromEmailAddressIdentityArn, sent as the SESv2
// FromEmailAddressIdentityArn. Unset/empty = today's request exactly.
public class SesIdentityArnTests
{
  // a documentation-style placeholder account, never a real one
  private const string Arn = "arn:aws:ses:ap-southeast-1:123456789012:identity/noreply@sender.example.test";

  private static SmtpOption Ses(string? arn = null, string? region = "ap-southeast-1") =>
    new()
    {
      Transport = "Ses",
      Region = region,
      FromEmailAddressIdentityArn = arn,
      FromEmail = "noreply@sender.example.test",
      FromName = "Test Sender",
    };

  private static Amazon.SimpleEmailV2.Model.SendEmailRequest Build(SmtpOption o) =>
    new SesEmailClient(o, "TRANSACTIONAL", NullLogger<SesEmailClient>.Instance, (_, _) => Task.CompletedTask).Build(
      new SmtpEmailMessage { To = "rider@example.test", Subject = "s", Body = "b" }
    );

  [Fact]
  public void Unset_or_empty_is_the_request_we_always_sent()
  {
    new SmtpOption().FromEmailAddressIdentityArn.Should().BeNull();
    foreach (var unset in new string?[] { null, "" })
    {
      var req = Build(Ses(unset));
      req.FromEmailAddressIdentityArn.Should().BeNull();
      req.FromEmailAddress.Should().Be("\"Test Sender\" <noreply@sender.example.test>");
      req.ConfigurationSetName.Should().BeNull();
      req.FeedbackForwardingEmailAddressIdentityArn.Should().BeNull();
      SmtpTransportPolicy.Shape("T", Ses(unset)).Should().BeNull();
    }
  }

  [Fact]
  public void A_configured_arn_is_sent_and_nothing_else_changes()
  {
    var withArn = Build(Ses(Arn));
    var without = Build(Ses());
    withArn.FromEmailAddressIdentityArn.Should().Be(Arn);
    withArn.FromEmailAddress.Should().Be(without.FromEmailAddress);
    withArn.Destination.ToAddresses.Should().Equal(without.Destination.ToAddresses);
    withArn.ConfigurationSetName.Should().Be(without.ConfigurationSetName);
    withArn.Content.Simple.Subject.Data.Should().Be(without.Content.Simple.Subject.Data);
  }

  [Theory]
  [InlineData("arn:aws:ses:ap-southeast-1:123456789012:identity/noreply@sender.example.test", "ap-southeast-1")]
  [InlineData("arn:aws:ses:ap-southeast-1:123456789012:identity/snatcherseal.com", "ap-southeast-1")]
  [InlineData("arn:aws-us-gov:ses:us-gov-west-1:123456789012:identity/mail.example.test", "us-gov-west-1")]
  [InlineData("arn:aws-cn:ses:cn-north-1:123456789012:identity/a_b+c@example.test", "cn-north-1")]
  [InlineData("arn:aws:ses:ap-southeast-1:123456789012:identity/alerts=ops@example.test", "ap-southeast-1")]
  [InlineData("arn:aws:ses:ap-southeast-1:123456789012:identity/a.b-c@mail.example.test", "ap-southeast-1")]
  [InlineData("arn:aws:ses:ap-southeast-1:123456789012:identity/a/b@example.test", "ap-southeast-1")]
  [InlineData("arn:aws:ses:ap-southeast-1:123456789012:identity/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa@example.test", "ap-southeast-1")] // 64-char local part
  [InlineData("arn:aws:ses:ap-southeast-1:123456789012:identity/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.example.test", "ap-southeast-1")]
  [InlineData("arn:aws-iso:ses:us-iso-east-1:123456789012:identity/example.test", "us-iso-east-1")]
  public void A_well_formed_arn_in_the_configured_region_is_accepted(string arn, string region)
  {
    SmtpTransportPolicy.Shape("T", Ses(arn, region)).Should().BeNull();
  }

  [Theory]
  [InlineData("arn:aws:ses:ap-southeast-1:123456789012:identity/x@y.test ")] // trailing space
  [InlineData(" arn:aws:ses:ap-southeast-1:123456789012:identity/x@y.test")]
  [InlineData("arn:aws:ses:ap-southeast-1:123456789012:identity/x@y.test\n")]
  [InlineData("   ")]
  [InlineData("not-an-arn")]
  [InlineData("arn:aws:ses:ap-southeast-1:12345678901:identity/x@y.test")] // 11 digits
  [InlineData("arn:aws:ses:ap-southeast-1:1234567890123:identity/x@y.test")] // 13 digits
  [InlineData("arn:aws:ses:ap-southeast-1:12345678901a:identity/x@y.test")]
  [InlineData("arn:aws:s3:ap-southeast-1:123456789012:identity/x@y.test")] // wrong service
  [InlineData("arn:aws:ses::123456789012:identity/x@y.test")] // no region
  [InlineData("arn:aws:ses:mars:123456789012:identity/x@y.test")] // bad region
  [InlineData("arn:aws:ses:ap-southeast-1:123456789012:configuration-set/x")] // wrong resource type
  [InlineData("arn:aws:ses:ap-southeast-1:123456789012:identity/")] // no identity
  [InlineData("arn:aws:ses:ap-southeast-1:123456789012:identity/x y")] // space in identity
  [InlineData("arn:evil:ses:ap-southeast-1:123456789012:identity/x@y.test")] // not an aws partition
  [InlineData("ARN:aws:ses:ap-southeast-1:123456789012:identity/x@y.test")]
  [InlineData("arn:aws:ses:ap-southeast-1:123456789012:identity/a@@example.test")]
  [InlineData("arn:aws:ses:ap-southeast-1:123456789012:identity/@example.test")]
  [InlineData("arn:aws:ses:ap-southeast-1:123456789012:identity/example..test")]
  [InlineData("arn:aws:ses:ap-southeast-1:123456789012:identity/-example.test")]
  [InlineData("arn:aws:ses:ap-southeast-1:123456789012:identity/example.test.")]
  [InlineData("arn:aws-bogus:ses:ap-southeast-1:123456789012:identity/example.test")] // invented partition
  [InlineData("arn:aws:ses:ap-southeast-1:123456789012:identity/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.example.test")]
  [InlineData("arn:aws:ses:ap-southeast-1:123456789012:identity/a..b@example.test")]
  [InlineData("arn:aws:ses:ap-southeast-1:123456789012:identity/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa@example.test")] // 65-char local part
  [InlineData("arn:aws:ses:ap-southeast-1:123456789012:identity/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.example.com")] // 267-char domain
  [InlineData("arn:aws:ses:ap-southeast-1:123456789012:identity/a.@example.test")]
  [InlineData("arn:aws:ses:ap-southeast-1:123456789012:identity/.a@example.test")]
  public void A_malformed_arn_fails_closed_without_echoing_it(string arn)
  {
    var problem = SmtpTransportPolicy.Shape("T", Ses(arn));
    problem.Should().NotBeNull().And.Contain("FromEmailAddressIdentityArn");
    problem.Should().NotContain("123456789012");
  }

  [Theory]
  [InlineData("us-east-1")]
  [InlineData("ap-southeast-2")]
  public void An_arn_in_a_different_region_than_Region_fails_closed(string region)
  {
    var problem = SmtpTransportPolicy.Shape("T", Ses(Arn, region));
    problem.Should().NotBeNull().And.Contain("region must equal");
    problem.Should().NotContain("123456789012");
  }

  // partition and region must be a pair AWS defines (the region itself is already equal to Region)
  [Theory]
  [InlineData("arn:aws-cn:ses:us-east-1:123456789012:identity/example.test", "us-east-1")]
  [InlineData("arn:aws:ses:cn-north-1:123456789012:identity/example.test", "cn-north-1")]
  [InlineData("arn:aws:ses:us-gov-west-1:123456789012:identity/example.test", "us-gov-west-1")]
  [InlineData("arn:aws-us-gov:ses:ap-southeast-1:123456789012:identity/example.test", "ap-southeast-1")]
  public void An_impossible_partition_and_region_pair_is_rejected(string arn, string region)
  {
    SmtpTransportPolicy.Shape("T", Ses(arn, region)).Should().Contain("partition does not match");
  }

  [Fact]
  public void The_arn_is_only_valid_for_the_ses_transport()
  {
    var smtp = new SmtpOption
    {
      Host = "smtp.example.test",
      Username = "u",
      Password = "p",
      FromEmail = "noreply@sender.example.test",
      FromName = "Test Sender",
    };
    SmtpTransportPolicy.Shape("T", smtp).Should().BeNull();
    smtp.FromEmailAddressIdentityArn = "";
    SmtpTransportPolicy.Shape("T", smtp).Should().BeNull();
    smtp.FromEmailAddressIdentityArn = Arn;
    SmtpTransportPolicy.Shape("T", smtp).Should().Contain("only valid when Transport is Ses");
  }

  // real startup path (same approach as SesStartupValidationTests)
  private static Dictionary<string, SmtpOption> Resolve(Dictionary<string, string?> config)
  {
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(config).Build());
    services.AddStartupOptions();
    services.AddSingleton<IOptions<AppOption>>(Options.Create(new AppOption { Landscape = "raichu" }));
    return services.BuildServiceProvider().GetRequiredService<IOptions<Dictionary<string, SmtpOption>>>().Value;
  }

  private static Dictionary<string, string?> Config(string? arn, string region = "ap-southeast-1")
  {
    var c = new Dictionary<string, string?>
    {
      ["Smtp:TRANSACTIONAL:Transport"] = "Ses",
      ["Smtp:TRANSACTIONAL:Region"] = region,
      ["Smtp:TRANSACTIONAL:FromEmail"] = "noreply@sender.example.test",
      ["Smtp:TRANSACTIONAL:FromName"] = "Test Sender",
    };
    if (arn is not null)
      c["Smtp:TRANSACTIONAL:FromEmailAddressIdentityArn"] = arn;
    return c;
  }

  [Fact]
  public void Startup_binds_the_key_and_defaults_to_unset()
  {
    Resolve(Config(null))["TRANSACTIONAL"].FromEmailAddressIdentityArn.Should().BeNull();
    Resolve(Config(Arn))["TRANSACTIONAL"].FromEmailAddressIdentityArn.Should().Be(Arn);
  }

  [Theory]
  [InlineData("garbage", "ap-southeast-1")]
  [InlineData(Arn, "us-east-1")]
  public void Startup_fails_closed_on_a_bad_arn(string arn, string region)
  {
    var thrown = Assert.Throws<OptionsValidationException>(() => Resolve(Config(arn, region)));
    string.Join(" ", thrown.Failures).Should().Contain("FromEmailAddressIdentityArn").And.NotContain("123456789012");
  }

  // schema and the startup validator agree on the shapes the schema can express
  [Theory]
  [InlineData(null, true)]
  [InlineData("", true)]
  [InlineData("arn:aws:ses:ap-southeast-1:123456789012:identity/snatcherseal.com", true)]
  [InlineData("garbage", false)]
  [InlineData("arn:aws:ses:ap-southeast-1:12345:identity/snatcherseal.com", false)]
  [InlineData("arn:aws:ses:ap-southeast-1:123456789012:identity/alerts=ops@example.test", true)]
  [InlineData("arn:aws:ses:ap-southeast-1:123456789012:identity/a@@example.test", false)]
  [InlineData("arn:aws-bogus:ses:ap-southeast-1:123456789012:identity/example.test", false)]
  public async Task The_schema_validates_the_arn_shape(string? arn, bool valid)
  {
    var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "App", "Config", "schema.json");
    var schema = (await JsonSchema.FromJsonAsync(await File.ReadAllTextAsync(path))).Definitions["Smtp"];
    var field = arn is null ? "" : $", \"FromEmailAddressIdentityArn\": {JToken.FromObject(arn).ToString(Newtonsoft.Json.Formatting.None)}";
    var json =
      "{\"TRANSACTIONAL\": {\"Transport\": \"Ses\", \"Region\": \"ap-southeast-1\", \"FromEmail\": \"a@b.test\", \"FromName\": \"n\"" + field + "}}";
    (schema.Validate(json).Count == 0).Should().Be(valid);
    var option = Newtonsoft.Json.JsonConvert.DeserializeObject<Dictionary<string, SmtpOption>>(json)!["TRANSACTIONAL"];
    (SmtpTransportPolicy.Shape("T", option) is null).Should().Be(valid);
  }

  // the key is Ses-only: an SMTP relay block that sets it fails in the schema AND at startup (unset/empty is fine)
  [Theory]
  [InlineData("", true)]
  [InlineData(",\"FromEmailAddressIdentityArn\": \"\"", true)]
  [InlineData(",\"FromEmailAddressIdentityArn\": null", true)]
  [InlineData(",\"FromEmailAddressIdentityArn\": \"arn:aws:ses:ap-southeast-1:123456789012:identity/example.test\"", false)]
  public async Task The_smtp_relay_branch_rejects_the_ses_only_arn_in_schema_and_validator(string extra, bool valid)
  {
    var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "App", "Config", "schema.json");
    var schema = (await JsonSchema.FromJsonAsync(await File.ReadAllTextAsync(path))).Definitions["Smtp"];
    var json =
      "{\"TRANSACTIONAL\": {\"Host\": \"smtp.example.test\", \"Port\": 587, \"Username\": \"u\", \"Password\": \"p\", \"FromEmail\": \"a@b.test\", \"FromName\": \"n\"" + extra + "}}";
    (schema.Validate(json).Count == 0).Should().Be(valid);
    var option = Newtonsoft.Json.JsonConvert.DeserializeObject<Dictionary<string, SmtpOption>>(json)!["TRANSACTIONAL"];
    (SmtpTransportPolicy.Shape("T", option) is null).Should().Be(valid);
  }
}
