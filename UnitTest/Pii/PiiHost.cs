using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using App.Modules.Bookings.API.V1;
using App.Modules.Pii;
using App.StartUp.Options;
using App.StartUp.Options.Auth;
using App.StartUp.Services;
using FluentValidation;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace UnitTest.Pii;

// The REAL pipeline for PII proofs: the real controllers (routes, auth
// policies, model binding, validators, JSON), the real PiiMaskingFilter, and
// the real authorization policies — with only the data services replaced by
// stubs. A request is sent as a given caller (sub + roles); the JSON that comes
// back is what a browser would receive.
internal sealed class PiiHost : IAsyncDisposable
{
  public const string Issuer = "http://localhost:3001/oidc";

  private readonly IHost host;
  private readonly HttpClient http;

  private PiiHost(IHost host)
  {
    this.host = host;
    this.http = host.GetTestClient();
  }

  public static Task<PiiHost> Start(params object[] services) => StartWithConfiguration(null, services);

  public static async Task<PiiHost> StartWithConfiguration(Action<IServiceCollection>? configure, params object[] services)
  {
    var yaml = new ConfigurationBuilder()
      .AddYamlFile(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "App", "Config", "settings.yaml"))
      .Build();
    var auth = yaml.GetSection("Auth").Get<AuthOption>()!;
    auth.Settings!.Issuer = Issuer;
    auth.Settings.Audience = "https://api.test";
    auth.Settings.RequireHttpsMetadata = false;

