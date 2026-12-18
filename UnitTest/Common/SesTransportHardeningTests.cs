using System.Text;
using Amazon.SimpleEmailV2.Model;
using App.Modules.Bookings.Data;
using App.StartUp.Email;
using App.StartUp.Options;
using App.StartUp.Smtp;
using CSharp_Result;
using Domain.Booking;
using Domain.Card;
using Domain.User;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;
using NJsonSchema;
using UnitTest.Cards;
using Xunit;

namespace UnitTest.Common;

// Review fixes for the SES transport: startup validation through the real options path, the config
// schema, RFC 2047 encoded-words, one shared SDK client per mailbox, and the effective From.
public class SesStartupValidationTests
{
  private static Dictionary<string, string?> Ses() =>
    new()
    {
      ["Smtp:TRANSACTIONAL:Transport"] = "Ses",
      ["Smtp:TRANSACTIONAL:Region"] = "ap-southeast-1",
      ["Smtp:TRANSACTIONAL:FromEmail"] = "noreply@snatcherseal.com",
      ["Smtp:TRANSACTIONAL:FromName"] = "SnatcherSeal",
    };

  private static Dictionary<string, string?> Smtp() =>
    new()
    {
      ["Smtp:TRANSACTIONAL:Host"] = "smtp.example.test",
      ["Smtp:TRANSACTIONAL:Port"] = "587",
      ["Smtp:TRANSACTIONAL:Username"] = "u",
      ["Smtp:TRANSACTIONAL:Password"] = "p",
      ["Smtp:TRANSACTIONAL:FromEmail"] = "noreply@snatcherseal.com",
      ["Smtp:TRANSACTIONAL:FromName"] = "SnatcherSeal",
    };

  // the REAL registration (AddStartupOptions) bound to in-memory config; only the Smtp options are
  // resolved, so every other option section stays untouched
  private static Dictionary<string, SmtpOption> Resolve(Dictionary<string, string?> config, string landscape = "raichu")
  {
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(config).Build());
    services.AddStartupOptions();
    services.AddSingleton<IOptions<AppOption>>(Options.Create(new AppOption { Landscape = landscape }));
    return services.BuildServiceProvider().GetRequiredService<IOptions<Dictionary<string, SmtpOption>>>().Value;
  }

  private static void Rejects(Dictionary<string, string?> config, string field)
  {
    var thrown = Assert.Throws<OptionsValidationException>(() => Resolve(config));
    string.Join(" ", thrown.Failures).Should().Contain(field);
  }

  [Fact]
  public void A_minimal_ses_mailbox_and_a_full_smtp_mailbox_start()
  {
    Resolve(Ses())["TRANSACTIONAL"].IsSes.Should().BeTrue();
    Resolve(Smtp())["TRANSACTIONAL"].IsSes.Should().BeFalse();
  }

  [Theory]
  [InlineData("0")]
  [InlineData("65536")]
  [InlineData("-1")]
  public void Smtp_port_outside_1_to_65535_is_rejected(string port)
  {
    var c = Smtp();
    c["Smtp:TRANSACTIONAL:Port"] = port;
    Rejects(c, "Port");
  }

  [Theory]
  [InlineData("Host")]
  [InlineData("Username")]
  [InlineData("Password")]
  public void Smtp_needs_host_and_credentials(string field)
  {
    var c = Smtp();
    c.Remove($"Smtp:TRANSACTIONAL:{field}");
    Rejects(c, field);
  }

  [Theory]
  [InlineData("Ses")]
  [InlineData("Smtp")]
  public void Both_transports_need_a_valid_sender(string transport)
  {
    Dictionary<string, string?> Base() => transport == "Ses" ? Ses() : Smtp();

    var missingEmail = Base();
    missingEmail.Remove("Smtp:TRANSACTIONAL:FromEmail");
    Rejects(missingEmail, "FromEmail");

    var malformed = Base();
    malformed["Smtp:TRANSACTIONAL:FromEmail"] = "not-an-address";
    Rejects(malformed, "FromEmail");

    var displayForm = Base();
    displayForm["Smtp:TRANSACTIONAL:FromEmail"] = "Seal <noreply@snatcherseal.com>";
    Rejects(displayForm, "FromEmail");

    var missingName = Base();
    missingName.Remove("Smtp:TRANSACTIONAL:FromName");
    Rejects(missingName, "FromName");

    var blankName = Base();
    blankName["Smtp:TRANSACTIONAL:FromName"] = "  ";
    Rejects(blankName, "FromName");
  }

  [Fact]
  public void Ses_needs_a_region_that_looks_like_one()
  {
    var none = Ses();
    none.Remove("Smtp:TRANSACTIONAL:Region");
    Rejects(none, "Region");

    var bad = Ses();
    bad["Smtp:TRANSACTIONAL:Region"] = "mars";
    Rejects(bad, "Region");
  }

  [Theory]
  [InlineData("Carrier")]
  [InlineData("ses")]
  [InlineData("")]
  public void An_unknown_transport_is_rejected(string transport)
  {
    var c = Ses();
    c["Smtp:TRANSACTIONAL:Transport"] = transport;
    Rejects(c, "Transport");
  }

  [Fact]
  public void The_failure_names_the_mailbox_and_field_but_never_a_value()
  {
    var c = Smtp();
    c["Smtp:TRANSACTIONAL:Password"] = "";
    c["Smtp:TRANSACTIONAL:Username"] = "very-secret-user";
    var thrown = Assert.Throws<OptionsValidationException>(() => Resolve(c));
    var text = string.Join(" ", thrown.Failures);
    text.Should().Contain("TRANSACTIONAL").And.Contain("Password").And.NotContain("very-secret-user");
  }

  [Fact]
  public void Ses_is_still_refused_outside_a_serving_landscape_at_startup()
  {
    Assert.Throws<OptionsValidationException>(() => Resolve(Ses(), "lapras"));
  }
}

