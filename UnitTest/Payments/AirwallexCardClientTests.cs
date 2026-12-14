using System.Net;
using System.Text;
using System.Text.Json;
using App.Modules.Payments.Airwallex;
using CSharp_Result;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace UnitTest.Payments;

// Client.Cards.cs: the card-on-file calls, against an in-process stub handler
// (no network). A decline must be distinguishable from an unknown outcome.
public class AirwallexCardClientTests
{
  private sealed record Seen(HttpMethod Method, string PathAndQuery, string? Auth, string Body);

  private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> answer)
    : HttpMessageHandler
  {
    public List<Seen> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(
      HttpRequestMessage request,
      CancellationToken cancellationToken
    )
    {
      cancellationToken.ThrowIfCancellationRequested();
      var body = request.Content is null
        ? ""
        : await request.Content.ReadAsStringAsync(cancellationToken);
      this.Requests.Add(
        new Seen(
          request.Method,
          request.RequestUri!.PathAndQuery,
          request.Headers.Authorization?.ToString(),
          body
        )
      );
      return answer(request);
    }
  }

  private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
  {
    public HttpClient CreateClient(string name) =>
      new(handler, disposeHandler: false) { BaseAddress = new Uri("https://gateway.test/") };
  }

  private sealed class StubAuthenticator : IGatewayAuthenticator
  {
    public Task<Result<string>> GetToken() => Task.FromResult("tok".ToResult());
  }

  private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
    new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

  private static AirWallexClient Client(StubHandler h) =>
    new(new StubFactory(h), new StubAuthenticator(), NullLogger<AirWallexClient>.Instance);

  private static AirwallexCardApiException Failure<T>(Result<T> r) =>
    r.IsFailure()
      ? (AirwallexCardApiException)r.FailureOrDefault()!
      : throw new Xunit.Sdk.XunitException("expected failure");

  // ---- customers ----

  [Fact]
  public async Task ListCustomers_gets_by_merchant_customer_id_with_bearer_token()
  {
    var h = new StubHandler(_ =>
      Json("""{"items":[{"id":"cus_1","merchant_customer_id":"sub/1 x"}]}""")
    );
    var r = await Client(h).ListCustomers("sub/1 x");
    r.SuccessOrDefault()!.Items.Single().Id.Should().Be("cus_1");
    h.Requests.Single()
      .Should()
      .BeEquivalentTo(
        new Seen(
          HttpMethod.Get,
          "/api/v1/pa/customers?merchant_customer_id=sub%2F1%20x",
          "Bearer tok",
          ""
        )
      );
  }

  [Fact]
  public async Task CreateCustomer_posts_request_and_merchant_ids()
  {
    var h = new StubHandler(_ =>
      Json("""{"id":"cus_9","merchant_customer_id":"sub-9"}""", HttpStatusCode.Created)
    );
    var r = await Client(h)
      .CreateCustomer(
        new AirwallexCreateCustomerReq { RequestId = "r1", MerchantCustomerId = "sub-9" }
      );
    r.SuccessOrDefault()!.Id.Should().Be("cus_9");
    var s = h.Requests.Single();
    s.Method.Should().Be(HttpMethod.Post);
    s.PathAndQuery.Should().Be("/api/v1/pa/customers/create");
    var body = JsonDocument.Parse(s.Body).RootElement;
    body.GetProperty("request_id").GetString().Should().Be("r1");
    body.GetProperty("merchant_customer_id").GetString().Should().Be("sub-9");
  }

  [Fact]
  public async Task GenerateCustomerClientSecret_is_a_get_on_the_customer()
  {
    var h = new StubHandler(_ => Json("""{"client_secret":"cs_abc","expired_time":"t"}"""));
    var r = await Client(h).GenerateCustomerClientSecret("cus_1");
    r.SuccessOrDefault()!.ClientSecret.Should().Be("cs_abc");
    h.Requests.Single().Method.Should().Be(HttpMethod.Get);
    h.Requests.Single()
      .PathAndQuery.Should()
      .Be("/api/v1/pa/customers/cus_1/generate_client_secret");
  }

  // ---- consents ----

  [Fact]
  public async Task GetPaymentConsent_maps_the_card_and_state()
  {
    var h = new StubHandler(_ =>
      Json(
        """
        {"id":"cst_1","customer_id":"cus_1","status":"VERIFIED","next_triggered_by":"merchant",
         "merchant_trigger_reason":"unscheduled","three_ds_result":"AUTHENTICATED",
         "payment_method":{"id":"mtd_1","type":"card","card":{"brand":"visa","last4":"4242","expiry_month":"12","expiry_year":"2030"}}}
        """
      )
    );
    var c = (await Client(h).GetPaymentConsent("cst_1")).SuccessOrDefault()!;
    c.Status.Should().Be("VERIFIED");
    c.NextTriggeredBy.Should().Be("merchant");
    c.PaymentMethod!.Card!.Last4.Should().Be("4242");
    c.PaymentMethod.Id.Should().Be("mtd_1");
    c.ThreeDsResult.Should().Be("AUTHENTICATED");
    h.Requests.Single().PathAndQuery.Should().Be("/api/v1/pa/payment_consents/cst_1");
  }

  [Fact]
  public async Task GetPaymentConsent_404_is_null_not_an_error()
  {
    var h = new StubHandler(_ =>
      Json("""{"code":"resource_not_found"}""", HttpStatusCode.NotFound)
    );
    var r = await Client(h).GetPaymentConsent("cst_x");
    r.IsSuccess().Should().BeTrue();
    r.SuccessOrDefault().Should().BeNull();
  }

  [Fact]
  public async Task DisablePaymentConsent_posts_to_disable()
  {
    var h = new StubHandler(_ => Json("""{"id":"cst_1","status":"DISABLED"}"""));
    var r = await Client(h).DisablePaymentConsent("cst_1", "ssd_1");
    r.SuccessOrDefault()!.Status.Should().Be("DISABLED");
    h.Requests.Single().Method.Should().Be(HttpMethod.Post);
    h.Requests.Single().PathAndQuery.Should().Be("/api/v1/pa/payment_consents/cst_1/disable");
    h.Requests.Single().Body.Should().Contain("\"request_id\":\"ssd_1\"");
  }

  // ---- intents ----

  [Fact]
  public async Task CreateCardIntent_posts_amount_customer_and_ssa_merchant_order_id()
  {
    var h = new StubHandler(_ =>
      Json(
        """{"id":"int_1","amount":12.5,"currency":"SGD","status":"REQUIRES_PAYMENT_METHOD","merchant_order_id":"ssa_c1","customer_id":"cus_1"}""",
        HttpStatusCode.Created
      )
    );
    var r = await Client(h)
      .CreateCardIntent(
        new AirwallexCreateCardIntentReq
        {
          RequestId = "ssa_c1",
          Amount = 12.5m,
          Currency = "SGD",
          CustomerId = "cus_1",
          MerchantOrderId = "ssa_c1",
          Metadata = new() { ["kind"] = "seat_auth", ["booking_id"] = "b1" },
        }
      );
    r.SuccessOrDefault()!.Id.Should().Be("int_1");
    r.SuccessOrDefault()!.MerchantOrderId.Should().Be("ssa_c1");
    var s = h.Requests.Single();
    s.PathAndQuery.Should().Be("/api/v1/pa/payment_intents/create");
    var b = JsonDocument.Parse(s.Body).RootElement;
    b.GetProperty("request_id").GetString().Should().Be("ssa_c1");
    b.GetProperty("merchant_order_id").GetString().Should().Be("ssa_c1");
    b.GetProperty("amount").GetDecimal().Should().Be(12.5m);
    b.GetProperty("currency").GetString().Should().Be("SGD");
    b.GetProperty("customer_id").GetString().Should().Be("cus_1");
    b.GetProperty("metadata").GetProperty("kind").GetString().Should().Be("seat_auth");
  }

  [Fact]
  public async Task ConfirmCardIntent_sends_the_consent_and_defaults_to_auth_only()
  {
    var h = new StubHandler(_ =>
      Json("""{"id":"int_1","amount":12.5,"currency":"SGD","status":"REQUIRES_CAPTURE"}""")
    );
    var r = await Client(h)
      .ConfirmCardIntent(
        "int_1",
        new AirwallexConfirmCardIntentReq
        {
          RequestId = "ssa_c1-confirm",
          PaymentConsentId = "cst_1",
          CustomerId = "cus_1",
          ReturnUrl = "https://example.test/return",
        }
      );
    r.SuccessOrDefault()!.Status.Should().Be("REQUIRES_CAPTURE");
    var s = h.Requests.Single();
    s.PathAndQuery.Should().Be("/api/v1/pa/payment_intents/int_1/confirm");
    var b = JsonDocument.Parse(s.Body).RootElement;
    b.GetProperty("payment_consent_id").GetString().Should().Be("cst_1");
    b.GetProperty("payment_method_options")
      .GetProperty("card")
      .GetProperty("auto_capture")
      .GetBoolean()
      .Should()
      .BeFalse();
    // MIT must not send a top-level triggered_by (alcohol.zinc finding)
    b.TryGetProperty("triggered_by", out _).Should().BeFalse();
  }

  [Fact]
  public async Task A_decline_is_a_successful_response_the_caller_can_read()
  {
    var h = new StubHandler(_ =>
      Json(
        """{"id":"int_1","amount":12.5,"currency":"SGD","status":"REQUIRES_PAYMENT_METHOD","latest_payment_attempt":{"id":"att_1","status":"FAILED","failure_code":"do_not_honor"}}"""
      )
    );
    var r = await Client(h)
      .ConfirmCardIntent(
        "int_1",
        new AirwallexConfirmCardIntentReq
        {
          RequestId = "x",
          PaymentConsentId = "cst_1",
          ReturnUrl = "https://example.test/r",
        }
      );
    r.IsSuccess().Should().BeTrue();
    r.SuccessOrDefault()!.Status.Should().Be("REQUIRES_PAYMENT_METHOD");
    r.SuccessOrDefault()!.LatestPaymentAttempt!.FailureCode.Should().Be("do_not_honor");
  }

  [Fact]
  public async Task CaptureCardIntent_posts_ssk_request_and_amount()
  {
    var h = new StubHandler(_ =>
      Json(
        """{"id":"int_1","amount":12.5,"captured_amount":12.5,"currency":"SGD","status":"SUCCEEDED"}"""
      )
    );
    var r = await Client(h)
      .CaptureCardIntent(
        "int_1",
        new AirwallexCaptureCardIntentReq { RequestId = "ssk_c1", Amount = 12.5m }
      );
    r.SuccessOrDefault()!.CapturedAmount.Should().Be(12.5m);
    var s = h.Requests.Single();
    s.PathAndQuery.Should().Be("/api/v1/pa/payment_intents/int_1/capture");
    s.Body.Should().Contain("\"request_id\":\"ssk_c1\"").And.Contain("\"amount\":12.5");
  }

  [Fact]
  public async Task CancelCardIntent_posts_ssv_request()
  {
    var h = new StubHandler(_ =>
      Json("""{"id":"int_1","amount":12.5,"currency":"SGD","status":"CANCELLED"}""")
    );
    var r = await Client(h)
      .CancelCardIntent(
        "int_1",
        new AirwallexCancelCardIntentReq
        {
          RequestId = "ssv_c1",
          CancellationReason = "booking_reverted",
        }
      );
    r.SuccessOrDefault()!.Status.Should().Be("CANCELLED");
    var s = h.Requests.Single();
    s.PathAndQuery.Should().Be("/api/v1/pa/payment_intents/int_1/cancel");
    s.Body.Should().Contain("\"request_id\":\"ssv_c1\"").And.Contain("booking_reverted");
  }

  [Fact]
  public async Task GetCardIntent_returns_it_and_maps_404_to_null()
  {
    var ok = new StubHandler(_ =>
      Json(
        """{"id":"int_1","amount":1,"currency":"SGD","status":"SUCCEEDED","captured_amount":1}"""
      )
    );
    (await Client(ok).GetCardIntent("int_1")).SuccessOrDefault()!.Status.Should().Be("SUCCEEDED");
    ok.Requests.Single().Method.Should().Be(HttpMethod.Get);

    var gone = new StubHandler(_ => Json("{}", HttpStatusCode.NotFound));
    var r = await Client(gone).GetCardIntent("int_x");
    r.IsSuccess().Should().BeTrue();
    r.SuccessOrDefault().Should().BeNull();
  }

  [Fact]
  public async Task ListCardIntentsByMerchantOrderId_filters_by_ssa_id()
  {
    var h = new StubHandler(_ =>
      Json("""{"items":[{"id":"int_1","amount":1,"currency":"SGD","status":"REQUIRES_CAPTURE"}]}""")
    );
    var r = await Client(h).ListCardIntentsByMerchantOrderId("ssa_c1");
    r.SuccessOrDefault()!.Items.Single().Id.Should().Be("int_1");
    h.Requests.Single()
      .PathAndQuery.Should()
      .Be("/api/v1/pa/payment_intents?merchant_order_id=ssa_c1");
  }

  // ---- failure classification ----

  [Theory]
  [InlineData(HttpStatusCode.BadRequest, false)]
  [InlineData(HttpStatusCode.Unauthorized, false)]
  [InlineData(HttpStatusCode.UnprocessableEntity, false)]
  [InlineData(HttpStatusCode.RequestTimeout, true)]
  [InlineData(HttpStatusCode.TooManyRequests, true)]
  [InlineData(HttpStatusCode.InternalServerError, true)]
  [InlineData(HttpStatusCode.BadGateway, true)]
  [InlineData(HttpStatusCode.ServiceUnavailable, true)]
  public async Task Http_failures_are_classified_ambiguous_only_when_the_gateway_may_have_acted(
    HttpStatusCode status,
    bool ambiguous
  )
  {
    var h = new StubHandler(_ => Json("""{"code":"validation_error","message":"nope"}""", status));
    var r = await Client(h)
      .CaptureCardIntent("int_1", new AirwallexCaptureCardIntentReq { RequestId = "k" });
    var ex = Failure(r);
    ex.Status.Should().Be((int)status);
    ex.Ambiguous.Should().Be(ambiguous);
    ex.Code.Should().Be("validation_error");
    ex.GatewayMessage.Should().Be("nope");
    ex.Operation.Should().Be("capture card intent");
  }

  [Fact]
  public async Task A_non_json_error_body_still_fails_cleanly()
  {
    var h = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway)
    {
      Content = new StringContent("<html>bad gateway</html>"),
    });
    var ex = Failure(await Client(h).GetPaymentConsent("c"));
    ex.Status.Should().Be(502);
    ex.Ambiguous.Should().BeTrue();
    ex.Code.Should().BeNull();
  }

  [Fact]
  public async Task A_transport_fault_is_ambiguous()
  {
    var h = new StubHandler(_ => throw new HttpRequestException("connection reset"));
    var ex = Failure(
      await Client(h)
        .CancelCardIntent("int_1", new AirwallexCancelCardIntentReq { RequestId = "ssv" })
    );
    ex.Status.Should().BeNull();
    ex.Ambiguous.Should().BeTrue();
    ex.InnerException.Should().BeOfType<HttpRequestException>();
  }

  [Fact]
  public async Task A_cancelled_token_is_an_ambiguous_failure_not_a_throw()
  {
    using var cts = new CancellationTokenSource();
    cts.Cancel();
    var h = new StubHandler(_ => Json("{}"));
    var ex = Failure(
      await Client(h)
        .ConfirmCardIntent(
          "int_1",
          new AirwallexConfirmCardIntentReq
          {
            RequestId = "x",
            PaymentConsentId = "c",
            ReturnUrl = "https://e.test/r",
          },
          cts.Token
        )
    );
    ex.Ambiguous.Should().BeTrue();
    ex.InnerException.Should().BeAssignableTo<OperationCanceledException>();
  }

  // ---- against the real fake server (skipped unless FAKE_AIRWALLEX_URL is set) ----

  [Fact]
  public async Task Client_talks_to_the_fake_airwallex_server()
  {
    var url = Environment.GetEnvironmentVariable("FAKE_AIRWALLEX_URL");
    if (string.IsNullOrEmpty(url))
      return;
    using var http = new HttpClient { BaseAddress = new Uri(url) };
    var client = new AirWallexClient(
      new FixedFactory(http),
      new StubAuthenticator(),
      NullLogger<AirWallexClient>.Instance
    );
    var uniq = Guid.NewGuid().ToString("N");
    var cust = (
      await client.CreateCustomer(
        new AirwallexCreateCustomerReq { RequestId = uniq, MerchantCustomerId = uniq }
      )
    ).SuccessOrDefault()!;
    var secret = (await client.GenerateCustomerClientSecret(cust.Id)).SuccessOrDefault()!;
    secret.ClientSecret.Should().NotBeEmpty();

    var consentRes = await http.PostAsync(
      "_fake/cards",
      new StringContent(
        $$"""{"customerId":"{{cust.Id}}","last4":"4242"}""",
        Encoding.UTF8,
        "application/json"
      )
    );
    var consentId = JsonDocument
      .Parse(await consentRes.Content.ReadAsStringAsync())
      .RootElement.GetProperty("id")
      .GetString()!;
    var consent = (await client.GetPaymentConsent(consentId)).SuccessOrDefault()!;
    consent.Status.Should().Be("VERIFIED");
    consent.PaymentMethod!.Card!.Last4.Should().Be("4242");

    var intent = (
      await client.CreateCardIntent(
        new AirwallexCreateCardIntentReq
        {
          RequestId = "ssa_" + uniq,
          Amount = 20m,
          Currency = "SGD",
          CustomerId = cust.Id,
          MerchantOrderId = "ssa_" + uniq,
        }
      )
    ).SuccessOrDefault()!;
    var auth = (
      await client.ConfirmCardIntent(
        intent.Id,
        new AirwallexConfirmCardIntentReq
        {
          RequestId = "ssa_" + uniq + "_c",
          PaymentConsentId = consentId,
          CustomerId = cust.Id,
          ReturnUrl = "https://example.test/r",
        }
      )
    ).SuccessOrDefault()!;
    auth.Status.Should().Be("REQUIRES_CAPTURE");
    var cap = (
      await client.CaptureCardIntent(
        intent.Id,
        new AirwallexCaptureCardIntentReq { RequestId = "ssk_" + uniq, Amount = 20m }
      )
    ).SuccessOrDefault()!;
    cap.Status.Should().Be("SUCCEEDED");
    (await client.GetCardIntent(intent.Id)).SuccessOrDefault()!.CapturedAmount.Should().Be(20m);
    var again = await client.CancelCardIntent(
      intent.Id,
      new AirwallexCancelCardIntentReq { RequestId = "ssv_" + uniq }
    );
    Failure(again).Ambiguous.Should().BeFalse();
  }

  private sealed class FixedFactory(HttpClient c) : IHttpClientFactory
  {
    public HttpClient CreateClient(string name) => c;
  }
}
