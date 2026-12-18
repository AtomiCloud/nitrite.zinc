using System.Net;
using System.Text;
using App.Modules.Cards.Data;
using App.Modules.Payments.Airwallex;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Card;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace UnitTest.Cards;

// CARD-V1 section 2.5: how the gateway's answers map to Authorized / Declined /
// Unknown / NotSent (and when an authorisation must be voided)
public class AirwallexCardPaymentGatewayTests
{
  private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
  {
    public readonly List<(string Method, string Path, string Body)> Calls = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken c)
    {
      c.ThrowIfCancellationRequested();
      var body = r.Content == null ? "" : await r.Content.ReadAsStringAsync(c);
      this.Calls.Add((r.Method.Method, r.RequestUri!.AbsolutePath, body));
      return answer(r);
    }
  }

  private sealed class Factory(HttpMessageHandler h) : IHttpClientFactory
  {
    public HttpClient CreateClient(string name) => new(h, false) { BaseAddress = new Uri("https://gateway.test/") };
  }

  private sealed class Auth(bool ok = true) : IGatewayAuthenticator
  {
    public Task<Result<string>> GetToken() =>
      Task.FromResult(ok ? "tok".ToResult() : (Result<string>)new HttpRequestException("login failed"));
  }

  private sealed class Brand : IOptionsMonitor<BrandOptions>
  {
    public BrandOptions CurrentValue => new() { SiteUrl = "https://site.test" };

    public BrandOptions Get(string? name) => this.CurrentValue;

    public IDisposable? OnChange(Action<BrandOptions, string?> listener) => null;
  }

  private static HttpResponseMessage Json(string body, HttpStatusCode s = HttpStatusCode.OK) =>
    new(s) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

  private static readonly Guid ChargeId = Guid.Parse("11111111-2222-3333-4444-555555555555");

  private static CardAuthRequest Req(TimeSpan? timeout = null) =>
    new()
    {
      ChargeOrderId = $"ssa_{ChargeId:N}",
      CustomerId = "cus_1",
      ConsentId = "cst_1",
      Amount = 26.4m,
      BookingId = Guid.NewGuid(),
      ChargeId = ChargeId,
      UserId = "user-1",
      Timeout = timeout ?? TimeSpan.FromSeconds(5),
    };

  // an authorised intent states what its attempt authorised, like the real gateway
  private static string Intent(string status, decimal amount = 26.4m, string? attempt = null)
  {
    attempt ??= status == "REQUIRES_CAPTURE" ? $$"""{"status":"AUTHORIZED","amount":{{amount}},"currency":"SGD"}""" : null;
    return $$"""{"id":"int_1","amount":{{amount}},"currency":"SGD","status":"{{status}}","merchant_order_id":"ssa_{{ChargeId:N}}"{{(attempt == null ? "" : ",\"latest_payment_attempt\":" + attempt)}} }""";
  }

  private static (AirwallexCardPaymentGateway g, Handler h) Make(
    Func<string, HttpResponseMessage> onConfirm,
    Func<HttpResponseMessage>? onCreate = null,
    bool authOk = true
  )
  {
    var h = new Handler(r =>
      r.RequestUri!.AbsolutePath.EndsWith("/confirm")
        ? onConfirm(r.RequestUri.AbsolutePath)
        : onCreate?.Invoke() ?? Json(Intent("REQUIRES_PAYMENT_METHOD"), HttpStatusCode.Created)
    );
    var client = new AirWallexClient(new Factory(h), new Auth(authOk), NullLogger<AirWallexClient>.Instance);
    return (new AirwallexCardPaymentGateway(client, new Brand(), NullLogger<AirwallexCardPaymentGateway>.Instance), h);
  }

  [Fact]
  public async Task RequiresCaptureForTheFullAmountIsAuthorizedWithoutAutoCapture()
  {
    // Arrange
    var (g, h) = Make(_ => Json(Intent("REQUIRES_CAPTURE")));

    // Act
    var o = await g.Authorize(Req());

    // Assert
    o.Kind.Should().Be(CardAuthKind.Authorized);
    o.IntentId.Should().Be("int_1");
    var create = h.Calls.First(c => c.Path.EndsWith("/create"));
    create.Body.Should().Contain($"ssa_{ChargeId:N}").And.Contain("\"currency\":\"SGD\"").And.Contain("seat_auth");
    var confirm = h.Calls.Single(c => c.Path.EndsWith("/confirm"));
    confirm.Body.Should().Contain("\"payment_consent_id\":\"cst_1\"").And.Contain("\"auto_capture\":false");
    confirm.Body.Should().Contain("https://site.test");
  }

  private static string Raw(string extra) =>
    $$"""{"id":"int_1","amount":26.4,"currency":"SGD","status":"REQUIRES_CAPTURE","merchant_order_id":"ssa_{{ChargeId:N}}"{{(extra.Contains("latest_payment_attempt") ? "" : ",\"latest_payment_attempt\":{\"status\":\"AUTHORIZED\",\"amount\":26.4,\"currency\":\"SGD\"}")}}{{extra}} }""";

  // what the gateway actually authorised must match what we asked for: anything else is a
  // partial authorisation that has to be cancelled, never a cleanly authorised seat
  public static TheoryData<string> MismatchedAuthorisations =>
    new()
    {
      { ",\"currency\":\"USD\"" },
      { ",\"captured_amount\":26.4" },
      { ",\"latest_payment_attempt\":{\"status\":\"AUTHORIZED\",\"amount\":10,\"currency\":\"SGD\"}" },
      { ",\"latest_payment_attempt\":{\"status\":\"AUTHORIZED\",\"amount\":26.4,\"currency\":\"MYR\"}" },
    };

  [Theory]
  [MemberData(nameof(MismatchedAuthorisations))]
  public async Task AnAuthorisationThatDoesNotMatchTheRequestIsAPartialThatMustBeVoided(string extra)
  {
    // Arrange
    var (g, _) = Make(_ => Json(Raw(extra)));
    // Act
    var o = await g.Authorize(Req());
    // Assert
    o.Kind.Should().Be(CardAuthKind.Declined);
    o.Code.Should().Be("partial_authorization");
    o.MustVoid.Should().BeTrue();
  }

  [Fact]
  public async Task AResponseAboutAnotherOrderIsUnknownAndNeverAuthorised()
  {
    // Arrange
    var other = $$"""{"id":"int_1","amount":26.4,"currency":"SGD","status":"REQUIRES_CAPTURE","merchant_order_id":"ssa_someone_else"}""";
    var (g, _) = Make(_ => Json(other));
    // Act
    var o = await g.Authorize(Req());
    // Assert
    o.Kind.Should().Be(CardAuthKind.Unknown);
    o.Code.Should().Be("intent_mismatch");
  }

  // silence is not consent: an attempt that does not state what it authorised never grants Buying
  public static TheoryData<string> UnverifiableAttempts =>
    new()
    {
      { "" },
      { "{\"status\":\"AUTHORIZED\"}" },
      { "{\"status\":\"AUTHORIZED\",\"amount\":26.4}" },
      { "{\"status\":\"AUTHORIZED\",\"currency\":\"SGD\"}" },
    };

  [Theory]
  [MemberData(nameof(UnverifiableAttempts))]
  public async Task AnAttemptThatDoesNotStateAmountAndCurrencyIsUnknownNeverAuthorized(string attempt)
  {
    // Arrange
    var json = attempt == "" ? $$"""{"id":"int_1","amount":26.4,"currency":"SGD","status":"REQUIRES_CAPTURE","merchant_order_id":"ssa_{{ChargeId:N}}"}""" : Raw(",\"latest_payment_attempt\":" + attempt);
    var (g, _) = Make(_ => Json(json));
    // Act
    var o = await g.Authorize(Req());
    // Assert
    o.Kind.Should().Be(CardAuthKind.Unknown);
    o.Code.Should().Be("attempt_unverified");
    o.IntentId.Should().Be("int_1");
  }

  [Fact]
  public async Task AMatchingAttemptAmountAndCurrencyIsAuthorized()
  {
    // Arrange
    var (g, _) = Make(_ => Json(Raw(",\"latest_payment_attempt\":{\"status\":\"AUTHORIZED\",\"amount\":26.4,\"currency\":\"SGD\"}")));
    // Act & Assert
    (await g.Authorize(Req())).Kind.Should().Be(CardAuthKind.Authorized);
  }

  [Fact]
  public async Task APartialAuthorisationIsADeclineThatMustBeVoided()
  {
    // Arrange
    var (g, _) = Make(_ => Json(Intent("REQUIRES_CAPTURE", amount: 10m)));
    // Act
    var o = await g.Authorize(Req());
    // Assert
    o.Kind.Should().Be(CardAuthKind.Declined);
    o.Code.Should().Be("partial_authorization");
    o.MustVoid.Should().BeTrue();
    o.IntentId.Should().Be("int_1");
  }

  public static TheoryData<string, string> SoftDeclinesAreDeclinesThatMustBeVoidedData =>
    new()
    {
      { "REQUIRES_CUSTOMER_ACTION", "authentication_required" },
      { "PENDING_REVIEW", "pending_review" },
    };

  [Theory]
  [MemberData(nameof(SoftDeclinesAreDeclinesThatMustBeVoidedData))]
  public async Task SoftDeclinesAreDeclinesThatMustBeVoided(string status, string code)
  {
    // Arrange
    var (g, _) = Make(_ => Json(Intent(status)));
    // Act
    var o = await g.Authorize(Req());
    // Assert
    o.Kind.Should().Be(CardAuthKind.Declined);
    o.Code.Should().Be(code);
    o.MustVoid.Should().BeTrue();
  }

  [Fact]
  public async Task AFailedAttemptCarriesTheGatewaysDeclineCode()
  {
    // Arrange
    var (g, _) = Make(_ =>
      Json(Intent("REQUIRES_PAYMENT_METHOD", attempt: """{"status":"FAILED","failure_code":"insufficient_funds"}"""))
    );
    // Act
    var o = await g.Authorize(Req());
    // Assert
    o.Kind.Should().Be(CardAuthKind.Declined);
    o.Code.Should().Be("insufficient_funds");
    o.MustVoid.Should().BeFalse();
  }

  [Fact]
  public async Task AnUnknownProviderDeclineCodeBecomesOtherAndNeverTravelsOn()
  {
    // Arrange: the code field carries free text with personal details
    var (g, _) = Make(_ =>
      Json(Intent("REQUIRES_PAYMENT_METHOD", attempt: """{"status":"FAILED","failure_code":"Declined for JANE DOE 4242424242424242"}"""))
    );
    // Act
    var o = await g.Authorize(Req());
    // Assert
    o.Kind.Should().Be(CardAuthKind.Declined);
    o.Code.Should().Be("other");
  }

  public static TheoryData<string> ADeclineDeliveredAsAnHttpErrorIsADeclineData =>
    new()
    {
      { "issuer_declined" },
      { "do_not_honor" },
      { "insufficient_funds" },
    };

  [Theory]
  [MemberData(nameof(ADeclineDeliveredAsAnHttpErrorIsADeclineData))]
  public async Task ADeclineDeliveredAsAnHttpErrorIsADecline(string code)
  {
    // Arrange
    var (g, _) = Make(_ => Json($$"""{"code":"{{code}}","message":"no"}""", HttpStatusCode.BadRequest));
    // Act
    var o = await g.Authorize(Req());
    // Assert
    o.Kind.Should().Be(CardAuthKind.Declined);
    o.Code.Should().Be(code);
  }

  [Fact]
  public async Task AServerErrorOnConfirmIsUnknownNeverADecline()
  {
    // Arrange
    var (g, _) = Make(_ => Json("boom", HttpStatusCode.InternalServerError));
    // Act
    var o = await g.Authorize(Req());
    // Assert
    o.Kind.Should().Be(CardAuthKind.Unknown);
    o.IntentId.Should().Be("int_1", "the intent exists so the worker can reconcile it");
  }

  [Fact]
  public async Task AnUnexpectedStatusIsUnknownNotGuessed()
  {
    // Arrange
    var (g, _) = Make(_ => Json(Intent("SUCCEEDED")));
    // Act & Assert
    (await g.Authorize(Req())).Kind.Should().Be(CardAuthKind.Unknown);
  }

  [Fact]
  public async Task AFailedLoginMeansNothingWasSent()
  {
    // Arrange
    var (g, h) = Make(_ => Json(Intent("REQUIRES_CAPTURE")), authOk: false);
    // Act
    var o = await g.Authorize(Req());
    // Assert
    o.Kind.Should().Be(CardAuthKind.NotSent);
    h.Calls.Should().BeEmpty();
  }

  [Fact]
  public async Task ARejectedCreateRequestIsNotSentNothingAuthorised()
  {
    // Arrange
    var (g, _) = Make(
      _ => Json(Intent("REQUIRES_CAPTURE")),
      onCreate: () => Json("""{"code":"validation_error","message":"bad"}""", HttpStatusCode.BadRequest)
    );
    // Act & Assert
    (await g.Authorize(Req())).Kind.Should().Be(CardAuthKind.NotSent);
  }

  [Fact]
  public async Task ATimeoutIsUnknown()
  {
    // Arrange
    var h = new Handler(_ => throw new TaskCanceledException());
    var client = new AirWallexClient(new Factory(h), new Auth(), NullLogger<AirWallexClient>.Instance);
    var g = new AirwallexCardPaymentGateway(client, new Brand(), NullLogger<AirwallexCardPaymentGateway>.Instance);
    // Act
    var o = await g.Authorize(Req(TimeSpan.FromMilliseconds(200)));
    // Assert
    o.Kind.Should().Be(CardAuthKind.Unknown);
  }

  [Fact]
  public async Task AVoidThatReturnsSuccessButLeavesTheIntentAuthorizedIsNotAVoid()
  {
    // HTTP 2xx on the cancel call, but the intent still says REQUIRES_CAPTURE
    // Arrange
    var (g, _) = Make(_ => Json(Intent("REQUIRES_CAPTURE")), onCreate: () => Json(Intent("REQUIRES_CAPTURE")));
    // Act & Assert
    (await g.Void(ChargeId, "int_1")).Should().BeFalse();
  }

  [Fact]
  public async Task InspectReadsTheIntentStateAndNullMeansTheGatewayHasNoSuchIntent()
  {
    // Arrange
    var (g, _) = Make(_ => Json(Intent("REQUIRES_CAPTURE")), onCreate: () => Json(Intent("CANCELLED")));
    // Act & Assert
    (await g.Inspect("int_1")).SuccessOrDefault()!.State.Should().Be(GatewayIntentState.Cancelled);

    // Arrange
    var (g2, _) = Make(_ => Json(Intent("REQUIRES_CAPTURE")), onCreate: () => Json("{}", HttpStatusCode.NotFound));
    // Act & Assert
    (await g2.Inspect("int_gone")).SuccessOrDefault().Should().BeNull();
  }

  [Fact]
  public async Task VoidCancelsTheIntentWithTheVoidRequestId()
  {
    // Arrange
    var (g, h) = Make(_ => Json(Intent("CANCELLED")), onCreate: () => Json(Intent("CANCELLED")));
    // Act & Assert
    (await g.Void(ChargeId, "int_1")).Should().BeTrue();
    // Assert
    var c = h.Calls.Single();
    c.Path.Should().EndWith("/payment_intents/int_1/cancel");
    c.Body.Should().Contain($"ssv_{ChargeId:N}");
  }

  [Fact]
  public async Task AFailedVoidReturnsFalse()
  {
    // Arrange
    var (g, _) = Make(_ => Json("x"), onCreate: () => Json("boom", HttpStatusCode.InternalServerError));
    // Act & Assert
    (await g.Void(ChargeId, "int_1")).Should().BeFalse();
  }

  // ---- capture: provider state decides, never the error status alone ----

  private static CardCharge Charge() =>
    new()
    {
      Id = ChargeId, BookingId = Guid.NewGuid(), SavedCardId = Guid.NewGuid(), UserId = "user-1", Amount = 26.4m,
      State = CardChargeState.Capturing, IntentId = "int_1", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
    };

  private static AirwallexCardPaymentGateway CaptureGateway(HttpStatusCode captureStatus, string captureBody, string intentNow)
  {
    var h = new Handler(r =>
      r.RequestUri!.AbsolutePath.EndsWith("/capture") ? Json(captureBody, captureStatus) : Json(intentNow)
    );
    var client = new AirWallexClient(new Factory(h), new Auth(), NullLogger<AirWallexClient>.Instance);
    return new AirwallexCardPaymentGateway(client, new Brand(), NullLogger<AirwallexCardPaymentGateway>.Instance);
  }

  [Fact]
  public async Task AnExpiredAttemptThatLeftTheIntentRequiringAPaymentMethodIsTerminalAndHoldsNothing()
  {
    // Arrange
    var g = CaptureGateway(
      HttpStatusCode.BadRequest,
      """{"code":"invalid_status_for_operation"}""",
      """{"id":"int_1","amount":26.4,"currency":"SGD","status":"REQUIRES_PAYMENT_METHOD","latest_payment_attempt":{"status":"EXPIRED"}}"""
    );

    // Act
    var o = await g.Capture(Charge());

    // Assert
    o.Kind.Should().Be(CaptureKind.Refused);
    o.HoldOpen.Should().BeFalse();
    o.Code.Should().Be("intent_expired");
  }

  [Fact]
  public async Task ATerminalPartialCaptureIsCapturedForWhatTheProviderTookNotLeftCapturing()
  {
    // Arrange
    var g = CaptureGateway(
      HttpStatusCode.OK,
      """{"id":"int_1","amount":26.4,"captured_amount":10,"currency":"SGD","status":"SUCCEEDED"}""",
      """{"id":"int_1","amount":26.4,"captured_amount":10,"currency":"SGD","status":"SUCCEEDED"}"""
    );

    // Act
    var o = await g.Capture(Charge());

    // Assert
    o.Kind.Should().Be(CaptureKind.Captured);
    o.Amount.Should().Be(10m);
  }

  [Fact]
  public async Task APartialCaptureThatTheCardAlsoRefusedIsRetriedNeverReleased()
  {
    // Arrange
    var g = CaptureGateway(
      HttpStatusCode.BadRequest,
      """{"code":"issuer_declined"}""",
      """{"id":"int_1","amount":26.4,"captured_amount":10,"currency":"SGD","status":"REQUIRES_CAPTURE"}"""
    );

    // Act
    var o = await g.Capture(Charge());

    // Assert
    o.Kind.Should().Be(CaptureKind.Unknown);
    o.HoldOpen.Should().BeFalse();
  }

  [Fact]
  public async Task InspectingAnIntentThatAnswersForAnotherOneFindsNothing()
  {
    // Arrange
    var h = new Handler(_ => Json("""{"id":"int_other","amount":26.4,"currency":"SGD","status":"SUCCEEDED"}"""));
    var client = new AirWallexClient(new Factory(h), new Auth(), NullLogger<AirWallexClient>.Instance);
    var gateway = new AirwallexCardPaymentGateway(client, new Brand(), NullLogger<AirwallexCardPaymentGateway>.Instance);

    // Act
    var seen = await gateway.Inspect("int_1");

    // Assert
    seen.IsSuccess().Should().BeTrue();
    seen.SuccessOrDefault().Should().BeNull();
  }

  [Fact]
  public async Task EvidenceAboutAnotherIntentNeverSettlesTheCharge()
  {
    // Arrange
    const string other = """{"id":"int_other","amount":26.4,"captured_amount":26.4,"currency":"SGD","status":"SUCCEEDED"}""";
    var g = CaptureGateway(HttpStatusCode.OK, other, other);

    // Act
    var o = await g.Capture(Charge());

    // Assert
    o.Kind.Should().Be(CaptureKind.Unknown);
  }

  [Fact]
  public async Task AnAuthErrorOnCaptureIsOperationalAndRetriedNotRefused()
  {
    // Arrange
    var g = CaptureGateway(HttpStatusCode.Unauthorized, """{"code":"unauthorized"}""", Intent("REQUIRES_CAPTURE"));

    // Act
    var o = await g.Capture(Charge());

    // Assert
    o.Kind.Should().Be(CaptureKind.Unknown);
  }

  [Fact]
  public async Task ALostResponseForACaptureThatHappenedIsRecoveredFromTheProviderState()
  {
    // Arrange
    var g = CaptureGateway(
      HttpStatusCode.InternalServerError,
      "",
      """{"id":"int_1","amount":26.4,"captured_amount":26.4,"currency":"SGD","status":"SUCCEEDED"}"""
    );

    // Act
    var o = await g.Capture(Charge());

    // Assert
    o.Kind.Should().Be(CaptureKind.Captured);
    o.Amount.Should().Be(26.4m);
  }

  [Fact]
  public async Task ACardRefusalWhileTheHoldIsOpenIsRefusedWithTheHoldToRelease()
  {
    // Arrange
    var g = CaptureGateway(HttpStatusCode.BadRequest, """{"code":"capture_declined"}""", Intent("REQUIRES_CAPTURE"));

    // Act
    var o = await g.Capture(Charge());

    // Assert
    o.Kind.Should().Be(CaptureKind.Refused);
    o.HoldOpen.Should().BeTrue();
  }

  [Fact]
  public async Task AnIntentCreatedWithoutAUsableReferenceIsNeverAuthorizedAndKeepsTheOrderReconcilable()
  {
    // Arrange
    var (g, h) = Make(_ => Json(Intent("REQUIRES_CAPTURE")), () => Json("""{"amount":26.4,"currency":"SGD","status":"REQUIRES_PAYMENT_METHOD"}""", HttpStatusCode.Created));

    // Act
    var o = await g.Authorize(Req());

    // Assert
    o.Kind.Should().Be(CardAuthKind.Unknown);
    o.IntentId.Should().BeNull();
    h.Calls.Should().NotContain(c => c.Path.EndsWith("/confirm"), "nothing can be confirmed without a reference");
  }

  [Fact]
  public async Task ACancelAnswerForAnotherIntentIsNotProofThatOursIsCancelled()
  {
    // Arrange
    var h = new Handler(r =>
      r.Method == HttpMethod.Post
        ? Json("""{"id":"int_other","amount":26.4,"currency":"SGD","status":"CANCELLED"}""")
        : Json("""{"id":"int_other","amount":26.4,"currency":"SGD","status":"CANCELLED"}""")
    );
    var g = new AirwallexCardPaymentGateway(
      new AirWallexClient(new Factory(h), new Auth(), NullLogger<AirWallexClient>.Instance),
      new Brand(),
      NullLogger<AirwallexCardPaymentGateway>.Instance
    );

    // Act
    var confirmed = await g.Void(ChargeId, "int_1");

    // Assert
    confirmed.Should().BeFalse();
  }
}