public class SmtpConfigSchemaTests
{
  private static readonly string SchemaPath = Path.Combine(
    AppContext.BaseDirectory, "..", "..", "..", "..", "App", "Config", "schema.json");

  private static async Task<JsonSchema> Smtp() =>
    (await JsonSchema.FromJsonAsync(await File.ReadAllTextAsync(SchemaPath))).Definitions["Smtp"];

  private static bool Valid(JsonSchema schema, string mailbox) => schema.Validate($$"""{"TRANSACTIONAL": {{mailbox}} }""").Count == 0;

  private const string Sender = """ "FromEmail": "noreply@snatcherseal.com", "FromName": "SnatcherSeal" """;

  [Fact]
  public async Task schema_json_is_what_the_code_generates()
  {
    var generated = NJsonSchema.JsonSchema.FromType<Dictionary<string, SmtpOption>>();
    SmtpOptionSchema.Apply(generated);
    var fromCode = JObject.Parse(generated.ToJson())["definitions"]!["SmtpOption"]!;
    var onDisk = JObject.Parse(await File.ReadAllTextAsync(SchemaPath))["definitions"]!["Smtp"]!["definitions"]!["SmtpOption"]!;
    JToken.DeepEquals(Normalize(fromCode), Normalize(onDisk)).Should().BeTrue("regenerate Config/schema.json (GenerateConfig) and run scripts/local/config-sync.sh");
  }

  // 65535 and 65535.0 are the same schema (writers differ)
  private static JToken Normalize(JToken t)
  {
    foreach (var v in new[] { t }.Concat(t.SelectTokens("$..*")).OfType<JValue>().Where(x => x.Type == JTokenType.Float && (double)x.Value! % 1 == 0).ToArray())
      v.Replace(new JValue((long)(double)v.Value!));
    return t;
  }

