using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using App.Modules.Users.Logto;
using App.StartUp.Options;
using App.StartUp.Services;
using Domain.User;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenTelemetry;
using OpenTelemetry.Trace;

namespace UnitTest.Users;

// The Logto client wired exactly as startup wires it (AddLogtoUserDeletionClient: real handler chain),
// talking to a real local HTTP server: redirects are never followed, and the REAL OpenTelemetry HTTP
// instrumentation pipeline never records the user id.
public class LogtoUserDeletionWireTests
{
  private const string UserId = "logto-user-wire-4242";

  private sealed class Server : IDisposable
  {
    private readonly HttpListener listener = new();
    public List<string> Seen { get; } = [];
    public string Url { get; }

    // respond(method, path) -> (status, location)
    public Server(Func<string, string, (int Status, string? Location)> respond)
    {
      var l = new TcpListener(IPAddress.Loopback, 0);
      l.Start();
      var port = ((IPEndPoint)l.LocalEndpoint).Port;
      l.Stop();
      this.Url = $"http://127.0.0.1:{port}";
      this.listener.Prefixes.Add(this.Url + "/");
      this.listener.Start();
      _ = Task.Run(async () =>
      {
        while (this.listener.IsListening)
        {
          HttpListenerContext c;
          try
          {
            c = await this.listener.GetContextAsync();
          }
          catch
          {
            return;
          }
          var path = c.Request.Url!.AbsolutePath;
          lock (this.Seen)
            this.Seen.Add($"{c.Request.HttpMethod} {path}");
          if (path == "/oidc/token")
          {
            var body = Encoding.UTF8.GetBytes("{\"access_token\":\"tok\",\"expires_in\":3600}");
            c.Response.ContentType = "application/json";
            await c.Response.OutputStream.WriteAsync(body);
            c.Response.Close();
            continue;
          }
          var (status, location) = respond(c.Request.HttpMethod, path);
          c.Response.StatusCode = status;
          if (location != null)
            c.Response.RedirectLocation = location;
          c.Response.Close();
        }
      });
    }

    public void Dispose() => this.listener.Close();
  }

  private static ServiceProvider Provider(string endpoint)
  {
    var s = new ServiceCollection();
    s.AddLogging();
    s.AddSingleton(TimeProvider.System);
    s.AddSingleton(
      Options.Create(
        new LogtoUserDeletionOption
        {
          Enabled = true,
          Endpoint = endpoint,
          ClientId = "id",
          ClientSecret = "secret",
        }
      )
    );
    s.AddLogtoUserDeletionClient();
    // a plain client to the same server as the tracing control
    s.AddHttpClient("plain");
    return s.BuildServiceProvider();
  }

  // ---- redirects -------------------------------------------------------------------

  [Theory]
  [InlineData(301)]
  [InlineData(302)]
  [InlineData(303)]
  [InlineData(307)]
  [InlineData(308)]
  public async Task A_redirect_on_the_delete_is_never_followed_and_is_retryable(int status)
  {
    // /ok answers 200 to a GET: what an auto-followed 303 would have counted as "done"
    using var server = new Server((m, p) => p.StartsWith("/api/users/") ? (status, "/ok") : (200, null));
    var client = Provider(server.Url).GetRequiredService<ILogtoUserClient>();

    var r = await client.DeleteUser(UserId);

    r.Done.Should().BeFalse($"a {status} is not a deletion");
    r.Detail.Should().Be($"http_{status}");
    server.Seen.Should().NotContain("GET /ok", "the redirect target must never be requested");
  }

  // ---- tracing ---------------------------------------------------------------------

  private sealed class Collect : BaseExporter<Activity>
  {
    public List<(string Name, string Tags, string Events)> Spans { get; } = [];

    public override ExportResult Export(in Batch<Activity> batch)
    {
      foreach (var a in batch)
        lock (this.Spans)
          this.Spans.Add(
            (
              a.DisplayName,
              string.Join(";", a.TagObjects.Select(t => $"{t.Key}={t.Value}")),
              string.Join(";", a.Events.Select(e => e.Name + string.Join(",", e.Tags.Select(t => $"{t.Key}={t.Value}"))))
            )
          );
      return ExportResult.Success;
    }
  }

