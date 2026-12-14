using App.StartUp.Options;
using App.StartUp.Smtp;
using CSharp_Result;
using FluentAssertions;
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

    public Task<Result<Unit>> SendAsync(SmtpEmailMessage email, CancellationToken cancellationToken = default)
    {
      this.Sent.Add(email.To);
      return Task.FromResult(new Result<Unit>(new Unit()));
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
}