  [Fact]
  public async Task Chart_copies_of_the_schema_match()
  {
    var app = await File.ReadAllTextAsync(SchemaPath);
    foreach (var chart in new[] { "api_chart", "migration_chart" })
      (await File.ReadAllTextAsync(Path.Combine(Path.GetDirectoryName(SchemaPath)!, "..", "..", "infra", chart, "app", "schema.json")))
        .Should().Be(app);
  }

  [Fact]
  public async Task A_minimal_ses_block_and_a_classic_smtp_block_validate()
  {
    var s = await Smtp();
    Valid(s, $$"""{ "Transport": "Ses", "Region": "ap-southeast-1", {{Sender}} }""").Should().BeTrue();
    Valid(s, $$"""{ "Transport": "Ses", "Region": "ap-southeast-1", "ConfigurationSetName": "x", {{Sender}} }""").Should().BeTrue();
    Valid(s, $$"""{ "Host": "h", "Port": 587, "Username": "u", "Password": "p", {{Sender}} }""").Should().BeTrue();
    Valid(s, $$"""{ "Transport": "Smtp", "Host": "h", "Port": 25, "Username": "u", "Password": "p", {{Sender}} }""").Should().BeTrue();
  }

  [Theory]
  [InlineData("""{ "Transport": "Ses", "FromEmail": "a@b.test", "FromName": "n" }""")] // no Region
  [InlineData("""{ "Transport": "Ses", "Region": null, "FromEmail": "a@b.test", "FromName": "n" }""")]
  [InlineData("""{ "Transport": "Ses", "Region": "mars", "FromEmail": "a@b.test", "FromName": "n" }""")]
  [InlineData("""{ "Transport": "Ses", "Region": "ap-southeast-1", "FromEmail": "a@b.test" }""")] // no FromName
  [InlineData("""{ "Transport": "Ses", "Region": "ap-southeast-1", "FromName": "n" }""")] // no FromEmail
  [InlineData("""{ "Transport": "Carrier", "Region": "ap-southeast-1", "FromEmail": "a@b.test", "FromName": "n" }""")]
  [InlineData("""{ "Port": 587, "Username": "u", "Password": "p", "FromEmail": "a@b.test", "FromName": "n" }""")] // smtp, no Host
  [InlineData("""{ "Host": "h", "Port": 587, "Password": "p", "FromEmail": "a@b.test", "FromName": "n" }""")] // no Username
  [InlineData("""{ "Host": "h", "Port": 587, "Username": "u", "FromEmail": "a@b.test", "FromName": "n" }""")] // no Password
  [InlineData("""{ "Host": "h", "Port": 0, "Username": "u", "Password": "p", "FromEmail": "a@b.test", "FromName": "n" }""")]
  [InlineData("""{ "Host": "h", "Port": 65536, "Username": "u", "Password": "p", "FromEmail": "a@b.test", "FromName": "n" }""")]
  [InlineData("""{ "Host": "", "Port": 587, "Username": "u", "Password": "p", "FromEmail": "a@b.test", "FromName": "n" }""")]
  [InlineData("""{ "Host": "h", "Port": 587, "Username": "u", "Password": "p", "FromEmail": "a@b.test", "FromName": "   " }""")]
  [InlineData("""{ "Transport": "Ses", "Region": "ap-southeast-1", "FromEmail": "a@b.test", "FromName": " " }""")]
  [InlineData("""{ "Host": "  ", "Port": 587, "Username": "u", "Password": "p", "FromEmail": "a@b.test", "FromName": "n" }""")]
  [InlineData("""{ "Host": "h", "Port": 587, "Username": " ", "Password": "p", "FromEmail": "a@b.test", "FromName": "n" }""")]
  [InlineData("""{ "Host": "h", "Port": 587, "Username": "u", "Password": "\t", "FromEmail": "a@b.test", "FromName": "n" }""")]
  public async Task A_bad_block_does_not_validate(string mailbox)
  {
    Valid(await Smtp(), mailbox).Should().BeFalse();
  }

