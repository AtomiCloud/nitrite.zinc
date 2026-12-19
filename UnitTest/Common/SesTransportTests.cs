using Amazon.Runtime;
using Amazon.SimpleEmailV2.Model;
using App.StartUp.Options;
using App.StartUp.Smtp;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace UnitTest.Common;

// The SES transport: per-mailbox choice, serving-only, shape validation, request building and the
// no-recipient-in-failure rule
public class SesTransportTests
{
  public sealed class SesStub
  {
    public List<SendEmailRequest> Sent { get; } = [];
    public Exception? Fail { get; set; }

    public Task Send(SendEmailRequest request, CancellationToken _)
    {
      this.Sent.Add(request);
      return this.Fail != null ? Task.FromException(this.Fail) : Task.CompletedTask;
    }
  }

  private sealed class Capture : ILogger<SesEmailClient>
  {
    public readonly List<string> Lines = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      this.Lines.Add(formatter(state, exception) + (exception == null ? "" : " | EXC " + exception));
  }

  private static SmtpOption Ses(string? set = null) =>
    new()
    {
      Transport = "Ses",
      Region = "ap-southeast-1",
      ConfigurationSetName = set,
      FromEmail = "noreply@snatcherseal.com",
      FromName = "SnatcherSeal",
    };

  private static (SesEmailClient client, SesStub stub, Capture log) Client(SmtpOption o)
  {
    var stub = new SesStub();
    var log = new Capture();
    return (new SesEmailClient(o, "TRANSACTIONAL", log, stub.Send), stub, log);
  }

  [Fact]
  public void Default_transport_is_smtp()
  {
    new SmtpOption().Transport.Should().Be("Smtp");
    new SmtpOption().IsSes.Should().BeFalse();
  }

  [Theory]
  [InlineData("raichu", true)]
  [InlineData("RAICHU", true)]
  [InlineData("lapras", false)]
  [InlineData("tauros", false)]
  [InlineData("local", false)]
  [InlineData("pichu", false)]
  public void Ses_is_allowed_only_in_a_serving_landscape(string landscape, bool ok)
  {
    (SmtpTransportPolicy.Violation("TRANSACTIONAL", Ses(), landscape) is null).Should().Be(ok);
    (SmtpTransportPolicy.Violation(new Dictionary<string, SmtpOption> { ["TRANSACTIONAL"] = Ses() }, landscape) is null)
      .Should().Be(ok);
  }

  [Fact]
  public void Smtp_rules_are_unchanged_for_the_smtp_transport()
  {
    var loopback = new SmtpOption { Host = "127.0.0.1" };
    var relay = new SmtpOption { Host = "smtp.example.test" };
    SmtpTransportPolicy.Violation("T", loopback, "lapras").Should().BeNull();
    SmtpTransportPolicy.Violation("T", relay, "lapras").Should().NotBeNull();
    SmtpTransportPolicy.Violation("T", relay, "raichu").Should().BeNull();
  }

  [Fact]
  public void Ses_needs_only_a_region_but_smtp_still_needs_host_and_credentials()
  {
    SmtpTransportPolicy.Shape("T", Ses()).Should().BeNull();
    var noRegion = Ses();
    noRegion.Region = null;
    SmtpTransportPolicy.Shape("T", noRegion).Should().Contain("Region");

    SmtpTransportPolicy.Shape("T", Smtp()).Should().BeNull();
    SmtpTransportPolicy.Shape("T", Smtp(x => x.Host = "")).Should().Contain("Host");
    SmtpTransportPolicy.Shape("T", Smtp(x => x.Username = "")).Should().Contain("Username");
    SmtpTransportPolicy.Shape("T", Smtp(x => x.Password = "")).Should().Contain("Password");
    SmtpTransportPolicy.Shape("T", Smtp(x => x.Transport = "Carrier")).Should().Contain("Transport");
  }

  private static SmtpOption Smtp(Action<SmtpOption>? tweak = null)
  {
    var o = new SmtpOption
    {
      Host = "smtp.example.test",
      Username = "u",
      Password = "p",
      FromEmail = "noreply@snatcherseal.com",
      FromName = "SnatcherSeal",
    };
    tweak?.Invoke(o);
    return o;
  }

  [Fact]
  public async Task Builds_a_simple_utf8_html_request_and_reports_delivered()
  {
    var (client, stub, _) = Client(Ses("cfg-set"));
    var r = await client.SendAsync(
      new SmtpEmailMessage { To = "rider@example.test", Subject = "Tiket anda ✓", Body = "<p>hi</p>", FromEmail = "other@snatcherseal.com", FromName = "Brand" }
    );
    r.SuccessOrDefault().Should().Be(DeliveryOutcome.Delivered);
    var req = stub.Sent.Should().ContainSingle().Subject;
    req.Destination.ToAddresses.Should().Equal("rider@example.test");
    req.FromEmailAddress.Should().Be("\"Brand\" <other@snatcherseal.com>");
    req.ConfigurationSetName.Should().Be("cfg-set");
    req.Content.Simple.Subject.Charset.Should().Be("UTF-8");
    req.Content.Simple.Subject.Data.Should().Be("Tiket anda ✓");
    req.Content.Simple.Body.Html.Data.Should().Be("<p>hi</p>");
    req.Content.Simple.Body.Html.Charset.Should().Be("UTF-8");
    req.Content.Simple.Body.Text.Should().BeNull();
  }

