using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Encodings.Web;
using App.Modules.Bookings.API.V1;
using App.StartUp.Options.Auth;
using App.StartUp.Services;
using FluentAssertions;
using FluentValidation;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace UnitTest.Auth;

// ZINC-N02: route-level proof over fixture authentication. The REAL controllers,
// routes, policies and model binding run in a TestServer; only the controller
// instance (no database behind it) and the action body are replaced, by a filter
// that records what was bound and short-circuits. Reaching the filter means the
// route was selected AND authorization admitted the caller.
public class RouteFixtureTests : IAsyncLifetime
{
  private const string Issuer = "http://localhost:3001/oidc";
  private IHost host = null!;
  private HttpClient http = null!;
  private static readonly List<(string Action, IDictionary<string, object?> Args)> Reached = [];

  private sealed class FixtureAuth(
    IOptionsMonitor<AuthenticationSchemeOptions> o,
    ILoggerFactory l,
    UrlEncoder e
  ) : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
  {
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
      if (!this.Request.Headers.TryGetValue("X-Fixture-Role", out var role))
        return Task.FromResult(AuthenticateResult.NoResult());
      var id = new ClaimsIdentity(
        [new Claim(ClaimTypes.Role, role.ToString(), ClaimValueTypes.String, Issuer)],
        "Fixture"
      );
      return Task.FromResult(
        AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(id), "Fixture"))
      );
    }
  }

  // no ctor dependencies: the controller is created without running its constructor
  private sealed class BareActivator : IControllerActivator
  {
    public object Create(ControllerContext context) =>
      System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(
        context.ActionDescriptor.ControllerTypeInfo.AsType()
      );

    public void Release(ControllerContext context, object controller) { }
  }

  private sealed class StopAtAction : IActionFilter
  {
    public void OnActionExecuting(ActionExecutingContext context)
    {
      Reached.Add(
        (((ControllerActionDescriptor)context.ActionDescriptor).ActionName, new Dictionary<string, object?>(context.ActionArguments))
      );
      context.Result = new OkResult();
    }

    public void OnActionExecuted(ActionExecutedContext context) { }
  }

  public async Task InitializeAsync()
  {
    var yaml = new ConfigurationBuilder()
      .AddYamlFile(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "App", "Config", "settings.yaml"))
      .Build();
    var auth = yaml.GetSection("Auth").Get<AuthOption>()!;
    auth.Settings!.Issuer = Issuer;
    auth.Settings.Audience = "https://api.test";
    auth.Settings.RequireHttpsMetadata = false;

    this.host = await new HostBuilder()
      .ConfigureWebHost(w =>
        w.UseTestServer()
          .ConfigureServices(s =>
          {
            s.AddLogging();
            s.AddHttpContextAccessor();
            s.AddRouting();
            s.Configure<App.StartUp.Options.ErrorPortalOption>(o => o.Url = "https://errors.test");
            s.Configure<App.StartUp.Options.AppOption>(o =>
            {
              o.Landscape = "lapras";
              o.Platform = "nitrite";
              o.Service = "zinc";
              o.Module = "api";
            });
            s.AddAuthService(auth);
            s.AddAuthentication(o =>
              {
                o.DefaultAuthenticateScheme = "Fixture";
                o.DefaultChallengeScheme = "Fixture";
                o.DefaultForbidScheme = "Fixture";
              })
              .AddScheme<AuthenticationSchemeOptions, FixtureAuth>("Fixture", _ => { });
            s.AddApiVersioning();
            s.AddControllers(o => o.Filters.Add(new StopAtAction()))
              .AddApplicationPart(typeof(BookingController).Assembly);
            s.AddSingleton<IControllerActivator, BareActivator>();
            s.AddValidatorsFromAssembly(typeof(BookingController).Assembly);
          })
          .Configure(a =>
          {
            a.UseRouting();
            a.UseAuthentication();
            a.UseAuthorization();
            a.UseEndpoints(e => e.MapControllers());
          })
      )
      .StartAsync();
    this.http = this.host.GetTestClient();
  }

  public async Task DisposeAsync()
  {
    this.http.Dispose();
    await this.host.StopAsync();
    this.host.Dispose();
  }

  private async Task<HttpStatusCode> Call(HttpMethod m, string path, string? role, HttpContent? content = null)
  {
    var req = new HttpRequestMessage(m, path) { Content = content };
    if (role is not null)
      req.Headers.Add("X-Fixture-Role", role);
    return (await this.http.SendAsync(req)).StatusCode;
  }

  public static TheoryData<string, string, string> Routes =>
    new()
    {
      // method, path, the ONE role that may call it
      { "POST", "/api/v1.0/Booking/machine/revert/00000000-0000-0000-0000-000000000001", "tin" },
      { "POST", "/api/v1.0/Booking/revert/00000000-0000-0000-0000-000000000001", "admin" },
      { "GET", "/api/v1.0/Booking/machine/counts", "tin" },
      { "GET", "/api/v1.0/Booking/counts", "admin" },
      { "GET", "/api/v1.0/Booking/machine/refund", "tin" },
      { "GET", "/api/v1.0/Booking/refund", "admin" },
      { "POST", "/api/v1.0/Booking/machine/refund/00000000-0000-0000-0000-000000000001", "tin" },
      { "POST", "/api/v1.0/Booking/refund/00000000-0000-0000-0000-000000000001", "admin" },
      { "POST", "/api/v1.0/Withdrawal/machine/00000000-0000-0000-0000-000000000001/approve", "tin" },
      { "POST", "/api/v1.0/Withdrawal/00000000-0000-0000-0000-000000000001/approve", "admin" },
      { "POST", "/api/v1.0/Withdrawal/machine/00000000-0000-0000-0000-000000000001/reconcile", "tin" },
      { "POST", "/api/v1.0/Withdrawal/00000000-0000-0000-0000-000000000001/reconcile", "admin" },
      { "GET", "/api/v1.0/Withdrawal/machine", "tin" },
      { "GET", "/api/v1.0/Schedule/latest", "tin" },
    };

  [Theory]
  [MemberData(nameof(Routes))]
  public async Task Each_route_admits_exactly_one_caller_class(string method, string path, string allowed)
  {
    var other = allowed == "tin" ? "admin" : "tin";
    var m = new HttpMethod(method);

    Reached.Clear();
    (await this.Call(m, path, allowed)).Should().Be(HttpStatusCode.OK, "the right class reaches the action");
    Reached.Should().ContainSingle();

    Reached.Clear();
    (await this.Call(m, path, other)).Should().Be(HttpStatusCode.Forbidden);
    (await this.Call(m, path, null)).Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);
    Reached.Should().BeEmpty("the wrong class never reaches the action");
  }

  // the multipart completion keeps its form binding on the machine entry point
  [Fact]
  public async Task Machine_complete_binds_the_multipart_form_fields()
  {
    Reached.Clear();
    var form = new MultipartFormDataContent
    {
      { new StringContent("12.50"), "ktmbAmount" },
      { new StringContent("SGD"), "ktmbCurrency" },
    };
    var file = new ByteArrayContent([1, 2, 3]);
    file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
    form.Add(file, "file", "ticket.pdf");

    var status = await this.Call(
      HttpMethod.Post,
      // bookingNo/ticketNo travel in the query (as tin's generated client sends them),
      // the ktmb amount/currency and the file in the multipart body
      "/api/v1.0/Booking/machine/complete/00000000-0000-0000-0000-000000000001?bookingNo=BK-1&ticketNo=TK-1",
      "tin",
      form
    );

    status.Should().Be(HttpStatusCode.OK);
    var (action, args) = Reached.Should().ContainSingle().Subject;
    action.Should().Be("MachineComplete");
    args["ktmbAmount"].Should().Be(12.50m);
    args["ktmbCurrency"].Should().Be("SGD");
    args["bookingNo"].Should().Be("BK-1");
    args["ticketNo"].Should().Be("TK-1");
    args["file"].Should().NotBeNull();
  }

  [Fact]
  public async Task Machine_complete_rejects_the_admin_class_before_binding()
  {
    Reached.Clear();
    var form = new MultipartFormDataContent { { new StringContent("1"), "ktmbAmount" } };
    (await this.Call(HttpMethod.Post, "/api/v1.0/Booking/machine/complete/00000000-0000-0000-0000-000000000001", "admin", form))
      .Should().Be(HttpStatusCode.Forbidden);
    Reached.Should().BeEmpty();
  }
}