  // schema and the startup validator (SmtpTransportPolicy.Shape) must agree on every case below
  [Theory]
  [InlineData("""{ "Host": "h", "Username": "u", "Password": "p", "FromEmail": "a@b.test", "FromName": "n" }""", true)] // Port omitted: default 587
  [InlineData("""{ "Transport": "Ses", "Region": "ap-southeast-1", "Port": 0, "FromEmail": "a@b.test", "FromName": "n" }""", true)] // Ses ignores Port
  [InlineData("""{ "Transport": "Ses", "Region": "ap-southeast-1", "Port": 99999, "FromEmail": "a@b.test", "FromName": "n" }""", true)]
  [InlineData("""{ "Host": "h", "Port": 0, "Username": "u", "Password": "p", "FromEmail": "a@b.test", "FromName": "n" }""", false)]
  [InlineData("""{ "Host": "h", "Port": 65536, "Username": "u", "Password": "p", "FromEmail": "a@b.test", "FromName": "n" }""", false)]
  [InlineData("""{ "Host": "h", "Port": 587, "Username": "u", "Password": "p", "FromEmail": "a@b.test", "FromName": "  " }""", false)]
  [InlineData("""{ "Transport": "Ses", "Region": "ap-southeast-1", "FromEmail": "a@b.test", "FromName": "\t" }""", false)]
  [InlineData("""{ "Host": " ", "Port": 587, "Username": "u", "Password": "p", "FromEmail": "a@b.test", "FromName": "n" }""", false)]
  [InlineData("""{ "Host": "h", "Port": 587, "Username": " ", "Password": "p", "FromEmail": "a@b.test", "FromName": "n" }""", false)]
  [InlineData("""{ "Host": "h", "Port": 587, "Username": "u", "Password": " ", "FromEmail": "a@b.test", "FromName": "n" }""", false)]
  public async Task Schema_and_the_startup_validator_agree(string mailbox, bool valid)
  {
    Valid(await Smtp(), mailbox).Should().Be(valid);
    var option = Newtonsoft.Json.JsonConvert.DeserializeObject<SmtpOption>(mailbox)!;
    (SmtpTransportPolicy.Shape("TRANSACTIONAL", option) is null).Should().Be(valid);
  }

  [Fact]
  public async Task The_documented_example_in_settings_yaml_is_the_iam_pinned_sender()
  {
    var text = await File.ReadAllTextAsync(Path.Combine(Path.GetDirectoryName(SchemaPath)!, "settings.yaml"));
    text.Should().Contain("noreply@snatcherseal.com");
    text.Should().NotContain("no-reply@");
  }
}

public class SesEncodedWordTests
{
  private static readonly UTF8Encoding Strict = new(false, true);

  private static string Decode(string word)
  {
    word.Should().StartWith("=?UTF-8?B?").And.EndWith("?=");
    return Strict.GetString(Convert.FromBase64String(word[10..^2]));
  }

  [Theory]
  [InlineData("Kereta Ṣeal")]
  [InlineData("株式会社スナッチャーシール株式会社スナッチャーシール株式会社スナッチャーシール")]
  [InlineData("ééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééééé")]
  [InlineData("👩‍👩‍👧 family 👩‍👩‍👧 family 👩‍👩‍👧 family 👩‍👩‍👧 family 👩‍👩‍👧 family")]
  [InlineData("a✓")]
  public void Every_word_is_at_most_75_chars_split_on_character_boundaries_and_round_trips(string name)
  {
    var encoded = SesEmailClient.EncodeWords(name);
    var words = encoded.Split(' ');

    words.Should().OnlyContain(w => w.Length <= 75);
    // each word decodes strictly on its own (no scalar is cut in half) and they concatenate back
    string.Concat(words.Select(Decode)).Should().Be(name);
  }

  [Fact]
  public void A_long_multibyte_name_really_needs_several_words()
  {
    var name = string.Concat(Enumerable.Repeat("株", 60)); // 180 UTF-8 bytes
    SesEmailClient.EncodeWords(name).Split(' ').Length.Should().BeGreaterThan(3);
  }

