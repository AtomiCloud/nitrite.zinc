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
        {"id":"cst_1","customer_id":"cus_1","status":"VERIFIED",
         "payment_method":{"id":"mtd_1","type":"card","card":{"brand":"visa","last4":"4242","expiry_month":"12","expiry_year":"2030"}}}
        """
      )
    );

    // Act: no initial payment intent on the consent, so there is nothing to read the 3DS outcome from
    var v = (await g.GetConsent("cst_1")).SuccessOrDefault()!;

    // Assert
    v.IsVerified.Should().BeTrue();
    v.CustomerId.Should().Be("cus_1");
    v.PaymentMethodId.Should().Be("mtd_1");
    v.Brand.Should().Be("visa");
    v.Last4.Should().Be("4242");
    v.ExpMonth.Should().Be(12);
    v.ExpYear.Should().Be(2030);
    v.ThreeDsResult.Should().BeNull("the consent itself carries no 3DS outcome");
  }

  // ---- the 3DS outcome lives on the consent's initial payment attempt ----

  // a VERIFIED consent exactly as the sandbox returned it (redacted): NO three_ds_result, an initial payment intent
  private const string RealConsent = """
    {"id":"cst_sgpvffs4jhp5bacnxx2","request_id":"70b92e32-7841-4f2d-84ac-655b035dcd39","customer_id":"cus_sgpv8r6svhp5b84rcvh",
     "payment_method":{"type":"card","id":"mtd_sgpv8r6svhp5bacqeql","card":{"expiry_month":"12","expiry_year":"2030","name":"Card Test","bin":"40355010","last4":"0008","brand":"visa","issuer_country_code":"US","card_type":"DEBIT","issuer_name":"SOCIETE GENERALE S.A.","is_commercial":false}},
     "initial_payment_intent_id":"int_sgpv8r6svhp5bactdzs_acnxx2","next_triggered_by":"merchant","merchant_trigger_reason":"unscheduled",
     "metadata":{"setup_ref":"e143e1c104072b70f39a7440f64355bc"},"status":"VERIFIED","created_at":"2026-12-16T23:23:22+0000",
     "updated_at":"2026-12-16T23:23:23+0000","mandate":{"payment_amount_type":"VARIABLE"},"purpose":"recurring","has_airi_context":false}
    """;

  // the initial intent as the sandbox returned it when 3DS did NOT run (redacted): ds_data holds only a retry counter
  private const string RealIntentWithout3ds = """
    {"id":"int_sgpv8r6svhp5bactdzs_acnxx2","amount":1,"currency":"SGD","status":"CANCELLED","customer_id":"cus_sgpv8r6svhp5b84rcvh",
     "latest_payment_attempt":{"id":"att_sgpv8r6svhp5bactuyz_acnxx2","amount":1,"currency":"SGD","status":"CANCELLED",
      "provider_original_response_code":"00","provider_original_response_description":"Authorized successfully","captured_amount":0,
      "authentication_data":{"ds_data":{"retry_count_for_auth_decline":0},"fraud_data":{"action":"ACCEPT","score":"0","risk_factors":[]},
       "avs_result":"not_attempted","account_name_verification_result":{"status":"NOT_PERFORMED"}}}}
    """;

  // a fully authenticated attempt, with the ds_data names and values of Airwallex's payment attempt reference
  private static string IntentWith(string dsData) =>
    """
    {"id":"int_sgpv8r6svhp5bactdzs_acnxx2","amount":1,"currency":"SGD","status":"CANCELLED",
     "latest_payment_attempt":{"id":"att_1","status":"CANCELLED","authentication_data":{"authentication_type":"3ds","ds_data":DS_DATA}}}
    """.Replace("DS_DATA", dsData);

  private static (AirwallexCardGateway g, Handler h) Sandbox(string intent) =>
    Make(r => r.RequestUri!.AbsolutePath.Contains("payment_consents") ? Json(RealConsent) : Json(intent));

  [Fact]
  public async Task TheRealSandboxConsentWithoutAThreeDsRunHasNoThreeDsOutcome()
  {
    var (g, h) = Sandbox(RealIntentWithout3ds);

    var v = (await g.GetConsent("cst_sgpvffs4jhp5bacnxx2")).SuccessOrDefault()!;

    v.IsVerified.Should().BeTrue();
    v.ThreeDsResult.Should().BeNull("ds_data carries only a retry counter: 3DS never ran");
    v.NextTriggeredBy.Should().Be("merchant");
    v.SetupRef.Should().Be("e143e1c104072b70f39a7440f64355bc");
    h.Calls.Should().Equal(
      "GET /api/v1/pa/payment_consents/cst_sgpvffs4jhp5bacnxx2",
      "GET /api/v1/pa/payment_intents/int_sgpv8r6svhp5bactdzs_acnxx2"
    );
  }

  [Theory]
  [InlineData("""{"version":"2.2.0","eci":"05","enrolled":"Y","frictionless":"N","pa_res_status":"Y","liability_shift_indicator":"Y","cavv":"AAABCZIhcQAAAABZlyFxAAAAAAA="}""", "Y")]
  [InlineData("""{"version":"2.1.0","eci":"05","enrolled":"Y","frictionless":"Y","pa_res_status":"Y"}""", "Y")]
  [InlineData("""{"eci":"06","enrolled":"Y","pa_res_status":"A"}""", "A")]
  [InlineData("""{"eci":"05"}""", "Y")]
  [InlineData("""{"eci":"02"}""", "Y")]
  [InlineData("""{"eci":"06"}""", "A")]
  [InlineData("""{"eci":"01"}""", "A")]
  [InlineData("""{"eci":"05","pa_res_status":"N"}""", "N")]
  [InlineData("""{"pa_res_status":"R"}""", "R")]
  [InlineData("""{"pa_res_status":"U"}""", "U")]
  [InlineData("""{"eci":"00"}""", "N")]
  [InlineData("""{"eci":"07"}""", null)]
  [InlineData("""{}""", null)]
  [InlineData("""{"eci":5}""", null)]
  [InlineData("""{"retry_count_for_auth_decline":0}""", null)]
  public async Task TheOutcomeIsTheEmvStatusOfTheInitialAttempt(string dsData, string? expected)
  {
    var (g, _) = Sandbox(IntentWith(dsData));

    var v = (await g.GetConsent("cst_1")).SuccessOrDefault()!;

    v.ThreeDsResult.Should().Be(expected);
  }

  [Fact]
  public async Task AnUnreadableInitialIntentIsADependencyFailureNotARejection()
  {
    var (g, _) = Make(r => r.RequestUri!.AbsolutePath.Contains("payment_consents") ? Json(RealConsent) : Json("{}", HttpStatusCode.InternalServerError));

    var r = await g.GetConsent("cst_1");

    r.IsFailure().Should().BeTrue("the browser retries; the card is not rejected for a gateway hiccup");
  }

  [Fact]
  public async Task WhenThreeDsIsNotRequiredTheInitialIntentIsNeverRead()
  {
    var (g, h) = Sandbox(RealIntentWithout3ds);

    var v = (await g.GetConsent("cst_1", read3ds: false)).SuccessOrDefault()!;

    v.IsVerified.Should().BeTrue();
    h.Calls.Should().ContainSingle();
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
      (await g.CreateSetupIntent("cus_1", "ref1", "SGD")).FailureOrDefault(),
      (await g.GetSetupIntent("int_1", "cus_1")).FailureOrDefault(),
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
  public async Task CancelSetupIntentCallsTheCancelRouteAndNeedsTheIntentToSayCancelled()
  {
    // Arrange
    var (ok, h) = Make(_ => Json("""{"id":"int_1","status":"CANCELLED","amount":0}"""));
    var (stillOpen, _) = Make(_ => Json("""{"id":"int_1","status":"REQUIRES_PAYMENT_METHOD","amount":0}"""));
    var (otherIntent, _) = Make(_ => Json("""{"id":"int_other","status":"CANCELLED","amount":0}"""));
    var (refused, _) = Make(_ =>
      Json("""{"code":"invalid_status_for_operation","message":"The PaymentIntent status SUCCEEDED is invalid for operation cancel."}""", HttpStatusCode.BadRequest)
    );

    // Act & Assert
    (await ok.CancelSetupIntent("int_1")).IsSuccess().Should().BeTrue();
    h.Calls.Should().Contain("POST /api/v1/pa/payment_intents/int_1/cancel");
    // a 2xx that does not say CANCELLED for THIS intent is not a cancel
    (await stillOpen.CancelSetupIntent("int_1")).IsFailure().Should().BeTrue();
    (await otherIntent.CancelSetupIntent("int_1")).IsFailure().Should().BeTrue();
    // an intent a card was already tried on cannot be cancelled
    (await refused.CancelSetupIntent("int_1")).FailureOrDefault().Should().BeOfType<CardOperationException>();
  }

  [Fact]
  public async Task CustomerComesFromTheGateway()
  {
    // Arrange
    var (g, h) = Make(_ => Json("""{"id":"cus_9","merchant_customer_id":"u1"}"""));

    // Act
    (await g.EnsureCustomer("u1")).SuccessOrDefault().Should().Be("cus_9");
    // Assert
    h.Calls.Should().Contain(c => c.Contains("customers/create"));
  }

  [Fact]
  public async Task TheSetupIntentIsAmountZeroWithTheSetupRefAndForced3Ds()
  {
    // Arrange
    string? sent = null;
    var (g, _) = Make(r =>
    {
      sent = r.Content!.ReadAsStringAsync().Result;
      return Json("""{"id":"int_9","amount":0,"status":"REQUIRES_PAYMENT_METHOD","client_secret":"cs_9"}""", HttpStatusCode.Created);
    });
    // Act
    var made = (await g.CreateSetupIntent("cus_9", "abc123", "SGD")).SuccessOrDefault()!;
    // Assert
    made.Id.Should().Be("int_9");
    made.ClientSecret.Should().Be("cs_9");
    var body = System.Text.Json.JsonDocument.Parse(sent!).RootElement;
    body.GetProperty("amount").GetDecimal().Should().Be(0m);
    body.GetProperty("customer_id").GetString().Should().Be("cus_9");
    body.GetProperty("request_id").GetString().Should().Be("ssi_abc123");
    body.GetProperty("metadata").GetProperty("setup_ref").GetString().Should().Be("abc123");
    var card = body.GetProperty("payment_method_options").GetProperty("card");
    card.GetProperty("three_ds_action").GetString().Should().Be("FORCE_3DS");
    // nothing to capture on an amount-0 intent: auto_capture is not sent at all
    card.TryGetProperty("auto_capture", out _).Should().BeFalse();
  }

  [Fact]
  public async Task AnIntentWithoutASecretOrIdIsUnavailableNotAHostedPageThatCannotOpen()
  {
    var (g, _) = Make(_ => Json("""{"id":"int_9","amount":0,"status":"REQUIRES_PAYMENT_METHOD"}""", HttpStatusCode.Created));
    (await g.CreateSetupIntent("cus_9", "abc", "SGD")).FailureOrDefault().Should().BeOfType<CardOperationException>().Which.Kind.Should().Be(CardFailureKind.Unavailable);
  }

  [Theory]
  [InlineData("""{"id":"int_1","amount":0,"status":"REQUIRES_PAYMENT_METHOD","customer_id":"cus_1"}""", false)]
  [InlineData("""{"id":"int_1","amount":0,"status":"REQUIRES_PAYMENT_METHOD","customer_id":"cus_1","latest_payment_attempt":{"id":"att_1","status":"FAILED"}}""", true)]
  [InlineData("""{"id":"int_1","amount":0,"status":"REQUIRES_CUSTOMER_ACTION","customer_id":"cus_1"}""", true)]
  [InlineData("""{"id":"int_1","amount":0,"status":"SUCCEEDED","customer_id":"cus_1","payment_consent_id":"cst_a"}""", true)]
  // cancelled before any card was typed is the one terminal state with no attempt; cancelled after one is an attempt
  [InlineData("""{"id":"int_1","amount":0,"status":"CANCELLED","customer_id":"cus_1"}""", false)]
  [InlineData("""{"id":"int_1","amount":0,"status":"CANCELLED","customer_id":"cus_1","latest_payment_attempt":{"id":"att_1","status":"CANCELLED"}}""", true)]
  public async Task ASetupIntentReportsWhetherACardWasEverTriedOnIt(string body, bool attempted)
  {
    var (g, _) = Make(_ => Json(body));
    (await g.GetSetupIntent("int_1", "cus_1")).SuccessOrDefault()!.HasAttempt.Should().Be(attempted);
  }

  [Fact]
  public async Task TheConsentOfASucceededSetupIntentIsReadFromTheIntentOrTheAttemptOrTheConsentList()
  {
    // from the intent
    var (g1, _) = Make(_ => Json("""{"id":"int_1","amount":0,"status":"SUCCEEDED","customer_id":"cus_1","metadata":{"setup_ref":"r1"},"payment_consent_id":"cst_a"}"""));
    var v1 = (await g1.GetSetupIntent("int_1", "cus_1")).SuccessOrDefault()!;
    v1.ConsentId.Should().Be("cst_a");
    v1.SetupRef.Should().Be("r1");
    v1.CustomerId.Should().Be("cus_1");
    v1.Succeeded.Should().BeTrue();
    v1.Amount.Should().Be(0m);

    // from the latest attempt
    var (g2, _) = Make(_ => Json("""{"id":"int_1","amount":0,"status":"SUCCEEDED","customer_id":"cus_1","latest_payment_attempt":{"payment_consent_id":"cst_b"}}"""));
    (await g2.GetSetupIntent("int_1", "cus_1")).SuccessOrDefault()!.ConsentId.Should().Be("cst_b");

    // from the customer's consents: the one whose initial intent is THIS intent (never another)
    var (g3, h3) = Make(r =>
      r.RequestUri!.AbsolutePath.EndsWith("payment_consents")
        ? Json("""{"items":[{"id":"cst_x","initial_payment_intent_id":"int_other"},{"id":"cst_c","initial_payment_intent_id":"int_1"}]}""")
        : Json("""{"id":"int_1","amount":0,"status":"SUCCEEDED","customer_id":"cus_1"}""")
    );
    (await g3.GetSetupIntent("int_1", "cus_1")).SuccessOrDefault()!.ConsentId.Should().Be("cst_c");
    h3.Calls.Should().Contain(c => c.Contains("payment_consents?customer_id=cus_1"));

    // found on a LATER page of the customer's consents
    var (g3b, h3b) = Make(r =>
      r.RequestUri!.AbsolutePath.EndsWith("payment_consents")
        ? Json(
          r.RequestUri.Query.Contains("page_num=0")
            ? """{"has_more":true,"items":[{"id":"cst_x","initial_payment_intent_id":"int_other"}]}"""
            : """{"has_more":false,"items":[{"id":"cst_d","initial_payment_intent_id":"int_1"}]}"""
        )
        : Json("""{"id":"int_1","amount":0,"status":"SUCCEEDED","customer_id":"cus_1"}""")
    );
    (await g3b.GetSetupIntent("int_1", "cus_1")).SuccessOrDefault()!.ConsentId.Should().Be("cst_d");
    h3b.Calls.Count(c => c.Contains("payment_consents?")).Should().Be(2);

    // not named, not listed -> no consent (never "the newest")
    var (g4, _) = Make(r =>
      r.RequestUri!.AbsolutePath.EndsWith("payment_consents")
        ? Json("""{"items":[{"id":"cst_x","initial_payment_intent_id":"int_other"}]}""")
        : Json("""{"id":"int_1","amount":0,"status":"SUCCEEDED","customer_id":"cus_1"}""")
    );
    (await g4.GetSetupIntent("int_1", "cus_1")).SuccessOrDefault()!.ConsentId.Should().BeNull();

    // a missing intent is null, not an error
    var (g5, _) = Make(_ => Json("""{"code":"resource_not_found"}""", HttpStatusCode.NotFound));
    (await g5.GetSetupIntent("int_none", "cus_1")).SuccessOrDefault().Should().BeNull();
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
