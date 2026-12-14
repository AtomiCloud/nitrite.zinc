using System.Net;
using System.Net.Sockets;
using System.Text;
using App.StartUp.Options;
using App.StartUp.Smtp;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace UnitTest.Bookings;

// An SMTP 550 reply names the recipient mailbox, and the client copies it into its exception message.
// Nothing that reaches a log (or leaves the sender) may carry that address.
public class SmtpFailureLoggingTests
{
  private sealed class Capture : ILogger<NativeSmtpClient>
  {
    public readonly List<string> Lines = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      this.Lines.Add(formatter(state, exception) + (exception == null ? "" : " | EXC " + exception));
  }

  // a one-shot SMTP server that refuses every recipient with a reply echoing the address
  private static (int port, Task done) FakeSmtp(CancellationToken ct)
  {
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    var done = Task.Run(async () =>
    {
      using var client = await listener.AcceptTcpClientAsync(ct);
      using var stream = client.GetStream();
      using var reader = new StreamReader(stream, Encoding.ASCII);
      async Task Say(string s) => await stream.WriteAsync(Encoding.ASCII.GetBytes(s + "\r\n"), ct);
      await Say("220 fake ready");
      while (await reader.ReadLineAsync(ct) is { } line)
      {
        if (line.StartsWith("EHLO", StringComparison.OrdinalIgnoreCase) || line.StartsWith("HELO", StringComparison.OrdinalIgnoreCase))
          await Say("250 fake");
        else if (line.StartsWith("MAIL", StringComparison.OrdinalIgnoreCase))
          await Say("250 ok");
        else if (line.StartsWith("RCPT", StringComparison.OrdinalIgnoreCase))
          await Say("550 5.1.1 <" + line[(line.IndexOf('<') + 1)..line.IndexOf('>')] + ">: Recipient address rejected: User unknown");
        else if (line.StartsWith("QUIT", StringComparison.OrdinalIgnoreCase))
        {
          await Say("221 bye");
          break;
        }
        else
          await Say("250 ok");
      }
      listener.Stop();
    }, ct);
    return (port, done);
  }

  [Fact]
  public async Task A550ThatEchoesTheRecipientNeverReachesTheLogOrTheCaller()
  {
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    var (port, _) = FakeSmtp(cts.Token);
    var log = new Capture();
    var client = new NativeSmtpClient(
      new SmtpOption
      {
        Host = "127.0.0.1",
        Port = port,
        Username = "u",
        Password = "p",
        EnableSsl = false,
        FromEmail = "from@example.test",
        FromName = "From",
        Timeout = 10000,
      },
      "transactional",
      log
    );
    const string address = "private.person@example.test";

    var thrown = await Assert.ThrowsAsync<EmailSendException>(() =>
      client.SendAsync(new SmtpEmailMessage { To = address, Subject = "s", Body = "b", IsHtml = false })
    );

    thrown.ToString().Should().NotContain(address).And.NotContain("private.person");
    log.Lines.Should().NotBeEmpty();
    log.Lines.Should().OnlyContain(l => !l.Contains("private.person"));
    log.Lines.Should().Contain(l => l.Contains("SmtpFailedRecipientException") || l.Contains("SmtpException"));
  }

  [Fact]
  public void TheSafeFailureKeepsOnlyTheTypeAndTheStatusCode()
  {
    var raw = new System.Net.Mail.SmtpFailedRecipientException(
      System.Net.Mail.SmtpStatusCode.MailboxUnavailable,
      "someone@example.test"
    );

    var safe = EmailSendException.From(raw);

    safe.Message.Should().NotContain("someone");
    safe.ErrorType.Should().Be("SmtpFailedRecipientException");
    safe.StatusCode.Should().Be("MailboxUnavailable");
  }
}
