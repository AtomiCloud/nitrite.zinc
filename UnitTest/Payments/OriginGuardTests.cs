using System.Net;
using App.StartUp.Services;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace UnitTest.Payments;

// ZINC-03: the actual payment transport cannot leave the approved origin
public class OriginGuardTests
{
  private sealed class Recorder(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
  {
    public List<Uri> Seen { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
      this.Seen.Add(request.RequestUri!);
      return Task.FromResult(answer(request));
    }
  }

  private static (HttpClient, Recorder) Client(Func<HttpRequestMessage, HttpResponseMessage> answer, string approved)
  {
    var inner = new Recorder(answer);
    var guard = new OriginGuardHandler(new Uri(approved)) { InnerHandler = inner };
    return (new HttpClient(guard) { BaseAddress = new Uri(approved) }, inner);
  }

  [Fact]
  public async Task A_request_to_the_approved_origin_passes()
  {
    var (c, inner) = Client(_ => new HttpResponseMessage(HttpStatusCode.OK), "http://127.0.0.1:9988");
    (await c.GetAsync("api/v1/x")).StatusCode.Should().Be(HttpStatusCode.OK);
    inner.Seen.Should().ContainSingle();
  }

  [Theory]
  [InlineData("https://api.airwallex.com/api/v1/x")]
  [InlineData("http://127.0.0.1:9989/api/v1/x")]
  [InlineData("http://evil.test/x")]
  public async Task A_request_to_another_origin_never_reaches_the_network(string url)
  {
    var (c, inner) = Client(_ => new HttpResponseMessage(HttpStatusCode.OK), "http://127.0.0.1:9988");
    var act = () => c.GetAsync(url);
    await act.Should().ThrowAsync<HttpRequestException>();
    inner.Seen.Should().BeEmpty();
  }

  [Fact]
  public async Task A_redirect_off_origin_is_refused_not_followed()
  {
    var (c, inner) = Client(
      _ =>
      {
        var r = new HttpResponseMessage(HttpStatusCode.Found);
        r.Headers.Location = new Uri("https://api.airwallex.com/api/v1/x");
        return r;
      },
      "http://127.0.0.1:9988"
    );
    var act = () => c.GetAsync("api/v1/x");
    await act.Should().ThrowAsync<HttpRequestException>().WithMessage("*redirect*");
    inner.Seen.Should().ContainSingle("only the approved origin was ever contacted");
  }
}

// the real wired client (HttpClientService) over a real local socket
public class WiredAirwallexClientTests
{
  private static int FreePort()
  {
    var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
    l.Start();
    var p = ((IPEndPoint)l.LocalEndpoint).Port;
    l.Stop();
    return p;
  }

  [Fact]
  public async Task The_registered_Airwallex_client_does_not_follow_a_redirect_to_another_origin()
  {
    var a = FreePort();
    var b = FreePort();
    var hitB = 0;
    using var la = new HttpListener();
    using var lb = new HttpListener();
    la.Prefixes.Add($"http://127.0.0.1:{a}/");
    lb.Prefixes.Add($"http://127.0.0.1:{b}/");
    la.Start();
    lb.Start();
    _ = Task.Run(async () =>
    {
      var ctx = await la.GetContextAsync();
      ctx.Response.StatusCode = 302;
      ctx.Response.RedirectLocation = $"http://127.0.0.1:{b}/stolen";
      ctx.Response.Close();
    });
    _ = Task.Run(async () =>
    {
      var ctx = await lb.GetContextAsync();
      Interlocked.Increment(ref hitB);
      ctx.Response.Close();
    });

    var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
    App.StartUp.Services.HttpClientService.AddHttpClientService(
      services,
      new Dictionary<string, App.StartUp.Options.HttpClientOption>
      {
        ["Airwallex"] = new() { BaseAddress = $"http://127.0.0.1:{a}", Timeout = 5 },
      }
    );
    using var sp = services.BuildServiceProvider();
    var client = sp.GetRequiredService<IHttpClientFactory>().CreateClient("Airwallex");

    var act = () => client.GetAsync("api/v1/anything");
    await act.Should().ThrowAsync<HttpRequestException>();
    await Task.Delay(200);
    hitB.Should().Be(0, "the redirect target was never contacted");
  }
}
