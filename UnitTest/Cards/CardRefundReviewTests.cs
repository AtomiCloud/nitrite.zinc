using System.Net;
using System.Security.Claims;
using System.Text;
using App.Modules.Cards.API.V1;
using App.Modules.Payments.Airwallex;
using App.Modules.Withdrawals.Data;
using App.StartUp.Options;
using App.StartUp.Services.Auth;
using CSharp_Result;
using Domain.Booking;
using Domain.Card;
using Domain.Exceptions;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace UnitTest.Cards;

// WP7 review round: the webhook is only acknowledged once it is decided, the admin routes survive Card.Enabled=off,
// and nothing a card gateway says reaches a log or an error text.
public class CardRefundReviewTests
{
  // ---- webhook: transient failures are never acknowledged ----

  private sealed class StubRefunds(RefundEventResult answer) : ICardRefunds
  {
    public Task<Result<CardRefund?>> RecordDue(Guid bookingId, decimal amount) => throw new NotImplementedException();

    public Task<Result<CardRefund?>> StartRequest(Guid bookingId, string attemptId) => throw new NotImplementedException();

    public Task Send(CardRefund refund) => throw new NotImplementedException();

    public Task<RefundEventResult> OnEvent(string requestId, string? gatewayRefundId, string status) => Task.FromResult(answer);

    public Task<Result<CardRefund?>> ForBooking(Guid bookingId) => throw new NotImplementedException();

    public Task<int> RetryOpen(DateTime olderThan, int limit = 50) => throw new NotImplementedException();

    public Task<Result<CardRefundStatus?>> AdminRetry(Guid id) =>
      Task.FromResult(((CardRefundStatus?)CardRefundStatus.Accepted).ToResult());

    public Task<Result<IReadOnlyList<CardRefund>>> List(CardRefundStatus status, int limit)
    {
      IReadOnlyList<CardRefund> none = [];
      return Task.FromResult(none.ToResult());
    }

    public Task NotifyTerminated(Booking booking, CardRefund refund) => throw new NotImplementedException();
  }

  private static async Task<Result<Unit>> Webhook(RefundEventResult answer)
  {
    var calc = new AirwallexHmacCalculator(
      Options.Create(
        new PaymentOption
        {
          Airwallex = new AirwallexOption
          {
            Enabled = true,
            WebhookKey = "k",
            ApiKey = "",
            BaseAddress = "",
            ClientId = "",
          },
        }
      )
    );
    var svc = new AirwallexWebhookService(
      null!,
      null!,
      new SpyCardService(),
      new AirwallexEventAdapter(),
      calc,
      NullLogger<AirwallexWebhookService>.Instance,
      cardRefunds: new StubRefunds(answer)
    );
    var evt = new AirwallexEvent
    {
      Name = "refund.failed",
      Data = new AirwallexEventData
      {
        Object = new AirwallexEventDataObject { Id = "rf_1", RequestId = "ssr_0123456789abcdef0123456789abcdef" },
      },
    };
    const string ts = "1700000000000";
    return await svc.ProcessEvent(evt, ts, "{}", calc.Compute(ts, "{}").SuccessOrDefault()!);
  }

  [Fact]
  public async Task A_refund_event_that_could_not_be_decided_is_not_acknowledged_so_the_gateway_redelivers_it()
  {
    var r = await Webhook(RefundEventResult.Retry);

    r.IsFailure().Should().BeTrue();
    r.FailureOrDefault().Should().BeOfType<CardOperationException>().Which.Kind.Should().Be(CardFailureKind.Unavailable);
  }

  [Theory]
  [InlineData(RefundEventResult.Applied)]
  [InlineData(RefundEventResult.Ignored)]
  public async Task A_decided_refund_event_is_acknowledged(RefundEventResult answer) => (await Webhook(answer)).IsSuccess().Should().BeTrue();

  // ---- admin routes stay available when card activity is switched off ----

  private sealed class NoAuth : IAuthHelper
  {
    public bool HasAll(ClaimsPrincipal? user, string field, params string[] scopes) => false;

    public bool HasAny(ClaimsPrincipal? user, string field, params string[] scopes) => false;

    public IEnumerable<string> FieldToScope(ClaimsPrincipal? user, string field) => [];

    public ILogger<IAuthHelper> Logger => NullLogger<IAuthHelper>.Instance;
  }