  [Fact]
  public async Task Plain_text_goes_in_the_text_body_and_config_from_is_the_fallback()
  {
    var (client, stub, _) = Client(Ses());
    await client.SendAsync(new SmtpEmailMessage { To = "a@b.test", Subject = "s", Body = "plain", IsHtml = false });
    var req = stub.Sent.Single();
    req.Content.Simple.Body.Text.Data.Should().Be("plain");
    req.Content.Simple.Body.Html.Should().BeNull();
    req.FromEmailAddress.Should().Be("\"SnatcherSeal\" <noreply@snatcherseal.com>");
    req.ConfigurationSetName.Should().BeNull();
  }

  [Theory]
  [InlineData("SnatcherSeal", "\"SnatcherSeal\" <noreply@snatcherseal.com>")]
  [InlineData("Say \"hi\"\r\nBcc: x@y.z", "\"Say \\\"hi\\\"Bcc: x@y.z\" <noreply@snatcherseal.com>")]
  [InlineData("Kereta Ṣeal", "=?UTF-8?B?S2VyZXRhIOG5omVhbA==?= <noreply@snatcherseal.com>")]
  [InlineData("", "noreply@snatcherseal.com")]
  public void From_is_rfc2047_safe(string name, string expected)
  {
    SesEmailClient.FormatFrom("noreply@snatcherseal.com", name).Should().Be(expected);
  }

  [Fact]
  public async Task A_failure_never_leaks_the_recipient_into_the_log_or_the_exception()
  {
    var (client, stub, log) = Client(Ses());
    stub.Fail = new MessageRejectedException("Email address is not verified: private.person@example.test")
    {
      StatusCode = System.Net.HttpStatusCode.BadRequest,
    };
    var thrown = await Assert.ThrowsAsync<EmailSendException>(() =>
      client.SendAsync(new SmtpEmailMessage { To = "private.person@example.test", Subject = "s", Body = "b" })
    );
    thrown.ToString().Should().NotContain("private.person");
    thrown.ErrorType.Should().Be("MessageRejectedException");
    log.Lines.Should().NotBeEmpty();
    log.Lines.Should().OnlyContain(l => !l.Contains("private.person"));
  }

  [Fact]
  public async Task The_notification_gate_still_wraps_the_ses_transport()
  {
    var (client, stub, _) = Client(Ses());
    var gate = new GatedSmtpClient(
      client,
      new FixedPolicy(new NotificationOption()),
      NullLogger<GatedSmtpClient>.Instance
    );
    var r = await gate.SendAsync(new SmtpEmailMessage { To = "a@b.test", Subject = "s", Body = "b" });
    r.SuccessOrDefault().Should().Be(DeliveryOutcome.Suppressed);
    stub.Sent.Should().BeEmpty();
  }

  private sealed class FixedPolicy(NotificationOption v) : Microsoft.Extensions.Options.IOptionsMonitor<NotificationOption>
  {
    public NotificationOption CurrentValue => v;

    public NotificationOption Get(string? name) => v;

    public IDisposable? OnChange(Action<NotificationOption, string?> listener) => null;
  }
}

public class SmtpClientFactoryTransportTests
{
  private static SmtpClientFactory Factory(string landscape, SmtpOption option)
  {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IOptions<AppOption>>(Options.Create(new AppOption { Landscape = landscape }));
    services.AddSingleton<IOptionsMonitor<NotificationOption>>(new Monitor());
    return new SmtpClientFactory(
      services.BuildServiceProvider(),
      new Dictionary<string, SmtpOption> { ["TRANSACTIONAL"] = option }
    );
  }

  private sealed class Monitor : IOptionsMonitor<NotificationOption>
  {
    public NotificationOption CurrentValue { get; } = new();

    public NotificationOption Get(string? name) => this.CurrentValue;

    public IDisposable? OnChange(Action<NotificationOption, string?> listener) => null;
  }

  private static SmtpOption Ses() =>
    new()
    {
      Transport = "Ses",
      Region = "ap-southeast-1",
      FromEmail = "noreply@snatcherseal.com",
      FromName = "SnatcherSeal",
    };

  [Fact]
  public async Task Ses_mailbox_is_gated_and_does_not_touch_aws_until_an_allowed_send()
  {
    var client = Factory("raichu", Ses()).Get("TRANSACTIONAL");
    client.Should().BeOfType<GatedSmtpClient>();
    // default Notification policy denies: suppressed, and no AWS call/credential lookup happened
    (await client.SendAsync(new SmtpEmailMessage { To = "a@b.test", Subject = "s", Body = "b" }))
      .SuccessOrDefault().Should().Be(DeliveryOutcome.Suppressed);
  }

  [Fact]
  public void Ses_mailbox_is_refused_outside_a_serving_landscape()
  {
    var f = Factory("lapras", Ses());
    f.Invoking(x => x.Get("TRANSACTIONAL")).Should().Throw<ApplicationException>().WithMessage("*Ses*");
  }

  [Fact]
  public void Smtp_mailbox_still_builds_in_a_local_landscape()
  {
    Factory("lapras", new SmtpOption { Host = "127.0.0.1", Username = "u", Password = "p" })
      .Get("TRANSACTIONAL").Should().BeOfType<GatedSmtpClient>();
  }
}
