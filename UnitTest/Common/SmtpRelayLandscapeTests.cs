using App.StartUp.Options;
using App.StartUp.Smtp;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;
using NJsonSchema;
using Xunit;

namespace UnitTest.Common;

// App:SmtpRelayLandscapes: which landscapes may attach a real mail relay (non-loopback SMTP host or Ses).
// Default (unset/empty) is raichu only, exactly the old hard-coded rule. The key gates EMAIL TRANSPORT
// ONLY: money and recipient fences keep following LandscapePolicy.Serving.
public class SmtpRelayLandscapeTests
{
  private static SmtpOption Ses() =>
    new()
    {
      Transport = "Ses",
      Region = "ap-southeast-1",
      FromEmail = "noreply@sender.example.test",
      FromName = "Test Sender",
    };

  private static SmtpOption Relay() =>
    new()
    {
      Host = "smtp.example.test",
      Port = 587,
      Username = "u",
      Password = "p",
      FromEmail = "noreply@sender.example.test",
      FromName = "Test Sender",
    };

  private static bool Ok(SmtpOption o, string landscape, string[]? relay) =>
    SmtpTransportPolicy.Violation("TRANSACTIONAL", o, landscape, relay) is null;

  [Fact]
  public void The_default_set_is_raichu_only()
  {
    SmtpTransportPolicy.DefaultRelayLandscapes.Should().Equal("raichu");
    new AppOption().SmtpRelayLandscapes.Should().BeNull();
  }

  [Theory]
  [InlineData("raichu", true)]
  [InlineData("RAICHU", true)]
  [InlineData("pikachu", false)]
  [InlineData("pichu", false)]
  [InlineData("lapras", false)]
  [InlineData("local", false)]
  public void Unset_or_empty_behaves_exactly_like_the_old_hardcoded_rule(string landscape, bool ok)
  {
    foreach (var configured in new string[]?[] { null, [] })
    {
      Ok(Ses(), landscape, configured).Should().Be(ok);
      Ok(Relay(), landscape, configured).Should().Be(ok);
      // the old 3-argument call shape is unchanged
      (SmtpTransportPolicy.Violation("T", Ses(), landscape) is null).Should().Be(ok);
    }
  }

  [Fact]
  public void A_configured_landscape_may_use_ses_and_a_real_relay()
  {
    string[] configured = ["pikachu"];
    Ok(Ses(), "pikachu", configured).Should().BeTrue();
    Ok(Relay(), "PIKACHU", configured).Should().BeTrue();
    SmtpTransportPolicy
      .Violation(new Dictionary<string, SmtpOption> { ["TRANSACTIONAL"] = Ses() }, "pikachu", configured)
      .Should().BeNull();
  }

  [Fact]
  public void The_configured_list_replaces_the_default_and_other_landscapes_stay_fenced()
  {
    string[] configured = ["pikachu"];
    Ok(Ses(), "raichu", configured).Should().BeFalse();
    Ok(Ses(), "lapras", configured).Should().BeFalse();
    Ok(Relay(), "local", configured).Should().BeFalse();
    // a loopback catcher is still fine anywhere
    Ok(new SmtpOption { Host = "127.0.0.1" }, "lapras", configured).Should().BeTrue();
    Ok(Ses(), "pikachu", ["raichu", "pikachu"]).Should().BeTrue();
  }

  [Theory]
  [InlineData("")]
  [InlineData("  ")]
  [InlineData("Raichu")]
  [InlineData("a")]
  [InlineData("pi kachu")]
  [InlineData("*")]
  [InlineData("pikachu,raichu")]
  [InlineData("-pikachu")]
  [InlineData("pikachu\n")]
  public void A_malformed_entry_is_rejected(string bad)
  {
    SmtpTransportPolicy.RelayLandscapesShape([bad]).Should().NotBeNull();
    SmtpTransportPolicy.RelayLandscapesShape(["raichu", bad]).Should().NotBeNull();
    SmtpTransportPolicy.RelayLandscapesShape([null!]).Should().NotBeNull();
  }

  [Fact]
  public void Well_formed_entries_unset_and_empty_are_valid()
  {
    SmtpTransportPolicy.RelayLandscapesShape(null).Should().BeNull();
    SmtpTransportPolicy.RelayLandscapesShape([]).Should().BeNull();
    SmtpTransportPolicy.RelayLandscapesShape(["raichu", "pikachu", "dc-eu-1"]).Should().BeNull();
  }

  // the REAL registration bound to in-memory config (same approach as SesStartupValidationTests)
  private static AppOption BindApp(params (string, string?)[] app)
  {
    var cfg = new ConfigurationBuilder()
      .AddInMemoryCollection(app.ToDictionary(x => $"App:{x.Item1}", x => x.Item2))
      .Build();
    return cfg.GetSection("App").Get<AppOption>() ?? new AppOption();
  }

