using App.StartUp.Options;
using App.StartUp.Smtp;
using CSharp_Result;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace UnitTest.Common;

// ZINC-N03: notification effects are default-deny
public class NotificationGateTests
{
  private sealed class Recorder : ISmtpClient
  {
    public List<string> Sent { get; } = [];

    public string Mailbox => "TRANSACTIONAL";

    public Task<Result<DeliveryOutcome>> SendAsync(SmtpEmailMessage email, CancellationToken cancellationToken = default)
    {
      this.Sent.Add(email.To);
      return Task.FromResult(new Result<DeliveryOutcome>(DeliveryOutcome.Delivered));
    }
  }

  private sealed class Monitor(NotificationOption v) : IOptionsMonitor<NotificationOption>
  {
    public NotificationOption CurrentValue => v;

    public NotificationOption Get(string? name) => v;

    public IDisposable? OnChange(Action<NotificationOption, string?> listener) => null;
  }

  private static async Task<List<string>> Send(NotificationOption policy, string to)
  {
    var inner = new Recorder();
    var gate = new GatedSmtpClient(inner, new Monitor(policy), NullLogger<GatedSmtpClient>.Instance);
    var r = await gate.SendAsync(new SmtpEmailMessage { To = to, Subject = "s", Body = "b" });
    r.IsSuccess().Should().BeTrue();
    return inner.Sent;
  }

  [Fact]
  public async Task Default_option_delivers_nothing()
  {
    (await Send(new NotificationOption(), "a@b.test")).Should().BeEmpty();
  }

  [Fact]
  public async Task Enabled_without_allowlist_still_denies()
  {
    (await Send(new NotificationOption { Enabled = true }, "a@b.test")).Should().BeEmpty();
  }

  [Fact]
  public async Task Allowlisted_recipient_or_domain_is_delivered_others_are_not()
  {
    var p = new NotificationOption
    {
      Enabled = true,
      AllowedRecipients = ["dev@x.test"],
      AllowedRecipientDomains = ["qa.test"],
    };
    (await Send(p, "DEV@x.test")).Should().Equal("DEV@x.test");
    (await Send(p, "anyone@qa.test")).Should().Equal("anyone@qa.test");
    (await Send(p, "customer@real.test")).Should().BeEmpty();
  }

  [Fact]
  public async Task Explicit_serving_binding_delivers_to_anyone_but_only_when_enabled()
  {
    (await Send(new NotificationOption { Enabled = true, AllowAnyRecipient = true }, "c@real.test"))
      .Should().Equal("c@real.test");
    (await Send(new NotificationOption { AllowAnyRecipient = true }, "c@real.test")).Should().BeEmpty();
  }

  [Theory]
  [InlineData("local", true, false, false)]
  [InlineData("pichu", true, false, false)]
  [InlineData("raichu", true, false, true)]
  [InlineData("raichu", false, false, true)]
  public void AllowAnyRecipient_is_bound_to_the_serving_coordinate(
    string landscape, bool any, bool listed, bool ok)
  {
    var n = new NotificationOption { Enabled = true, AllowAnyRecipient = any, AllowedRecipients = listed ? ["a@b.test"] : [] };
    (NotificationPolicy.Violation(n, landscape) is null).Should().Be(ok);
  }

  [Fact]
  public void Enabled_outside_serving_needs_an_allowlist()
  {
    NotificationPolicy.Violation(new NotificationOption { Enabled = true }, "lapras").Should().NotBeNull();
    NotificationPolicy
      .Violation(new NotificationOption { Enabled = true, AllowedRecipientDomains = ["qa.test"] }, "lapras")
      .Should().BeNull();
    NotificationPolicy.Violation(new NotificationOption(), "lapras").Should().BeNull();
  }

  [Fact]
  public async Task A_suppressed_send_reports_Suppressed_not_Delivered()
  {
    var inner = new Recorder();
    var gate = new GatedSmtpClient(inner, new Monitor(new NotificationOption()), NullLogger<GatedSmtpClient>.Instance);
    var r = await gate.SendAsync(new SmtpEmailMessage { To = "a@b.test", Subject = "s", Body = "b" });
    r.SuccessOrDefault().Should().Be(DeliveryOutcome.Suppressed);
    inner.Sent.Should().BeEmpty();
  }

  [Fact]
  public void Broadcast_tally_never_counts_suppressed_or_failed_as_sent()
  {
    var t = new App.Modules.Announcements.BroadcastTally();
    t.Record("u1", new Result<DeliveryOutcome>(DeliveryOutcome.Delivered));
    t.Record("u2", new Result<DeliveryOutcome>(DeliveryOutcome.Suppressed));
    t.Record("u3", new Result<DeliveryOutcome>(DeliveryOutcome.Suppressed));
    t.Record("u4", new Result<DeliveryOutcome>(new InvalidOperationException("smtp down")));
    t.Sent.Should().Be(1);
    t.Suppressed.Should().Be(2);
    t.Failed.Should().Equal("u4");
  }

  [Fact]
  public async Task Default_deny_run_over_a_fake_transport_reports_zero_sent()
  {
    var inner = new Recorder();
    var gate = new GatedSmtpClient(inner, new Monitor(new NotificationOption()), NullLogger<GatedSmtpClient>.Instance);
    var t = new App.Modules.Announcements.BroadcastTally();
    foreach (var u in new[] { "a", "b", "c" })
      t.Record(u, await gate.SendAsync(new SmtpEmailMessage { To = u + "@x.test", Subject = "s", Body = "b" }));
    t.Sent.Should().Be(0);
    t.Suppressed.Should().Be(3);
    inner.Sent.Should().BeEmpty();
  }

  [Theory]
  [InlineData("127.0.0.1", "local", true)]
  [InlineData("localhost", "tauros", true)]
  [InlineData("::1", "lapras", true)]
  [InlineData("smtp.larksuite.com", "pichu", false)]
  [InlineData("email-smtp.ap-southeast-1.amazonaws.com", "local", false)]
  [InlineData("email-smtp.ap-southeast-1.amazonaws.com", "raichu", true)]
  [InlineData("127.0.0.1.evil.test", "pikachu", false)]
  public void Smtp_transport_must_be_a_loopback_catcher_outside_serving(string host, string landscape, bool ok)
  {
    (SmtpTransportPolicy.Violation("TRANSACTIONAL", new SmtpOption { Host = host }, landscape) is null)
      .Should().Be(ok);
  }

  [Fact]
  public void Every_checked_in_landscape_overlay_satisfies_the_transport_and_recipient_policy()
  {
    var dir = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "App", "Config");
    foreach (var landscape in new[] { "local", "lapras", "tauros", "pichu", "pikachu", "raichu" })
    {
      var cfg = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
        .AddYamlFile(Path.Combine(dir, "settings.yaml"))
        .AddYamlFile(Path.Combine(dir, $"settings.{landscape}.yaml"), optional: true)
        .Build();
      var smtp = cfg.GetSection("Smtp").Get<Dictionary<string, SmtpOption>>()!;
      SmtpTransportPolicy.Violation(smtp, landscape).Should().BeNull(landscape);
      NotificationPolicy.Violation(cfg.GetSection("Notification").Get<NotificationOption>()!, landscape)
        .Should().BeNull(landscape);
    }
  }
}