  private static TracerProvider Tracing(Collect sink, bool withTraceServiceFilter) =>
    Sdk.CreateTracerProviderBuilder()
      .AddHttpClientInstrumentation(o =>
      {
        o.RecordException = true;
        if (withTraceServiceFilter)
          o.FilterHttpRequestMessage = TraceService.TraceHttpRequest;
      })
      .AddProcessor(new SimpleActivityExportProcessor(sink))
      .Build();

  [Theory]
  [InlineData(false)] // plain AddHttpClientInstrumentation: relies on the client suppressing instrumentation
  [InlineData(true)] // the startup configuration (TraceService filter)
  public async Task The_http_instrumentation_exports_no_span_for_the_logto_calls_and_never_the_user_id(bool filter)
  {
    using var server = new Server((m, p) => p.StartsWith("/api/users/") ? (500, null) : (200, null));
    var sink = new Collect();
    using var tracer = Tracing(sink, filter);
    var sp = Provider(server.Url);

    // control: the pipeline is live, a plain client to the same URL IS traced with the id in url.full
    await sp.GetRequiredService<IHttpClientFactory>().CreateClient("plain").GetAsync($"{server.Url}/api/users/{UserId}");
    // (under heavy parallel load the span can be exported a moment after the call returns)
    for (var i = 0; i < 50; i++)
    {
      tracer.ForceFlush();
      if (sink.Spans.Any(s => s.Tags.Contains(UserId)))
        break;
      await Task.Delay(100);
    }
    sink.Spans.Count(s => s.Tags.Contains(UserId)).Should().Be(1, "the control request must be traced");
    lock (sink.Spans)
      sink.Spans.Clear();

    var client = sp.GetRequiredService<ILogtoUserClient>();
    (await client.DeleteUser(UserId)).Detail.Should().Be("http_500");
    // a failing request too (nothing listening), so an exception event would be recorded if there were a span
    var dead = Provider("http://127.0.0.1:1").GetRequiredService<ILogtoUserClient>();
    (await dead.DeleteUser(UserId)).Done.Should().BeFalse();
    tracer.ForceFlush();

    // the instrumentation is process-wide: other tests' HTTP calls may land in the sink, so only look at
    // spans that concern THIS test (its server, its dead endpoint, or the user id)
    List<(string Name, string Tags, string Events)> mine;
    lock (sink.Spans)
      mine = sink.Spans.Where(s => s.Tags.Contains(UserId) || s.Tags.Contains(server.Url) || s.Tags.Contains("127.0.0.1:1/")).ToList();
    mine.Should().BeEmpty("no span, hence no url.full and no recorded exception, exists for Logto calls");
    server.Seen.Should().Contain($"DELETE /api/users/{UserId}", "the call really went out");
  }

  [Fact]
  public void The_trace_filter_drops_only_requests_marked_no_trace()
  {
    using var marked = new HttpRequestMessage(HttpMethod.Delete, "http://x/api/users/u");
    marked.Options.Set(LogtoManagementClient.NoTrace, true);
    using var other = new HttpRequestMessage(HttpMethod.Get, "http://x/other");

    TraceService.TraceHttpRequest(marked).Should().BeFalse();
    TraceService.TraceHttpRequest(other).Should().BeTrue();
  }

  // ---- the token race --------------------------------------------------------------------

  private sealed class Clock(DateTimeOffset start) : TimeProvider
  {
    public DateTimeOffset Now { get; set; } = start;

    public override DateTimeOffset GetUtcNow() => this.Now;
  }