  [Fact]
  public void FormatFrom_uses_the_encoded_words_and_keeps_the_address()
  {
    var from = SesEmailClient.FormatFrom("noreply@snatcherseal.com", string.Concat(Enumerable.Repeat("株式", 30)));
    from.Should().EndWith(" <noreply@snatcherseal.com>");
    from[..^" <noreply@snatcherseal.com>".Length].Split(' ').Should().OnlyContain(w => w.Length <= 75 && w.StartsWith("=?UTF-8?B?"));
  }
}

public class SesSharedClientTests
{
  private static SmtpOption Option() =>
    new()
    {
      Transport = "Ses",
      Region = "ap-southeast-1",
      FromEmail = "noreply@snatcherseal.com",
      FromName = "SnatcherSeal",
    };

  private sealed class Owner : IDisposable
  {
    public int Disposed;

    public void Dispose() => Interlocked.Increment(ref this.Disposed);
  }

  private static SmtpEmailMessage Message() => new() { To = "a@b.test", Subject = "s", Body = "b" };

  [Fact]
  public async Task Concurrent_first_sends_build_exactly_one_sdk_client()
  {
    var builds = 0;
    var sent = 0;
    var owner = new Owner();
    var client = new SesEmailClient(
      Option(),
      "TRANSACTIONAL",
      NullLogger<SesEmailClient>.Instance,
      create: () =>
      {
        Interlocked.Increment(ref builds);
        Thread.Sleep(75); // widen the race window
        return new SesSender(
          (_, _) =>
          {
            Interlocked.Increment(ref sent);
            return Task.CompletedTask;
          },
          owner
        );
      }
    );

    var results = await Task.WhenAll(Enumerable.Range(0, 48).Select(_ => Task.Run(() => client.SendAsync(Message()))));

    results.Select(r => r.SuccessOrDefault()).Should().OnlyContain(o => o == DeliveryOutcome.Delivered);
    builds.Should().Be(1);
    sent.Should().Be(48);
    client.Dispose();
    owner.Disposed.Should().Be(1);
  }

  [Fact]
  public async Task A_failed_init_is_retried_on_the_next_send_and_is_not_cached()
  {
    var builds = 0;
    var client = new SesEmailClient(
      Option(),
      "TRANSACTIONAL",
      NullLogger<SesEmailClient>.Instance,
      create: () =>
        Interlocked.Increment(ref builds) == 1
          ? throw new InvalidOperationException("no credentials for private.person@example.test")
          : new SesSender((_, _) => Task.CompletedTask)
    );

    var first = await Assert.ThrowsAsync<EmailSendException>(() => client.SendAsync(Message()));
    first.ToString().Should().NotContain("private.person");
    (await client.SendAsync(Message())).SuccessOrDefault().Should().Be(DeliveryOutcome.Delivered);
    builds.Should().Be(2);
  }

  [Fact]
  public async Task A_disposed_client_refuses_to_send_safely()
  {
    var client = new SesEmailClient(Option(), "T", NullLogger<SesEmailClient>.Instance, (_, _) => Task.CompletedTask);
    client.Dispose();
    await Assert.ThrowsAsync<EmailSendException>(() => client.SendAsync(Message()));
  }

  private static SmtpClientFactory Factory(SmtpOption option)
  {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IOptions<AppOption>>(Options.Create(new AppOption { Landscape = "raichu" }));
    services.AddSingleton<IOptionsMonitor<NotificationOption>>(new NotificationMonitor());
    return new SmtpClientFactory(
      services.BuildServiceProvider(),
      new Dictionary<string, SmtpOption> { ["TRANSACTIONAL"] = option }
    );
  }

  private sealed class NotificationMonitor : IOptionsMonitor<NotificationOption>
  {
    public NotificationOption CurrentValue { get; } = new();

    public NotificationOption Get(string? name) => this.CurrentValue;

