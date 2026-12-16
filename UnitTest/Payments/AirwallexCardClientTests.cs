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

  private sealed class SlowAuthenticator : IGatewayAuthenticator
  {
    public async Task<Result<string>> GetToken()
    {
      await Task.Delay(TimeSpan.FromSeconds(30));
      return "tok".ToResult();
    }
  }

  private sealed class FailingAuthenticator(bool throws) : IGatewayAuthenticator
  {
    public Task<Result<string>> GetToken() =>
      throws
        ? throw new InvalidOperationException("redis down")
        : Task.FromResult((Result<string>)new HttpRequestException("login 401"));
  }

  private static AirWallexClient ClientWith(StubHandler h, IGatewayAuthenticator a) =>
    new(new StubFactory(h), a, NullLogger<AirWallexClient>.Instance);

  private static StubHandler Script(params Func<HttpRequestMessage, HttpResponseMessage>[] steps)
  {
    var n = 0;
    return new StubHandler(r => steps[Math.Min(n++, steps.Length - 1)](r));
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
    // Arrange
    var h = new StubHandler(_ =>
      Json("""{"items":[{"id":"cus_1","merchant_customer_id":"sub/1 x"}]}""")
    );
    // Act
    var r = await Client(h).ListCustomers("sub/1 x");
    // Assert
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
    // Arrange
    var h = new StubHandler(_ =>
      Json("""{"id":"cus_9","merchant_customer_id":"sub-9"}""", HttpStatusCode.Created)
    );
    // Act
    var r = await Client(h)
      .CreateCustomer(
        new AirwallexCreateCustomerReq { RequestId = "r1", MerchantCustomerId = "sub-9" }
      );
    // Assert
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
    // Arrange
    var h = new StubHandler(_ => Json("""{"client_secret":"cs_abc","expired_time":"t"}"""));
    // Act
    var r = await Client(h).GenerateCustomerClientSecret("cus_1");
    // Assert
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
    // Arrange
    var h = new StubHandler(_ =>
      Json(
        """
        {"id":"cst_1","customer_id":"cus_1","status":"VERIFIED","next_triggered_by":"merchant",
         "merchant_trigger_reason":"unscheduled","initial_payment_intent_id":"int_init_1",
         "payment_method":{"id":"mtd_1","type":"card","card":{"brand":"visa","last4":"4242","expiry_month":"12","expiry_year":"2030"}}}
        """
      )
    );
    // Act
    var c = (await Client(h).GetPaymentConsent("cst_1")).SuccessOrDefault()!;
    // Assert
    c.Status.Should().Be("VERIFIED");
    c.NextTriggeredBy.Should().Be("merchant");
    c.PaymentMethod!.Card!.Last4.Should().Be("4242");
    c.PaymentMethod.Id.Should().Be("mtd_1");
    c.InitialPaymentIntentId.Should().Be("int_init_1");
    h.Requests.Single().PathAndQuery.Should().Be("/api/v1/pa/payment_consents/cst_1");
  }

  [Fact]
  public async Task GetPaymentConsent_404_is_null_not_an_error()
  {
    // Arrange
    var h = new StubHandler(_ =>
      Json("""{"code":"resource_not_found"}""", HttpStatusCode.NotFound)
    );
    // Act
    var r = await Client(h).GetPaymentConsent("cst_x");
    // Assert
    r.IsSuccess().Should().BeTrue();
    r.SuccessOrDefault().Should().BeNull();
  }

  [Fact]
  public async Task DisablePaymentConsent_posts_to_disable()
  {
    // Arrange
    var h = new StubHandler(_ => Json("""{"id":"cst_1","status":"DISABLED"}"""));
    // Act
    var r = await Client(h).DisablePaymentConsent("cst_1", "ssd_1");
    // Assert
    r.SuccessOrDefault()!.Status.Should().Be("DISABLED");
    h.Requests.Single().Method.Should().Be(HttpMethod.Post);
    h.Requests.Single().PathAndQuery.Should().Be("/api/v1/pa/payment_consents/cst_1/disable");
    h.Requests.Single().Body.Should().Contain("\"request_id\":\"ssd_1\"");
  }

  // ---- intents ----

  [Fact]
  public async Task CreateCardIntent_posts_amount_customer_and_ssa_merchant_order_id()
  {
    // Arrange
    var h = new StubHandler(_ =>
      Json(
        """{"id":"int_1","amount":12.5,"currency":"SGD","status":"REQUIRES_PAYMENT_METHOD","merchant_order_id":"ssa_c1","customer_id":"cus_1"}""",
        HttpStatusCode.Created
      )
    );
    // Act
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
    // Assert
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
    // Arrange
    var h = new StubHandler(_ =>
      Json("""{"id":"int_1","amount":12.5,"currency":"SGD","status":"REQUIRES_CAPTURE"}""")
    );
    // Act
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
    // Assert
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
    // Arrange
    var h = new StubHandler(_ =>
      Json(
        """{"id":"int_1","amount":12.5,"currency":"SGD","status":"REQUIRES_PAYMENT_METHOD","latest_payment_attempt":{"id":"att_1","status":"FAILED","failure_details":{"code":"issuer_declined","details":{"x":1}}}}"""
      )
    );
    // Act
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
    // Assert
    r.IsSuccess().Should().BeTrue();
    r.SuccessOrDefault()!.Status.Should().Be("REQUIRES_PAYMENT_METHOD");
    r.SuccessOrDefault()!.LatestPaymentAttempt!.DeclineCode.Should().Be("issuer_declined");
  }

  [Fact]
  public async Task CaptureCardIntent_posts_ssk_request_and_amount()
  {
    // Arrange
    var h = new StubHandler(_ =>
      Json(
        """{"id":"int_1","amount":12.5,"captured_amount":12.5,"currency":"SGD","status":"SUCCEEDED"}"""
      )
    );
    // Act
    var r = await Client(h)
      .CaptureCardIntent(
        "int_1",
        new AirwallexCaptureCardIntentReq { RequestId = "ssk_c1", Amount = 12.5m }
      );
    // Assert
    r.SuccessOrDefault()!.CapturedAmount.Should().Be(12.5m);
    var s = h.Requests.Single();
    s.PathAndQuery.Should().Be("/api/v1/pa/payment_intents/int_1/capture");
    s.Body.Should().Contain("\"request_id\":\"ssk_c1\"").And.Contain("\"amount\":12.5");
  }

  [Fact]
  public async Task CancelCardIntent_posts_ssv_request()
  {
    // Arrange
    var h = new StubHandler(_ =>
      Json("""{"id":"int_1","amount":12.5,"currency":"SGD","status":"CANCELLED"}""")
    );
    // Act
    var r = await Client(h)
      .CancelCardIntent(
        "int_1",
        new AirwallexCancelCardIntentReq
        {
          RequestId = "ssv_c1",
          CancellationReason = "booking_reverted",
        }
      );
    // Assert
    r.SuccessOrDefault()!.Status.Should().Be("CANCELLED");
    var s = h.Requests.Single();
    s.PathAndQuery.Should().Be("/api/v1/pa/payment_intents/int_1/cancel");
    s.Body.Should().Contain("\"request_id\":\"ssv_c1\"").And.Contain("booking_reverted");
  }

  [Fact]
  public async Task GetCardIntent_returns_it_and_maps_404_to_null()
  {
    // Arrange
    var ok = new StubHandler(_ =>
      Json(
        """{"id":"int_1","amount":1,"currency":"SGD","status":"SUCCEEDED","captured_amount":1}"""
      )
    );
    // Act & Assert
    (await Client(ok).GetCardIntent("int_1")).SuccessOrDefault()!.Status.Should().Be("SUCCEEDED");
    // Assert
    ok.Requests.Single().Method.Should().Be(HttpMethod.Get);

    // Arrange
    var gone = new StubHandler(_ => Json("{}", HttpStatusCode.NotFound));
    // Act
    var r = await Client(gone).GetCardIntent("int_x");
    // Assert
    r.IsSuccess().Should().BeTrue();
    r.SuccessOrDefault().Should().BeNull();
  }

  [Fact]
  public async Task ListCardIntentsByMerchantOrderId_filters_by_ssa_id()
  {
    // Arrange
    var h = new StubHandler(_ =>
      Json("""{"items":[{"id":"int_1","amount":1,"currency":"SGD","status":"REQUIRES_CAPTURE"}]}""")
    );
    // Act
    var r = await Client(h).ListCardIntentsByMerchantOrderId("ssa_c1");
    // Assert
    r.SuccessOrDefault()!.Items.Single().Id.Should().Be("int_1");
    h.Requests.Single()
      .PathAndQuery.Should()
      .Be("/api/v1/pa/payment_intents?merchant_order_id=ssa_c1");
  }

  // ---- failure classification ----

  [Theory]
  [ClassData(typeof(HttpFailureClassifications))]
  public async Task Http_failures_are_classified_ambiguous_only_when_the_gateway_may_have_acted(
    HttpStatusCode status,
    bool ambiguous
  )
  {
    // Arrange
    var h = new StubHandler(_ => Json("""{"code":"validation_error","message":"nope"}""", status));
    // Act
    var r = await Client(h)
      .CaptureCardIntent("int_1", new AirwallexCaptureCardIntentReq { RequestId = "k" });
    // Assert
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
    // Arrange
    var h = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway)
    {
      Content = new StringContent("<html>bad gateway</html>"),
    });
    // Act
    var ex = Failure(await Client(h).GetPaymentConsent("c"));
    // Assert
    ex.Status.Should().Be(502);
    ex.Ambiguous.Should().BeTrue();
    ex.Code.Should().BeNull();
  }

  [Fact]
  public async Task A_transport_fault_is_ambiguous()
  {
    // Arrange
    var h = new StubHandler(_ => throw new HttpRequestException("connection reset"));
    // Act
    var ex = Failure(
      await Client(h)
        .CancelCardIntent("int_1", new AirwallexCancelCardIntentReq { RequestId = "ssv" })
    );
    // Assert
    ex.Status.Should().BeNull();
    ex.Ambiguous.Should().BeTrue();
    ex.InnerException.Should().BeOfType<HttpRequestException>();
  }

  [Fact]
  public async Task A_cancelled_token_is_an_ambiguous_failure_not_a_throw()
  {
    // Arrange
    using var cts = new CancellationTokenSource();
    cts.Cancel();
    var h = new StubHandler(_ => Json("{}"));
    // Act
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
    // Assert
    ex.Ambiguous.Should().BeTrue();
    ex.InnerException.Should().BeAssignableTo<OperationCanceledException>();
  }

  // ---- replay / invalid-status reconciliation (same request id, then GET) ----

  private const string Intent =
    """{"id":"int_1","amount":12.5,"captured_amount":12.5,"currency":"SGD","status":"SUCCEEDED"}""";

  [Fact]
  public async Task Capture_duplicate_request_is_reconciled_by_get_and_keeps_the_request_id()
  {
    // Arrange
    var h = Script(
      _ => Json("""{"code":"duplicate_request","message":"dup"}""", HttpStatusCode.BadRequest),
      _ => Json(Intent)
    );
    // Act
    var r = await Client(h)
      .CaptureCardIntent(
        "int_1",
        new AirwallexCaptureCardIntentReq { RequestId = "ssk_c1", Amount = 12.5m }
      );
    // Assert
    r.IsSuccess().Should().BeTrue();
    r.SuccessOrDefault()!.Status.Should().Be("SUCCEEDED");
    h.Requests.Should().HaveCount(2);
    h.Requests[0].Body.Should().Contain("ssk_c1");
    h.Requests[1].Method.Should().Be(HttpMethod.Get);
    h.Requests[1].PathAndQuery.Should().Be("/api/v1/pa/payment_intents/int_1");
  }

  [Fact]
  public async Task Capture_invalid_status_after_an_earlier_capture_is_success_not_a_failure()
  {
    // Arrange
    var h = Script(
      _ => Json("""{"code":"invalid_status_for_operation"}""", HttpStatusCode.BadRequest),
      _ => Json(Intent)
    );
    // Act
    var r = await Client(h)
      .CaptureCardIntent("int_1", new AirwallexCaptureCardIntentReq { RequestId = "ssk_c1" });
    // Assert
    r.SuccessOrDefault()!.CapturedAmount.Should().Be(12.5m);
  }

  [Fact]
  public async Task Capture_invalid_status_that_a_get_cannot_settle_stays_ambiguous()
  {
    // Arrange
    var h = Script(
      _ => Json("""{"code":"invalid_status_for_operation"}""", HttpStatusCode.BadRequest),
      _ => Json("""{"id":"int_1","amount":12.5,"currency":"SGD","status":"CANCELLED"}""")
    );
    // Act
    var ex = Failure(
      await Client(h)
        .CaptureCardIntent("int_1", new AirwallexCaptureCardIntentReq { RequestId = "k" })
    );
    // Assert
    ex.Ambiguous.Should().BeTrue();
    ex.IsReplay.Should().BeTrue();
    ex.Code.Should().Be("invalid_status_for_operation");
  }

  [Fact]
  public async Task Cancel_that_finds_the_intent_already_cancelled_succeeds()
  {
    // Arrange
    var h = Script(
      _ => Json("""{"code":"invalid_status_for_operation"}""", HttpStatusCode.BadRequest),
      _ => Json("""{"id":"int_1","amount":12.5,"currency":"SGD","status":"CANCELLED"}""")
    );
    // Act
    var r = await Client(h)
      .CancelCardIntent("int_1", new AirwallexCancelCardIntentReq { RequestId = "ssv" });
    // Assert
    r.SuccessOrDefault()!.Status.Should().Be("CANCELLED");
  }

  [Fact]
  public async Task Confirm_duplicate_returns_the_state_the_first_confirm_produced()
  {
    // Arrange
    var h = Script(
      _ => Json("""{"code":"duplicate_request"}""", HttpStatusCode.BadRequest),
      _ => Json("""{"id":"int_1","amount":12.5,"currency":"SGD","status":"REQUIRES_CAPTURE"}""")
    );
    // Act
    var r = await Client(h)
      .ConfirmCardIntent(
        "int_1",
        new AirwallexConfirmCardIntentReq
        {
          RequestId = "x",
          PaymentConsentId = "c",
          ReturnUrl = "https://e.test/r",
        }
      );
    // Assert
    r.SuccessOrDefault()!.Status.Should().Be("REQUIRES_CAPTURE");
    h.Requests[0].Body.Should().Contain("\"request_id\":\"x\"");
  }

  [Fact]
  public async Task Create_intent_duplicate_request_finds_it_by_merchant_order_id()
  {
    // Arrange
    var h = Script(
      _ => Json("""{"code":"duplicate_request"}""", HttpStatusCode.BadRequest),
      _ =>
        Json(
          """{"items":[{"id":"int_7","amount":12.5,"currency":"SGD","status":"REQUIRES_PAYMENT_METHOD","merchant_order_id":"ssa_c1"}]}"""
        )
    );
    // Act
    var r = await Client(h)
      .CreateCardIntent(
        new AirwallexCreateCardIntentReq
        {
          RequestId = "ssa_c1",
          Amount = 12.5m,
          Currency = "SGD",
          CustomerId = "cus_1",
          MerchantOrderId = "ssa_c1",
        }
      );
    // Assert
    r.SuccessOrDefault()!.Id.Should().Be("int_7");
    h.Requests[1].PathAndQuery.Should().Be("/api/v1/pa/payment_intents?merchant_order_id=ssa_c1");
  }

  [Fact]
  public async Task Create_customer_duplicate_returns_the_existing_customer()
  {
    // Arrange
    var h = Script(
      _ => Json("""{"code":"duplicate_request"}""", HttpStatusCode.BadRequest),
      _ => Json("""{"items":[{"id":"cus_5","merchant_customer_id":"sub-5"}]}""")
    );
    // Act
    var r = await Client(h)
      .CreateCustomer(
        new AirwallexCreateCustomerReq { RequestId = "r", MerchantCustomerId = "sub-5" }
      );
    // Assert
    r.SuccessOrDefault()!.Id.Should().Be("cus_5");
  }

  [Fact]
  public async Task Disable_consent_that_is_already_disabled_succeeds()
  {
    // Arrange
    var h = Script(
      _ => Json("""{"code":"invalid_status_for_operation"}""", HttpStatusCode.BadRequest),
      _ => Json("""{"id":"cst_1","status":"DISABLED"}""")
    );
    // Act
    var r = await Client(h).DisablePaymentConsent("cst_1", "ssd");
    // Assert
    r.SuccessOrDefault()!.Status.Should().Be("DISABLED");
  }

  [Fact]
  public async Task A_plain_validation_error_is_not_reconciled()
  {
    // Arrange
    var h = Script(_ => Json("""{"code":"validation_error"}""", HttpStatusCode.BadRequest));
    // Act
    var ex = Failure(
      await Client(h)
        .CaptureCardIntent("int_1", new AirwallexCaptureCardIntentReq { RequestId = "k" })
    );
    // Assert
    ex.Ambiguous.Should().BeFalse();
    h.Requests.Should().HaveCount(1);
  }

  [Fact]
  public async Task A_400_issuer_declined_is_a_definitive_decline()
  {
    // Arrange
    var h = Script(_ =>
      Json("""{"code":"issuer_declined","message":"no"}""", HttpStatusCode.BadRequest)
    );
    // Act
    var ex = Failure(
      await Client(h)
        .ConfirmCardIntent(
          "int_1",
          new AirwallexConfirmCardIntentReq
          {
            RequestId = "x",
            PaymentConsentId = "c",
            ReturnUrl = "https://e.test/r",
          }
        )
    );
    // Assert
    ex.IsDecline.Should().BeTrue();
    ex.Ambiguous.Should().BeFalse();
    ex.NotSent.Should().BeFalse();
  }

  // ---- token acquisition shares the deadline and is normalised ----

  [Fact]
  public async Task A_cold_cache_auth_that_hangs_hits_the_deadline_and_is_not_sent()
  {
    // Arrange
    using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
    var h = new StubHandler(_ => Json("{}"));
    // Act
    var ex = Failure(
      await ClientWith(h, new SlowAuthenticator())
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
    // Assert
    ex.NotSent.Should().BeTrue();
    ex.Ambiguous.Should().BeFalse();
    ex.IsDecline.Should().BeFalse();
    h.Requests.Should().BeEmpty();
  }

  [Theory]
  [ClassData(typeof(AuthFailureModes))]
  public async Task An_auth_failure_is_a_normalised_not_sent_failure_not_a_throw(bool throws)
  {
    // Arrange
    var h = new StubHandler(_ => Json("{}"));
    // Act
    var ex = Failure(
      await ClientWith(h, new FailingAuthenticator(throws))
        .CancelCardIntent("int_1", new AirwallexCancelCardIntentReq { RequestId = "ssv" })
    );
    // Assert
    ex.NotSent.Should().BeTrue();
    ex.Code.Should().Be("auth_failed");
    ex.IsDecline.Should().BeFalse();
    h.Requests.Should().BeEmpty();
  }

  private sealed class ParseFailingAuthenticator : IGatewayAuthenticator
  {
    public Task<Result<string>> GetToken() => throw new FormatException("The string 'PROVIDER-SECRET-VALUE' was not recognized as a valid DateTime");
  }

  [Fact]
  public async Task An_auth_parse_failure_keeps_no_provider_value_in_the_exception_it_returns()
  {
    // Arrange
    var h = new StubHandler(_ => Json("{}"));

    // Act
    var ex = Failure(
      await ClientWith(h, new ParseFailingAuthenticator())
        .CancelCardIntent("int_1", new AirwallexCancelCardIntentReq { RequestId = "ssv" })
    );

    // Assert
    ex.Code.Should().Be("auth_failed");
    ex.GatewayMessage.Should().BeNull();
    ex.InnerException.Should().BeNull("a parse error carries the provider's own values");
    ex.ToString().Should().NotContain("PROVIDER-SECRET-VALUE");
  }

  // ---- against the real fake server (skipped unless FAKE_AIRWALLEX_URL is set) ----

  [Fact]
  public async Task Client_talks_to_the_fake_airwallex_server()
  {
    // Arrange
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
    // Act
    var cust = (
      await client.CreateCustomer(
        new AirwallexCreateCustomerReq { RequestId = uniq, MerchantCustomerId = uniq }
      )
    ).SuccessOrDefault()!;
    var secret = (await client.GenerateCustomerClientSecret(cust.Id)).SuccessOrDefault()!;
    // Assert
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
    // a capture retried under a NEW request id is rejected as invalid-status;
    // the client reconciles via GET and reports the captured intent
    var recapture = (
      await client.CaptureCardIntent(
        intent.Id,
        new AirwallexCaptureCardIntentReq { RequestId = "ssk2_" + uniq, Amount = 20m }
      )
    ).SuccessOrDefault()!;
    recapture.Status.Should().Be("SUCCEEDED");
    // cancel of a captured intent cannot be reconciled to CANCELLED: ambiguous
    var again = await client.CancelCardIntent(
      intent.Id,
      new AirwallexCancelCardIntentReq { RequestId = "ssv_" + uniq }
    );
    Failure(again).IsReplay.Should().BeTrue();

    // 9995 is an HTTP 400 issuer_declined, 0002 a 200 with failure_details
    foreach (var (last4, asHttpError) in new[] { ("9995", true), ("0002", false) })
    {
      var cres = await http.PostAsync(
        "_fake/cards",
        new StringContent(
          $$"""{"customerId":"{{cust.Id}}","last4":"{{last4}}"}""",
          Encoding.UTF8,
          "application/json"
        )
      );
      var cid = JsonDocument
        .Parse(await cres.Content.ReadAsStringAsync())
        .RootElement.GetProperty("id")
        .GetString()!;
      var i2 = (
        await client.CreateCardIntent(
          new AirwallexCreateCardIntentReq
          {
            RequestId = "ssa_" + uniq + last4,
            Amount = 5m,
            Currency = "SGD",
            CustomerId = cust.Id,
            MerchantOrderId = "ssa_" + uniq + last4,
          }
        )
      ).SuccessOrDefault()!;
      var res = await client.ConfirmCardIntent(
        i2.Id,
        new AirwallexConfirmCardIntentReq
        {
          RequestId = "ssa_" + uniq + last4 + "c",
          PaymentConsentId = cid,
          ReturnUrl = "https://example.test/r",
        }
      );
      if (asHttpError)
        Failure(res).IsDecline.Should().BeTrue();
      else
        res.SuccessOrDefault()!.LatestPaymentAttempt!.DeclineCode.Should().Be("issuer_declined");
    }
  }

  private sealed class FixedFactory(HttpClient c) : IHttpClientFactory
  {
    public HttpClient CreateClient(string name) => c;
  }

  // Named cases for the Http_failures_are_classified... theory: the status the
  // gateway answered with, and whether the outcome is ambiguous (the gateway
  // may have acted) rather than a definite rejection.
  public sealed class HttpFailureClassifications : TheoryData<HttpStatusCode, bool>
  {
    public HttpFailureClassifications()
    {
      this.Add(HttpStatusCode.BadRequest, false);
      this.Add(HttpStatusCode.Unauthorized, false);
      this.Add(HttpStatusCode.UnprocessableEntity, false);
      this.Add(HttpStatusCode.RequestTimeout, true);
      this.Add(HttpStatusCode.TooManyRequests, true);
      this.Add(HttpStatusCode.InternalServerError, true);
      this.Add(HttpStatusCode.BadGateway, true);
      this.Add(HttpStatusCode.ServiceUnavailable, true);
    }
  }

  // The two ways the authenticator can fail: by throwing, or by returning a failure.
  public sealed class AuthFailureModes : TheoryData<bool>
  {
    public AuthFailureModes()
    {
      this.Add(true);
      this.Add(false);
    }
  }

  [Fact]
  public async Task A_provider_error_code_outside_the_allowlist_is_reported_as_other_and_its_text_never_reaches_the_exception()
  {
    // Arrange
    var h = Script(_ => Json("""{"code":"card_4242424242424242_secret","message":"Jane Doe 4242"}""", HttpStatusCode.BadRequest));

    // Act
    var ex = Failure(
      await Client(h).CancelCardIntent("int_1", new AirwallexCancelCardIntentReq { RequestId = "k" })
    );

    // Assert
    ex.Code.Should().Be("other");
    ex.Message.Should().NotContain("4242").And.NotContain("Jane");
  }
}