    var built = await new HostBuilder()
      .ConfigureWebHost(w =>
        w.UseTestServer()
          .ConfigureServices(s =>
          {
            s.AddLogging();
            s.AddHttpContextAccessor();
            s.AddRouting();
            s.AddOptions();
            var portal = new ErrorPortalOption { Url = "https://errors.test" };
            var app = new AppOption
            {
              Landscape = "lapras",
              Platform = "nitrite",
              Service = "zinc",
              Module = "api",
            };
            s.Configure<ErrorPortalOption>(o => o.Url = portal.Url);
            s.Configure<AppOption>(o =>
            {
              o.Landscape = app.Landscape;
              o.Platform = app.Platform;
              o.Service = app.Service;
              o.Module = app.Module;
            });
            s.AddProblemDetailsService(portal, app);
            s.Configure<AuthOption>(o => o.Settings = auth.Settings);
            s.AddAuthService(auth);
            s.AddAuthentication(o =>
              {
                o.DefaultAuthenticateScheme = "Fixture";
                o.DefaultChallengeScheme = "Fixture";
                o.DefaultForbidScheme = "Fixture";
              })
              .AddScheme<AuthenticationSchemeOptions, FixtureAuth>("Fixture", _ => { });
            s.AddApiVersioning();
            s.AddControllers(o => o.Filters.Add<PiiMaskingFilter>())
              .AddApplicationPart(typeof(BookingController).Assembly);
            s.AddValidatorsFromAssembly(typeof(BookingController).Assembly);
            s.AddScoped<IPiiViewer, PiiViewer>();
            if (services.OfType<Domain.Pii.IPiiRevealService>().FirstOrDefault() is { } reveal)
              s.AddSingleton(reveal);
            if (services.OfType<Domain.Pii.IPiiScopedAccessService>().FirstOrDefault() is { } scopedAccess)
              s.AddSingleton(scopedAccess);
            s.AddSingleton<IControllerActivator>(sp => new StubActivator(sp, services));
            configure?.Invoke(s);
          })
          .Configure(a =>
          {
            a.UseExceptionHandler();
            a.UseRouting();
            a.UseAuthentication();
            a.UseAuthorization();
            a.UseEndpoints(e => e.MapControllers());
          })
      )
      .StartAsync();
    return new PiiHost(built);
  }

  // Sends the request as `sub` holding `roles` (comma separated, may be empty).
  public async Task<(int Status, JsonElement Body, string Raw, HttpResponseMessage Response)> Send(
    HttpMethod method,
    string path,
    string? sub,
    string roles,
    object? json = null
  )
  {
    var req = new HttpRequestMessage(method, path);
    if (sub != null)
      req.Headers.Add("X-Fixture-Sub", sub);
    if (sub != null)
      req.Headers.Add("X-Fixture-Roles", roles);
    if (json != null)
      req.Content = JsonContent.Create(json);
    var res = await this.http.SendAsync(req);
    var raw = await res.Content.ReadAsStringAsync();
    JsonElement body = default;
    if (raw.StartsWith('{') || raw.StartsWith('['))
      body = JsonDocument.Parse(raw).RootElement.Clone();
    return ((int)res.StatusCode, body, raw, res);
  }

  // multipart upload of a tiny file (ticket repair)
  public async Task<(int Status, JsonElement Body, string Raw, HttpResponseMessage Response)> SendForm(
    string path,
    string? sub,
    string roles,
    IDictionary<string, string>? fields = null,
    bool withFile = true
  )
  {
    var req = new HttpRequestMessage(HttpMethod.Post, path);
    if (sub != null)
    {
      req.Headers.Add("X-Fixture-Sub", sub);
      req.Headers.Add("X-Fixture-Roles", roles);
    }
    var form = new MultipartFormDataContent();
    if (withFile)
      form.Add(new ByteArrayContent([1, 2, 3]), "file", "ticket.pdf");
    foreach (var (k, v) in fields ?? new Dictionary<string, string>())
      form.Add(new StringContent(v), k);
    req.Content = form;
    var res = await this.http.SendAsync(req);
    var raw = await res.Content.ReadAsStringAsync();
    JsonElement body = default;
    if (raw.StartsWith('{') || raw.StartsWith('['))
      body = JsonDocument.Parse(raw).RootElement.Clone();
    return ((int)res.StatusCode, body, raw, res);
  }

  // a POST with a hand-written (possibly malformed) JSON body
  public async Task<(int Status, JsonElement Body, string Raw, HttpResponseMessage Response)> SendRaw(
    string path,
    string? sub,
    string roles,
    string body
  )
  {
    var req = new HttpRequestMessage(HttpMethod.Post, path)
    {
      Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
    };
    if (sub != null)
    {
      req.Headers.Add("X-Fixture-Sub", sub);
      req.Headers.Add("X-Fixture-Roles", roles);
    }
    var res = await this.http.SendAsync(req);
    var raw = await res.Content.ReadAsStringAsync();
    JsonElement parsed = default;
    if (raw.StartsWith('{') || raw.StartsWith('['))
      parsed = JsonDocument.Parse(raw).RootElement.Clone();
    return ((int)res.StatusCode, parsed, raw, res);
  }

  public Task<(int Status, JsonElement Body, string Raw, HttpResponseMessage Response)> Get(
    string path,
    string? sub,
    string roles
  ) => this.Send(HttpMethod.Get, path, sub, roles);

  public async ValueTask DisposeAsync()
  {
    this.http.Dispose();
    await this.host.StopAsync();
    this.host.Dispose();
  }

  private sealed class FixtureAuth(
    IOptionsMonitor<AuthenticationSchemeOptions> o,
    ILoggerFactory l,
    UrlEncoder e
  ) : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
  {
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
      if (!this.Request.Headers.TryGetValue("X-Fixture-Sub", out var sub))
        return Task.FromResult(AuthenticateResult.NoResult());
      var claims = new List<Claim> { new(ClaimTypes.Name, sub.ToString()) };
      var roles = this.Request.Headers["X-Fixture-Roles"].ToString();
      foreach (var role in roles.Split(',', StringSplitOptions.RemoveEmptyEntries))
        claims.Add(new Claim(ClaimTypes.Role, role.Trim(), ClaimValueTypes.String, Issuer));
      var id = new ClaimsIdentity(claims, "Fixture");
      return Task.FromResult(
        AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(id), "Fixture"))
      );
    }
  }

  // Builds the controller from DI + the supplied stubs by constructor parameter
  // type; any dependency the test did not supply is null (the action under test
  // must not need it).
  private sealed class StubActivator(IServiceProvider sp, object[] stubs) : IControllerActivator
  {
    public object Create(Microsoft.AspNetCore.Mvc.ControllerContext context)
    {
      var type = context.ActionDescriptor.ControllerTypeInfo.AsType();
      var ctor = type.GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
      // a stub may be a factory (sp => object) so tests can build REAL
      // services (enrichers, exporter) on top of the per-request viewer
      var scope = context.HttpContext.RequestServices;
      var built = stubs.Select(s => s is Func<IServiceProvider, object> f ? f(scope) : s).ToArray();
      var args = ctor
        .GetParameters()
        .Select(p =>
          built.FirstOrDefault(s => p.ParameterType.IsInstanceOfType(s))
          ?? scope.GetService(p.ParameterType)
        )
        .ToArray();
      return ctor.Invoke(args);
    }

    public void Release(Microsoft.AspNetCore.Mvc.ControllerContext context, object controller) { }
  }
}
