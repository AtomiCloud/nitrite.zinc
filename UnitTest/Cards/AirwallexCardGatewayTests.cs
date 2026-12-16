using System.Net;
using System.Text;
using App.Modules.Cards.Data;
using App.Modules.Payments.Airwallex;
using CSharp_Result;
using Domain.Card;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace UnitTest.Cards;

// ICardGateway over the Airwallex client: consent mapping and "never a raw HTTP error"
public class AirwallexCardGatewayTests
{
  private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
  {
    public readonly List<string> Calls = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken c)
    {
      this.Calls.Add($"{r.Method} {r.RequestUri!.PathAndQuery}");
      return Task.FromResult(answer(r));
    }
  }

  private sealed class Factory(HttpMessageHandler h) : IHttpClientFactory
  {
    public HttpClient CreateClient(string name) =>
      new(h, false) { BaseAddress = new Uri("https://gateway.test/") };
  }

  private sealed class Auth : IGatewayAuthenticator
  {
    public Task<Result<string>> GetToken() => Task.FromResult("tok".ToResult());
  }

  private static HttpResponseMessage Json(string body, HttpStatusCode s = HttpStatusCode.OK) =>
    new(s) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

  private static (AirwallexCardGateway g, Handler h) Make(Func<HttpRequestMessage, HttpResponseMessage> f)
  {
    var h = new Handler(f);
    return (new AirwallexCardGateway(new AirWallexClient(new Factory(h), new Auth(), NullLogger<AirWallexClient>.Instance)), h);
  }

  [Fact]
  public async Task GetConsentMapsTheVerifiedCard()
  {
    // Arrange
    var (g, _) = Make(_ =>
      Json(
        """
        {"id":"cst_1","customer_id":"cus_1","status":"VERIFIED","three_ds_result":"AUTHENTICATED",
         "payment_method":{"id":"mtd_1","type":"card","card":{"brand":"visa","last4":"4242","expiry_month":"12","expiry_year":"2030"}}}
        """
      )
    );

    // Act
    var v = (await g.GetConsent("cst_1")).SuccessOrDefault()!;

    // Assert
    v.IsVerified.Should().BeTrue();
    v.CustomerId.Should().Be("cus_1");
    v.PaymentMethodId.Should().Be("mtd_1");
    v.Brand.Should().Be("visa");
    v.Last4.Should().Be("4242");
    v.ExpMonth.Should().Be(12);
    v.ExpYear.Should().Be(2030);
    v.ThreeDsResult.Should().Be("AUTHENTICATED");
  }

  [Fact]
  public async Task AMissingConsentIsNullNotAnError()
  {
    // Arrange
    var (g, _) = Make(_ => Json("""{"code":"resource_not_found","message":"no"}""", HttpStatusCode.NotFound));
    // Act
    var r = await g.GetConsent("cst_missing");
    // Assert
    r.IsSuccess().Should().BeTrue();
    r.SuccessOrDefault().Should().BeNull();
  }

  [Fact]
  public async Task GatewayFailuresBecomeUnavailableNeverRawErrors()
  {
    // Arrange
    var (g, _) = Make(_ => Json("boom", HttpStatusCode.InternalServerError));

    // Act
    foreach (var failed in new[]
    {
      (await g.EnsureCustomer("u1")).FailureOrDefault(),
      (await g.CreateClientSecret("cus_1")).FailureOrDefault(),
      (await g.GetConsent("cst_1")).FailureOrDefault(),
      (await g.DisableConsent("cst_1", "ssd_1")).FailureOrDefault(),
    })
    {
      // Assert
      var e = failed.Should().BeOfType<CardOperationException>().Subject;
      e.Kind.Should().Be(CardFailureKind.Unavailable);
      e.Code.Should().Be(CardCodes.GatewayUnavailable);
    }
  }

  [Fact]
  public async Task CustomerAndSecretComeFromTheGateway()
  {
    // Arrange
    var (g, h) = Make(r =>
      r.RequestUri!.AbsolutePath.EndsWith("generate_client_secret")
        ? Json("""{"client_secret":"sek_1"}""")
        : Json("""{"id":"cus_9","merchant_customer_id":"u1"}""")
    );

    // Act
    (await g.EnsureCustomer("u1")).SuccessOrDefault().Should().Be("cus_9");
    (await g.CreateClientSecret("cus_9")).SuccessOrDefault().Should().Be("sek_1");
    // Assert
    h.Calls.Should().Contain(c => c.Contains("customers/create"));
  }

  [Fact]
  public void ExpiryThatIsNotANumberIsNull()
  {
    // Act
    var v = new AirwallexPaymentConsentRes
    {
      Id = "c",
      Status = "VERIFIED",
      PaymentMethod = new AirwallexConsentPaymentMethod
      {
        Card = new AirwallexCardCard { ExpiryMonth = "xx", ExpiryYear = null },
      },
    }.ToView();
    // Assert
    v.ExpMonth.Should().BeNull();
    v.ExpYear.Should().BeNull();
  }
}