    public IDisposable? OnChange(Action<NotificationOption, string?> listener) => null;
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public void Concurrent_first_gets_return_one_wrapper_per_mailbox(bool ses)
  {
    var option = ses
      ? Option()
      : new SmtpOption
      {
        Host = "smtp.example.test",
        Username = "u",
        Password = "p",
        FromEmail = "noreply@snatcherseal.com",
        FromName = "SnatcherSeal",
      };
    var factory = Factory(option);
    using var start = new ManualResetEventSlim(false);

    var tasks = Enumerable
      .Range(0, 64)
      .Select(_ => Task.Run(() =>
      {
        start.Wait();
        return factory.Get("TRANSACTIONAL");
      }))
      .ToArray();
    start.Set();
    var clients = Task.WhenAll(tasks).GetAwaiter().GetResult();

    clients.Distinct().Should().HaveCount(1);
    factory.Dispose(); // shutdown releases them without error
  }
}

// The effective From of a real booking email is Brand:SenderEmail (the senders override the mailbox
// FromEmail per message), so the infra IAM pin (ses:FromAddress == noreply@snatcherseal.com) is met by
// binding Brand:SenderEmail, whatever the mailbox default says.
public class EffectiveFromTests
{
  private sealed class Renderer : IEmailRenderer
  {
    public Task<Result<string>> RenderEmail(string id, object variables) => Task.FromResult("<html/>".ToResult());
  }

  private sealed class Brand(BrandOptions o) : IOptionsMonitor<BrandOptions>
  {
    public BrandOptions CurrentValue => o;

    public BrandOptions Get(string? name) => o;

    public IDisposable? OnChange(Action<BrandOptions, string?> listener) => null;
  }

  private sealed class Factory(ISmtpClient client) : ISmtpClientFactory
  {
    public ISmtpClient Get(string mailbox) => client;
  }

  [Fact]
  public async Task A_booking_email_leaves_from_brand_sender_email_not_the_mailbox_default()
  {
    var sent = new List<SendEmailRequest>();
    var ses = new SesEmailClient(
      new SmtpOption
      {
        Transport = "Ses",
        Region = "ap-southeast-1",
        FromEmail = "mailbox-default@snatcherseal.example",
        FromName = "Mailbox Default",
      },
      "TRANSACTIONAL",
      NullLogger<SesEmailClient>.Instance,
      (r, _) =>
      {
        sent.Add(r);
        return Task.CompletedTask;
      }
    );
    var brand = new BrandOptions
    {
      Name = "SnatcherSeal",
      SiteUrl = "https://site.test/",
      SenderEmail = "noreply@snatcherseal.com",
      SenderName = "SnatcherSeal",
    };
    var adapter = new BookingEmailNotifierAdapter(
      new Factory(ses),
      new Brand(brand),
      new Renderer(),
      NullLogger<BookingEmailNotifierAdapter>.Instance
    );

    var result = await adapter.SendNotification(
      new BookingEmailNotificationRequest
      {
        User = new UserPrincipal
        {
          Id = "user-1",
          Record = new UserRecord { Username = "tester", Email = "t@example.com", EmailVerified = true },
        },
        Booking = BuyingHarness.MakeBooking(BookStatus.Pending, 26m, null).Principal,
        Type = BookingEmailNotificationType.CardDeclined,
        Card = new SavedCard
        {
          Id = Guid.NewGuid(),
          UserId = "user-1",
          Status = SavedCardStatus.Invalid,
          Last4 = "0002",
          CreatedAt = DateTime.UtcNow,
          UpdatedAt = DateTime.UtcNow,
        },
      }
    );

    result.IsSuccess().Should().BeTrue();
    var request = sent.Should().ContainSingle().Subject;
    request.FromEmailAddress.Should().Be("\"SnatcherSeal\" <noreply@snatcherseal.com>");
    request.FromEmailAddress.Should().NotContain("mailbox-default");
  }
}