  private static Dictionary<string, string?> SesMailbox() =>
    new()
    {
      ["Smtp:TRANSACTIONAL:Transport"] = "Ses",
      ["Smtp:TRANSACTIONAL:Region"] = "ap-southeast-1",
      ["Smtp:TRANSACTIONAL:FromEmail"] = "noreply@sender.example.test",
      ["Smtp:TRANSACTIONAL:FromName"] = "Test Sender",
    };

  // a complete, otherwise-valid App section, so a failure can only come from the key under test
  private static Dictionary<string, string?> AppSection(string landscape) =>
    new()
    {
      ["App:Landscape"] = landscape,
      ["App:Platform"] = "nitrite",
      ["App:Service"] = "zinc",
      ["App:Module"] = "api",
      ["App:Version"] = "1.0.0",
      ["App:DefaultCors"] = "AllowAll",
      ["App:Mode"] = "Server",
      ["App:GenerateConfig"] = "false",
    };

  private static ServiceProvider Startup(Dictionary<string, string?> config)
  {
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(config).Build());
    services.AddStartupOptions();
    return services.BuildServiceProvider();
  }

  [Fact]
  public void The_key_binds_from_configuration_and_replaces_rather_than_appends()
  {
    BindApp(("Landscape", "pikachu")).SmtpRelayLandscapes.Should().BeNull();
    BindApp(("SmtpRelayLandscapes:0", "pikachu")).SmtpRelayLandscapes.Should().Equal("pikachu");
    BindApp(("SmtpRelayLandscapes:0", "pikachu"), ("SmtpRelayLandscapes:1", "raichu"))
      .SmtpRelayLandscapes.Should().Equal("pikachu", "raichu");
  }

  [Fact]
  public void Startup_default_still_refuses_ses_in_pikachu_and_the_key_allows_it()
  {
    var denied = SesMailbox().Concat(AppSection("pikachu")).ToDictionary(x => x.Key, x => x.Value);
    var thrown = Assert.Throws<OptionsValidationException>(
      () => Startup(denied).GetRequiredService<IOptions<Dictionary<string, SmtpOption>>>().Value
    );
    string.Join(" ", thrown.Failures).Should().Contain("Ses is not allowed outside a relay landscape");

    var allowed = SesMailbox().Concat(AppSection("pikachu")).ToDictionary(x => x.Key, x => x.Value);
    allowed["App:SmtpRelayLandscapes:0"] = "pikachu";
    Startup(allowed).GetRequiredService<IOptions<Dictionary<string, SmtpOption>>>().Value["TRANSACTIONAL"]
      .IsSes.Should().BeTrue();
  }

  [Theory]
  [InlineData("")]
  [InlineData("Pikachu")]
  [InlineData("pika chu")]
  public void Startup_fails_closed_on_a_malformed_entry_even_for_a_loopback_only_setup(string bad)
  {
    var c = new Dictionary<string, string?>(AppSection("pikachu"))
    {
      ["App:SmtpRelayLandscapes:0"] = bad,
      ["Smtp:TRANSACTIONAL:Host"] = "127.0.0.1",
      ["Smtp:TRANSACTIONAL:Port"] = "1025",
      ["Smtp:TRANSACTIONAL:Username"] = "u",
      ["Smtp:TRANSACTIONAL:Password"] = "p",
      ["Smtp:TRANSACTIONAL:FromEmail"] = "noreply@sender.example.test",
      ["Smtp:TRANSACTIONAL:FromName"] = "Test Sender",
    };
    using var sp = Startup(c);
    var thrown = Assert.Throws<OptionsValidationException>(() => sp.GetRequiredService<IOptions<AppOption>>().Value);
    string.Join(" ", thrown.Failures).Should().Contain("SmtpRelayLandscapes");
  }

  // YAML `- null` / `- ""` / blank list items are dropped by the binder (silently falling back to the default),
  // so startup must reject them from the RAW configuration instead
  [Theory]
  [InlineData("[null]")]
  [InlineData("[\"\"]")]
  [InlineData("[pikachu, null]")]
  [InlineData("[\"Pikachu\"]")]
  [InlineData("pikachu")]
  [InlineData("{target: pikachu}")]
  [InlineData("[[pikachu]]")]
  public void Startup_rejects_blank_yaml_list_items_that_the_binder_would_drop(string yamlList)
  {
    var yaml = $"App:\n  SmtpRelayLandscapes: {yamlList}\n";
    var cfg = new ConfigurationBuilder()
      .AddInMemoryCollection(AppSection("pikachu"))
      .AddYamlStream(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(yaml)))
      .Build();
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(cfg);
    services.AddStartupOptions();
    using var sp = services.BuildServiceProvider();
    var thrown = Assert.Throws<OptionsValidationException>(() => sp.GetRequiredService<IOptions<AppOption>>().Value);
    string.Join(" ", thrown.Failures).Should().Contain("SmtpRelayLandscapes");
  }

  [Fact]
  public void Startup_accepts_a_clean_yaml_list_and_an_absent_one()
  {
    foreach (var yaml in new[] { "App:\n  SmtpRelayLandscapes: [pikachu, raichu]\n", "App:\n  Landscape: pikachu\n" })
    {
      var cfg = new ConfigurationBuilder()
        .AddInMemoryCollection(AppSection("pikachu"))
        .AddYamlStream(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(yaml)))
        .Build();
      var services = new ServiceCollection();
      services.AddSingleton<IConfiguration>(cfg);
      services.AddStartupOptions();
      using var sp = services.BuildServiceProvider();
      sp.GetRequiredService<IOptions<AppOption>>().Value.Landscape.Should().Be("pikachu");
    }
  }

  // the factory is where a client is really built: it must honour the configured list too
  [Fact]
  public void The_client_factory_honours_the_configured_relay_landscapes()
  {
    static SmtpClientFactory Factory(string[]? relay, SmtpOption o)
    {
      var services = new ServiceCollection();
      services.AddLogging();
      services.AddSingleton<IOptions<AppOption>>(
        Options.Create(new AppOption { Landscape = "pikachu", SmtpRelayLandscapes = relay })
      );
      services.AddSingleton<IOptionsMonitor<NotificationOption>>(new FixedMonitor());
      return new SmtpClientFactory(
        services.BuildServiceProvider(),
        new Dictionary<string, SmtpOption> { ["TRANSACTIONAL"] = o }
      );
    }
    foreach (var o in new[] { Ses(), Relay() })
    {
      Factory(["pikachu"], o).Get("TRANSACTIONAL").Should().BeOfType<GatedSmtpClient>();
      // unset / empty = the old rule: pikachu is not a relay landscape
      Factory(null, o).Invoking(f => f.Get("TRANSACTIONAL")).Should().Throw<ApplicationException>();
      Factory([], o).Invoking(f => f.Get("TRANSACTIONAL")).Should().Throw<ApplicationException>();
    }
  }

  private sealed class FixedMonitor : IOptionsMonitor<NotificationOption>
  {
    public NotificationOption CurrentValue { get; } = new();

    public NotificationOption Get(string? name) => this.CurrentValue;

    public IDisposable? OnChange(Action<NotificationOption, string?> listener) => null;
  }

  // the key is email-only: widening it must not touch the money / recipient fences
  [Fact]
  public void The_key_never_widens_the_money_or_recipient_fences()
  {
    LandscapePolicy.IsServing("pikachu").Should().BeFalse();
    LandscapePolicy.Serving.Should().Equal("raichu");
    NotificationPolicy
      .Violation(new NotificationOption { AllowAnyRecipient = true }, "pikachu")
      .Should().NotBeNull();
    var live = new PaymentOption
    {
      Airwallex = new AirwallexOption
      {
        Enabled = true,
        AllowLive = true,
        Binding = "live",
        TargetLandscape = "pikachu",
        BaseAddress = "https://api.airwallex.com",
      },
    };
    var clients = new Dictionary<string, HttpClientOption>
    {
      [App.StartUp.Registry.HttpClients.Airwallex] = new() { BaseAddress = "https://api.airwallex.com" },
    };
    AirwallexEndpointPolicy.Violation(live, clients, "pikachu").Should().NotBeNull();
  }

  [Fact]
  public void No_checked_in_settings_file_sets_the_key_so_every_overlay_keeps_the_default()
  {
    var dir = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "App", "Config");
    foreach (var file in Directory.GetFiles(dir, "settings*.yaml"))
    {
      var cfg = new ConfigurationBuilder().AddYamlFile(file).Build();
      cfg.GetSection("App").Get<AppOption>()?.SmtpRelayLandscapes.Should().BeNull(Path.GetFileName(file));
    }
  }

  [Fact]
  public async Task The_schema_describes_the_key_as_an_optional_string_array()
  {
    var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "App", "Config", "schema.json");
    var onDisk = JObject.Parse(await File.ReadAllTextAsync(path))["definitions"]!["App"]!["properties"]!["SmtpRelayLandscapes"]!;
    var fromCode = JObject.Parse(JsonSchema.FromType<AppOption>().ToJson())["properties"]!["SmtpRelayLandscapes"]!;
    JToken.DeepEquals(fromCode, onDisk).Should().BeTrue("regenerate Config/schema.json and run scripts/local/config-sync.sh");
    var root = await JsonSchema.FromJsonAsync(await File.ReadAllTextAsync(path));
    root.Validate("""{"App": {"Landscape":"pikachu","Platform":"nitrite","Service":"zinc","Module":"api","Version":"1.0.0","GenerateConfig":false,"EnableSwagger":true,"DefaultCors":"AllowAll","Mode":"Server","SmtpRelayLandscapes":["pikachu"]}}""")
      .Should().BeEmpty();
    root.Validate("""{"App": {"Landscape":"pikachu","Platform":"nitrite","Service":"zinc","Module":"api","Version":"1.0.0","GenerateConfig":false,"EnableSwagger":true,"DefaultCors":"AllowAll","Mode":"Server","SmtpRelayLandscapes":[1]}}""")
      .Should().NotBeEmpty();
  }
}