  private static CardController AdminController(bool enabled)
  {
    var h = new CardHarness();
    var ctl = new CardController(
      h.Service,
      Options.Create(new PaymentOption { Card = new CardOption { Enabled = enabled } }),
      new NoAuth(),
      new FakeChargeRepo(TimeProvider.System),
      new CardSettlement(new FakeChargeRepo(TimeProvider.System), new FakePayGateway(), null!, NullLogger<CardSettlement>.Instance),
      new StubRefunds(RefundEventResult.Applied)
    )
    {
      ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
    };
    return ctl;
  }

  [Fact]
  public async Task The_admin_refund_list_and_retry_still_work_when_Card_Enabled_is_off()
  {
    var ctl = AdminController(enabled: false);

    var list = await ctl.Refunds();
    var retry = await ctl.RetryRefund(Guid.NewGuid());

    list.Result.Should().BeOfType<OkObjectResult>();
    var body = retry.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<CardRefundRetryRes>().Subject;
    body.Reopened.Should().BeTrue();
    body.Status.Should().Be("Accepted", "the real outcome, not a bare true");
  }

  // ---- no provider text in logs or errors ----

  private sealed class Captured : ILogger<AirWallexClient>
  {
    public readonly List<string> Lines = [];

    public IDisposable? BeginScope<TState>(TState state)
      where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
      this.Lines.Add(formatter(state, exception));
      if (exception != null)
        this.Lines.Add(exception.ToString());
    }
  }

  private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
  {
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
      Task.FromResult(answer(request));
  }

  private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
  {
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false) { BaseAddress = new Uri("https://gateway.test/") };
  }

  private sealed class Login : IGatewayAuthenticator
  {
    public Task<Result<string>> GetToken() => Task.FromResult("tok".ToResult());
  }

  private const string Secret = "4242424242424242 jane.doe@example.com";

  private static HttpResponseMessage Reply(string body, HttpStatusCode code) => new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

  private static string Everything(Captured log, params Exception?[] errors) =>
    string.Join("\n", log.Lines) + "\n" + string.Join("\n", errors.Select(e => e?.ToString()));

  [Fact]
  public async Task A_rejected_refund_create_logs_no_response_body_and_its_error_text_has_none()
  {
    var log = new Captured();
    var client = new AirWallexClient(new Factory(new Handler(_ => Reply($$"""{"code":"validation_error","message":"{{Secret}}"}""", HttpStatusCode.BadRequest))), new Login(), log);

    var r = await client.CreateRefund(new AirwallexCreateRefundReq { RequestId = "ssr_1", PaymentIntentId = "int_1", Amount = 1, Reason = "x" });

    r.IsFailure().Should().BeTrue();
    var shown = Everything(log, r.FailureOrDefault());
    shown.Should().NotContain("4242").And.NotContain("jane.doe");
    ((RefundCreateFailedException)r.FailureOrDefault()!).Message.Should().Contain("400");
  }

  [Theory]
  [InlineData("validation_error", "Airwallex rejected the refund (HTTP 400, validation_error)")]
  [InlineData("jane_doe_4242", "Airwallex rejected the refund (HTTP 400, other)")]
  public async Task The_stored_refund_diagnostic_holds_the_status_and_a_known_code_but_never_the_gateway_message(string code, string expected)
  {
    var log = new Captured();
    var body = $$"""{"code":"{{code}}","message":"{{Secret}}","details":[{"x":"{{Secret}}"}]}""";
    var client = new AirWallexClient(new Factory(new Handler(_ => Reply(body, HttpStatusCode.BadRequest))), new Login(), log);

    var r = await client.CreateRefund(new AirwallexCreateRefundReq { RequestId = "ssr_1", PaymentIntentId = "int_1", Amount = 1, Reason = "x" });

    var failure = (RefundCreateFailedException)r.FailureOrDefault()!;
    failure.Diagnostic.Should().Be(expected);
    failure.Diagnostic.Should().NotContain("4242").And.NotContain("jane");
  }

  [Fact]
  public async Task A_non_json_refund_rejection_stores_the_status_only()
  {
    var client = new AirWallexClient(new Factory(new Handler(_ => Reply($"<html>{Secret}</html>", HttpStatusCode.BadGateway))), new Login(), new Captured());

    var r = await client.CreateRefund(new AirwallexCreateRefundReq { RequestId = "ssr_1", PaymentIntentId = "int_1", Amount = 1, Reason = "x" });

    ((RefundCreateFailedException)r.FailureOrDefault()!).Diagnostic.Should().Be("Airwallex rejected the refund (HTTP 502)");
  }

  [Fact]
  public async Task A_refund_lookup_with_a_malformed_arn_still_settles_and_just_drops_the_arn()
  {
    var body = """{"id":"rf_1","status":"SETTLED","amount":1,"acquirer_reference_number":"ARN jane.doe@example.com"}""";
    var gateway = new AirwallexRefundGateway(new AirWallexClient(new Factory(new Handler(_ => Reply(body, HttpStatusCode.OK))), new Login(), new Captured()));

    var r = (await gateway.GetRefundStatus("rf_1")).SuccessOrDefault()!;

    r.Outcome.ToString().Should().Be("Settled");
    r.AcquirerReferenceNumber.Should().BeNull();
  }

  [Theory]
  [InlineData("ACCEPTED", "ACCEPTED", "InFlight")]
  [InlineData("received", "RECEIVED", "InFlight")]
  [InlineData("ACCEPTED_FOR jane.doe@example.com 4242424242424242", "UNRECOGNIZED", "InFlight")]
  [InlineData("SETTLED", "SETTLED", "Settled")]
  [InlineData("FAILED", "FAILED", "Failed")]
  public async Task The_refund_lookup_keeps_only_a_fixed_progress_word_and_never_the_gateways_text(string status, string expectedWord, string expectedOutcome)
  {
    var body = $$"""{"id":"rf_1","status":"{{status}}","amount":1,"acquirer_reference_number":"ARN1"}""";
    var gateway = new AirwallexRefundGateway(new AirWallexClient(new Factory(new Handler(_ => Reply(body, HttpStatusCode.OK))), new Login(), new Captured()));

    var r = (await gateway.GetRefundStatus("rf_1")).SuccessOrDefault()!;

    r.GatewayStatus.Should().Be(expectedWord);
    r.Outcome.ToString().Should().Be(expectedOutcome);
    r.GatewayStatus.Should().NotContain("jane").And.NotContain("4242");
  }

  [Fact]
  public async Task A_refund_create_answer_that_cannot_be_parsed_logs_and_returns_only_the_exception_type()
  {
    var log = new Captured();
    var client = new AirWallexClient(new Factory(new Handler(_ => Reply($$"""{"amount":"{{Secret}}" nope""", HttpStatusCode.Created))), new Login(), log);

    var r = await client.CreateRefund(new AirwallexCreateRefundReq { RequestId = "ssr_1", PaymentIntentId = "int_1", Amount = 1, Reason = "x" });

    r.IsFailure().Should().BeTrue();
    Everything(log, r.FailureOrDefault()).Should().NotContain("4242").And.NotContain("jane.doe").And.NotContain("nope");
  }

  [Fact]
  public async Task A_failed_or_unparseable_refund_lookup_logs_nothing_the_gateway_said()
  {
    foreach (var (code, body) in new[] { (HttpStatusCode.InternalServerError, $$"""{"message":"{{Secret}}"}"""), (HttpStatusCode.OK, $$"""{"amount": "{{Secret}}" bad""") })
    {
      var log = new Captured();
      var client = new AirWallexClient(new Factory(new Handler(_ => Reply(body, code))), new Login(), log);

      var r = await client.GetRefund("rf_1");

      r.IsFailure().Should().BeTrue();
      Everything(log, r.FailureOrDefault()).Should().NotContain("4242").And.NotContain("jane.doe").And.NotContain("bad");
    }
  }

  [Fact]
  public async Task A_failed_or_unparseable_refund_listing_logs_nothing_the_gateway_said()
  {
    foreach (var (code, body) in new[] { (HttpStatusCode.BadGateway, $$"""{"message":"{{Secret}}"}"""), (HttpStatusCode.OK, $$"""{"items": "{{Secret}}" bad""") })
    {
      var log = new Captured();
      var client = new AirWallexClient(new Factory(new Handler(_ => Reply(body, code))), new Login(), log);

      var r = await client.ListRefundsByPaymentIntent("int_1");

      r.IsFailure().Should().BeTrue();
      Everything(log, r.FailureOrDefault()).Should().NotContain("4242").And.NotContain("jane.doe").And.NotContain("bad");
    }
  }
}
