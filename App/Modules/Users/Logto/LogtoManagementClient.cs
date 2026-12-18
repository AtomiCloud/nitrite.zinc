using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using App.StartUp.Options;
using Domain.User;
using Microsoft.Extensions.Options;
using OpenTelemetry;

namespace App.Modules.Users.Logto;

public static class LogtoUserDeletionClientExtensions
{
  // The named client + the client itself. Shared by startup and the tests so both run the SAME
  // handler chain:
  //  - no automatic redirects: a 3xx on the DELETE must never be followed (as a GET) to a page that
  //    answers 200 and looks like success; every 3xx is a retryable failure
  //  - no default logging handlers: they log the request URI, which carries the erased user's id
  public static IServiceCollection AddLogtoUserDeletionClient(this IServiceCollection s)
  {
    s.AddHttpClient(LogtoManagementClient.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(15))
      .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false })
      .RemoveAllLoggers();
    s.AddSingleton<ILogtoUserClient, LogtoManagementClient>();
    return s;
  }
}

// Logto Management API: `DELETE {Endpoint}/api/users/{id}` with a client_credentials token from
// `{Endpoint}/oidc/token`. The token is cached until shortly before it expires. Nothing here ever
// logs, traces or stores a user id, token, secret or response body: only HTTP status codes.
public sealed class LogtoManagementClient(
  IHttpClientFactory factory,
  IOptions<LogtoUserDeletionOption> options,
  TimeProvider clock,
  ILogger<LogtoManagementClient> logger
) : ILogtoUserClient
{
  public const string HttpClientName = "LogtoUserDeletion";

  // Marks a request as untraceable. The HTTP client instrumentation exports `url.full`, which for the
  // DELETE contains the user id (see TraceService.TraceHttpRequest).
  public static readonly HttpRequestOptionsKey<bool> NoTrace = new("zinc.logto.no-trace");

  // refresh this long before the token really expires
  public static readonly TimeSpan Skew = TimeSpan.FromSeconds(60);

  private readonly SemaphoreSlim gate = new(1, 1);
  private string? token;
  private DateTimeOffset tokenExpiresAt;

  public async Task<LogtoDeleteOutcome> DeleteUser(string userId, CancellationToken ct = default)
  {
    // belt and braces with the NoTrace request option: nothing below creates an HTTP client span
    // (spans carry the URL and recorded exceptions)
    using var _ = SuppressInstrumentationScope.Begin();
    try
    {
      var o = options.Value;
      var bearer = await this.Token(o, ct);
      if (bearer.Detail != null)
        return new LogtoDeleteOutcome(false, bearer.Detail);

      var http = factory.CreateClient(HttpClientName);
      using var req = new HttpRequestMessage(
        HttpMethod.Delete,
        $"{o.BaseUrl()}/api/users/{Uri.EscapeDataString(userId)}"
      );
      req.Options.Set(NoTrace, true);
      req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer.Token);
      using var res = await http.SendAsync(req, ct);
      var code = (int)res.StatusCode;
      // 2xx and 404 (already gone) only. Redirects are not followed (see AddLogtoUserDeletionClient)
      // and every 3xx is a failure to retry.
      if (res.IsSuccessStatusCode || res.StatusCode == HttpStatusCode.NotFound)
        return new LogtoDeleteOutcome(true, $"http_{code}");

      if (res.StatusCode == HttpStatusCode.Unauthorized)
        await this.Invalidate(bearer.Token!, ct); // the token was refused: fetch a fresh one next time
      logger.LogWarning("Logto user deletion answered HTTP {Status}", code);
      return new LogtoDeleteOutcome(false, $"http_{code}");
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception e)
    {
      // only the exception TYPE: its message may carry the URL
      logger.LogWarning("Logto user deletion request failed ({Type})", e.GetType().Name);
      return new LogtoDeleteOutcome(false, e is TaskCanceledException ? "timeout" : "request_failed");
    }
  }

  // drops the cached token ONLY if it is still the one that was refused: a late 401 for token A must
  // not throw away a fresh token B that another call has cached since
  private async Task Invalidate(string refused, CancellationToken ct)
  {
    await this.gate.WaitAsync(ct);
    try
    {
      if (this.token == refused)
        this.token = null;
    }
    finally
    {
      this.gate.Release();
    }
  }

  // (Token, null) or (null, failure detail)
  private async Task<(string? Token, string? Detail)> Token(LogtoUserDeletionOption o, CancellationToken ct)
  {
    await this.gate.WaitAsync(ct);
    try
    {
      if (this.token != null && clock.GetUtcNow() < this.tokenExpiresAt)
        return (this.token, null);

      var http = factory.CreateClient(HttpClientName);
      using var req = new HttpRequestMessage(HttpMethod.Post, $"{o.BaseUrl()}/oidc/token")
      {
        Content = new FormUrlEncodedContent(
          new Dictionary<string, string>
          {
            ["grant_type"] = "client_credentials",
            ["resource"] = o.ManagementResource,
            ["scope"] = "all",
          }
        ),
      };
      req.Options.Set(NoTrace, true);
      req.Headers.Authorization = new AuthenticationHeaderValue(
        "Basic",
        Convert.ToBase64String(Encoding.UTF8.GetBytes($"{o.ClientId}:{o.ClientSecret}"))
      );
      using var res = await http.SendAsync(req, ct);
      if (!res.IsSuccessStatusCode)
      {
        logger.LogWarning("Logto token request answered HTTP {Status}", (int)res.StatusCode);
        return (null, $"token_http_{(int)res.StatusCode}");
      }

      using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
      var root = doc.RootElement;
      var t = root.TryGetProperty("access_token", out var a) ? a.GetString() : null;
      if (string.IsNullOrEmpty(t))
        return (null, "token_invalid");
      var seconds = root.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out var s) ? s : 0;
      this.token = t;
      this.tokenExpiresAt = clock.GetUtcNow().AddSeconds(seconds) - Skew;
      return (t, null);
    }
    finally
    {
      this.gate.Release();
    }
  }
}