  private sealed class SequencedHandler : HttpMessageHandler
  {
    public int Tokens;
    public int TokenRequests;
    public readonly TaskCompletionSource FirstDeleteSeen = new();
    public readonly TaskCompletionSource ReleaseFirstDelete = new();
    private int deletes;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
    {
      if (r.RequestUri!.AbsolutePath == "/oidc/token")
      {
        var n = Interlocked.Increment(ref this.TokenRequests);
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
          Content = new StringContent($"{{\"access_token\":\"tok-{n}\",\"expires_in\":3600}}"),
        };
      }
      if (Interlocked.Increment(ref this.deletes) == 1)
      {
        this.FirstDeleteSeen.TrySetResult();
        await this.ReleaseFirstDelete.Task; // the slow call that holds token A
        return new HttpResponseMessage(HttpStatusCode.Unauthorized);
      }
      return new HttpResponseMessage(HttpStatusCode.NoContent);
    }
  }

  private sealed class Factory(HttpMessageHandler h) : IHttpClientFactory
  {
    public HttpClient CreateClient(string name) => new(h, false);
  }

  [Fact]
  public async Task A_late_401_for_an_old_token_does_not_clear_a_newer_cached_token()
  {
    var clock = new Clock(new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero));
    var h = new SequencedHandler();
    var client = new LogtoManagementClient(
      new Factory(h),
      Options.Create(new LogtoUserDeletionOption { Enabled = true, Endpoint = "http://logto.test", ClientId = "i", ClientSecret = "s" }),
      clock,
      Microsoft.Extensions.Logging.Abstractions.NullLogger<LogtoManagementClient>.Instance
    );

    var slow = client.DeleteUser("u1"); // takes token A, then hangs
    await h.FirstDeleteSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
    clock.Now += TimeSpan.FromHours(2); // token A is now expired...
    (await client.DeleteUser("u2")).Done.Should().BeTrue(); // ...so this call caches token B
    h.TokenRequests.Should().Be(2);

    h.ReleaseFirstDelete.SetResult(); // the old call now gets its 401 for token A
    (await slow).Done.Should().BeFalse();
    (await client.DeleteUser("u3")).Done.Should().BeTrue();

    h.TokenRequests.Should().Be(2, "token B must still be cached after the stale 401");
  }

  // ---- endpoint normalisation ----------------------------------------------------------------

  [Theory]
  [InlineData(" http://logto.test/ ")]
  [InlineData("http://logto.test/\n")]
  [InlineData("\thttp://logto.test///")]
  public async Task Surrounding_whitespace_and_trailing_slashes_are_normalised_once(string endpoint)
  {
    var o = new LogtoUserDeletionOption { Enabled = true, Endpoint = endpoint, ClientId = "i", ClientSecret = "s" };
    o.BaseUrl().Should().Be("http://logto.test");
    LogtoUserDeletionOption.IsValid(o).Should().BeTrue();

    var urls = new List<string>();
    var h = new UrlHandler(urls);
    var client = new LogtoManagementClient(
      new Factory(h),
      Options.Create(o),
      TimeProvider.System,
      Microsoft.Extensions.Logging.Abstractions.NullLogger<LogtoManagementClient>.Instance
    );

    (await client.DeleteUser("u1")).Done.Should().BeTrue();

    urls.Should().Equal("http://logto.test/oidc/token", "http://logto.test/api/users/u1");
  }

  private sealed class UrlHandler(List<string> urls) : HttpMessageHandler
  {
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
    {
      urls.Add(r.RequestUri!.AbsoluteUri);
      return Task.FromResult(
        r.RequestUri.AbsolutePath == "/oidc/token"
          ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"access_token\":\"t\",\"expires_in\":3600}") }
          : new HttpResponseMessage(HttpStatusCode.NoContent)
      );
    }
  }

  [Theory]
  [InlineData("http://logto .test")]
  [InlineData("http://logto.test/ x")]
  public void Whitespace_inside_the_endpoint_is_rejected(string endpoint)
  {
    var o = new LogtoUserDeletionOption { Enabled = true, Endpoint = endpoint, ClientId = "i", ClientSecret = "s" };

    LogtoUserDeletionOption.IsValid(o).Should().BeFalse();
  }
}
