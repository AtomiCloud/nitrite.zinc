using System.Net;
using System.Text;
using App.Modules.Users.Logto;
using App.StartUp.Options;
using Domain.User;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace UnitTest.Users;

// Logto Management API client: token request shape, token caching, 2xx / 404 = done, anything
// else = retry later, and nothing sensitive in logs or outcome details.
public class LogtoUserDeletionClientTests
{
  private const string UserId = "logto-user-abc123";
  private const string Secret = "s3cr3t-client-value";
  private const string TokenValue = "tok-live-value-xyz";

  private static LogtoUserDeletionOption Opt(string endpoint = "http://logto.test") =>
    new()
    {
      Enabled = true,
      Endpoint = endpoint,
      ManagementResource = "https://default.logto.app/api",
      ClientId = "m2m-id",
      ClientSecret = Secret,
    };

  private sealed class FakeClock(DateTimeOffset start) : TimeProvider
  {
    public DateTimeOffset Now { get; set; } = start;

    public override DateTimeOffset GetUtcNow() => this.Now;
  }

  public sealed record Seen(HttpMethod Method, string Url, string? Auth, string Body);

  private sealed class Handler(Func<Seen, HttpResponseMessage> respond) : HttpMessageHandler
  {
    public List<Seen> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
      var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
      var seen = new Seen(request.Method, request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(), body);
      this.Requests.Add(seen);
      return respond(seen);
    }
  }

  private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
  {
    public HttpClient CreateClient(string name) => new(handler, false);
  }

  private sealed class CapturingLogger : ILogger<LogtoManagementClient>
  {
    public List<string> Lines { get; } = [];

    public IDisposable? BeginScope<TState>(TState state)
      where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
      LogLevel logLevel,
      EventId eventId,
      TState state,
      Exception? exception,
      Func<TState, Exception?, string> formatter
    ) => this.Lines.Add(formatter(state, exception) + (exception?.ToString() ?? ""));
  }

  private static HttpResponseMessage Json(string json, HttpStatusCode code = HttpStatusCode.OK) =>
    new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

  private static HttpResponseMessage Token(int expiresIn = 3600) =>
    Json($"{{\"access_token\":\"{TokenValue}\",\"expires_in\":{expiresIn},\"token_type\":\"Bearer\"}}");

  // token endpoint answers a token; the delete endpoint answers `delete`
  private static (LogtoManagementClient Client, Handler Http, FakeClock Clock, CapturingLogger Log) Make(
    Func<Seen, HttpResponseMessage> delete,
    LogtoUserDeletionOption? opt = null,
    Func<Seen, HttpResponseMessage>? token = null
  )
  {
    var http = new Handler(s => s.Url.Contains("/oidc/token") ? (token ?? (_ => Token()))(s) : delete(s));
    var clock = new FakeClock(new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero));
    var log = new CapturingLogger();
    var client = new LogtoManagementClient(new Factory(http), Options.Create(opt ?? Opt()), clock, log);
    return (client, http, clock, log);
  }

  private static HttpResponseMessage Status(HttpStatusCode c) => new(c);

  [Fact]
  public async Task Requests_a_client_credentials_token_then_deletes_the_user()
  {
    var (client, http, _, _) = Make(_ => Status(HttpStatusCode.NoContent));

    var r = await client.DeleteUser(UserId);

    r.Done.Should().BeTrue();
    http.Requests.Should().HaveCount(2);
    var t = http.Requests[0];
    t.Method.Should().Be(HttpMethod.Post);
    t.Url.Should().Be("http://logto.test/oidc/token");
    t.Auth.Should().Be("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"m2m-id:{Secret}")));
    var form = System.Web.HttpUtility.ParseQueryString(t.Body);
    form["grant_type"].Should().Be("client_credentials");
    form["resource"].Should().Be("https://default.logto.app/api");
    form["scope"].Should().Be("all");
    var d = http.Requests[1];
    d.Method.Should().Be(HttpMethod.Delete);
    d.Url.Should().Be($"http://logto.test/api/users/{UserId}");
    d.Auth.Should().Be("Bearer " + TokenValue);
  }

  [Fact]
  public async Task A_trailing_slash_on_the_endpoint_is_tolerated_and_the_id_is_escaped()
  {
    var (client, http, _, _) = Make(_ => Status(HttpStatusCode.NoContent), Opt("http://logto.test/"));

    await client.DeleteUser("a/b c");

    http.Requests[0].Url.Should().Be("http://logto.test/oidc/token");
    http.Requests[1].Url.Should().Be("http://logto.test/api/users/a%2Fb%20c");
  }

  [Theory]
  [InlineData(HttpStatusCode.OK)]
  [InlineData(HttpStatusCode.NoContent)]
  [InlineData(HttpStatusCode.NotFound)]
  public async Task Success_and_not_found_both_mean_done(HttpStatusCode code)
  {
    var (client, _, _, _) = Make(_ => Status(code));

    (await client.DeleteUser(UserId)).Done.Should().BeTrue("404 means the account is already gone");
  }

  [Theory]
  [InlineData(HttpStatusCode.InternalServerError, "http_500")]
  [InlineData(HttpStatusCode.BadGateway, "http_502")]
  [InlineData(HttpStatusCode.TooManyRequests, "http_429")]
  [InlineData(HttpStatusCode.Forbidden, "http_403")]
  public async Task Other_statuses_mean_retry_later(HttpStatusCode code, string detail)
  {
    var (client, _, _, _) = Make(_ => Json("{\"message\":\"boom\"}", code));

    var r = await client.DeleteUser(UserId);

    r.Done.Should().BeFalse();
    r.Detail.Should().Be(detail);
  }

  [Fact]
  public async Task A_network_failure_means_retry_later_and_leaks_nothing()
  {
    var http = new Handler(s =>
      s.Url.Contains("/oidc/token") ? Token() : throw new HttpRequestException($"cannot reach {s.Url} for {UserId}")
    );
    var log = new CapturingLogger();
    var client = new LogtoManagementClient(
      new Factory(http),
      Options.Create(Opt()),
      new FakeClock(DateTimeOffset.UtcNow),
      log
    );

    var r = await client.DeleteUser(UserId);

    r.Done.Should().BeFalse();
    r.Detail.Should().Be("request_failed");
    log.Lines.Should().NotBeEmpty();
    log.Lines.Should().NotContain(l => l.Contains(UserId) || l.Contains("logto.test"));
  }

  [Fact]
  public async Task A_timeout_is_reported_as_a_timeout()
  {
    var http = new Handler(s =>
      s.Url.Contains("/oidc/token") ? Token() : throw new TaskCanceledException("timed out")
    );
    var client = new LogtoManagementClient(
      new Factory(http),
      Options.Create(Opt()),
      new FakeClock(DateTimeOffset.UtcNow),
      new CapturingLogger()
    );

    (await client.DeleteUser(UserId)).Detail.Should().Be("timeout");
  }

  [Fact]
  public async Task Caller_cancellation_is_not_swallowed()
  {
    var (client, _, _, _) = Make(_ => Status(HttpStatusCode.NoContent));
    using var cts = new CancellationTokenSource();
    await cts.CancelAsync();

    var act = () => client.DeleteUser(UserId, cts.Token);

    await act.Should().ThrowAsync<OperationCanceledException>();
  }

  // ---- token caching --------------------------------------------------------

  [Fact]
  public async Task The_token_is_cached_across_deletes()
  {
    var (client, http, _, _) = Make(_ => Status(HttpStatusCode.NoContent));

    await client.DeleteUser("u1");
    await client.DeleteUser("u2");
    await client.DeleteUser("u3");

    http.Requests.Count(r => r.Url.Contains("/oidc/token")).Should().Be(1);
    http.Requests.Count(r => r.Method == HttpMethod.Delete).Should().Be(3);
  }

  [Fact]
  public async Task The_token_is_refreshed_shortly_before_it_expires()
  {
    var (client, http, clock, _) = Make(_ => Status(HttpStatusCode.NoContent), token: _ => Token(expiresIn: 3600));
    await client.DeleteUser("u1");

    clock.Now += TimeSpan.FromSeconds(3600) - LogtoManagementClient.Skew - TimeSpan.FromSeconds(1);
    await client.DeleteUser("u2");
    http.Requests.Count(r => r.Url.Contains("/oidc/token")).Should().Be(1, "still inside the safety margin");

    clock.Now += TimeSpan.FromSeconds(2);
    await client.DeleteUser("u3");
    http.Requests.Count(r => r.Url.Contains("/oidc/token")).Should().Be(2, "the margin before expiry was crossed");
  }

  [Fact]
  public async Task A_refused_token_is_dropped_and_fetched_again_next_time()
  {
    var calls = 0;
    var (client, http, _, _) = Make(_ => ++calls == 1 ? Status(HttpStatusCode.Unauthorized) : Status(HttpStatusCode.NoContent));

    (await client.DeleteUser("u1")).Done.Should().BeFalse();
    (await client.DeleteUser("u1")).Done.Should().BeTrue();

    http.Requests.Count(r => r.Url.Contains("/oidc/token")).Should().Be(2);
  }

  [Fact]
  public async Task A_failing_token_request_means_retry_later_and_makes_no_delete_call()
  {
    var (client, http, _, log) = Make(
      _ => Status(HttpStatusCode.NoContent),
      token: _ => Json("{\"error\":\"invalid_client\"}", HttpStatusCode.Unauthorized)
    );

    var r = await client.DeleteUser(UserId);

    r.Done.Should().BeFalse();
    r.Detail.Should().Be("token_http_401");
    http.Requests.Should().ContainSingle();
    log.Lines.Should().NotContain(l => l.Contains(Secret) || l.Contains("invalid_client"));
  }

  [Fact]
  public async Task A_token_response_without_an_access_token_is_a_retryable_failure()
  {
    var (client, _, _, _) = Make(_ => Status(HttpStatusCode.NoContent), token: _ => Json("{\"expires_in\":3600}"));

    (await client.DeleteUser(UserId)).Detail.Should().Be("token_invalid");
  }

  [Fact]
  public async Task Logs_never_contain_the_user_id_the_secret_or_the_token()
  {
    var (client, _, _, log) = Make(_ => Json($"{{\"detail\":\"{UserId} {TokenValue}\"}}", HttpStatusCode.InternalServerError));

    var r = await client.DeleteUser(UserId);

    r.Detail.Should().Be("http_500");
    log.Lines.Should().NotBeEmpty();
    log.Lines.Should().NotContain(l => l.Contains(UserId) || l.Contains(Secret) || l.Contains(TokenValue));
  }

  // ---- options validation ---------------------------------------------------

  [Fact]
  public void Defaults_are_disabled_and_valid_without_any_credentials()
  {
    var o = new LogtoUserDeletionOption();

    o.Enabled.Should().BeFalse();
    o.ManagementResource.Should().Be("https://default.logto.app/api");
    LogtoUserDeletionOption.IsValid(o).Should().BeTrue();
  }

  [Fact]
  public void Disabled_options_are_never_validated()
  {
    LogtoUserDeletionOption.IsValid(new LogtoUserDeletionOption { Enabled = false, Endpoint = "not a url" }).Should().BeTrue();
  }

  [Fact]
  public void Enabled_with_everything_set_is_valid()
  {
    LogtoUserDeletionOption.IsValid(Opt()).Should().BeTrue();
    LogtoUserDeletionOption.IsValid(Opt("https://logto.example.com")).Should().BeTrue();
  }

  [Theory]
  [InlineData("", "id", "secret")]
  [InlineData("   ", "id", "secret")]
  [InlineData("not a url", "id", "secret")]
  [InlineData("/relative/path", "id", "secret")]
  [InlineData("ftp://logto.test", "id", "secret")]
  [InlineData("http://logto.test?x=1", "id", "secret")]
  [InlineData("http://logto.test", "", "secret")]
  [InlineData("http://logto.test", "id", "")]
  [InlineData("http://logto.test", " ", " ")]
  public void Enabled_with_a_missing_or_malformed_field_is_invalid(string endpoint, string id, string secret)
  {
    var o = Opt(endpoint);
    o.ClientId = id;
    o.ClientSecret = secret;

    LogtoUserDeletionOption.IsValid(o).Should().BeFalse();
  }

  [Fact]
  public void Enabled_without_a_management_resource_is_invalid()
  {
    var o = Opt();
    o.ManagementResource = "";

    LogtoUserDeletionOption.IsValid(o).Should().BeFalse();
  }

  private static IServiceProvider Startup(Dictionary<string, string?> cfg)
  {
    var config = new ConfigurationBuilder().AddInMemoryCollection(cfg).Build();
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(config);
    services.RegisterLogtoUserDeletionOption();
    return services.BuildServiceProvider();
  }

  [Fact]
  public void The_real_startup_registration_fails_fast_when_enabled_but_incomplete()
  {
    var sp = Startup(new() { ["LogtoUserDeletion:Enabled"] = "true", ["LogtoUserDeletion:Endpoint"] = "http://logto.test" });

    var act = () => sp.GetRequiredService<IOptions<LogtoUserDeletionOption>>().Value;

    act.Should().Throw<OptionsValidationException>().WithMessage("*LogtoUserDeletion*");
  }

  [Fact]
  public void The_real_startup_registration_accepts_the_default_disabled_config_and_a_complete_enabled_one()
  {
    Startup(new()).GetRequiredService<IOptions<LogtoUserDeletionOption>>().Value.Enabled.Should().BeFalse();

    var on = Startup(
      new()
      {
        ["LogtoUserDeletion:Enabled"] = "true",
        ["LogtoUserDeletion:Endpoint"] = "http://lithium.nitrite.svc",
        ["LogtoUserDeletion:ClientId"] = "id",
        ["LogtoUserDeletion:ClientSecret"] = "secret",
      }
    );
    on.GetRequiredService<IOptions<LogtoUserDeletionOption>>().Value.Endpoint.Should().Be("http://lithium.nitrite.svc");
  }
}
