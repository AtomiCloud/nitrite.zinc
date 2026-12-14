using System.Text.Json;
using App.Modules.Payments.Airwallex;
using App.Modules.Payments.API.V1;
using CSharp_Result;
using Domain.Payment;
using Domain.Wallet;
using Domain.Withdrawal;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace UnitTest.Payments;

// Routing table of the Airwallex webhook (CARD-V1 section 2.1). Every event we
// do not own must be acknowledged with 200, never throw or fail binding.
public class AirwallexWebhookRouterTests
{
  private static AirwallexEvent Event(string name, string requestId, string status = "SUCCEEDED") =>
    new()
    {
      Name = name,
      Data = new AirwallexEventData
      {
        Object = new AirwallexEventDataObject
        {
          Id = "obj_1",
          RequestId = requestId,
          Status = status,
          Amount = 10m,
          CapturedAmount = 10m,
        },
      },
    };

  private static readonly string Bare = Guid.NewGuid().ToString();

  [Theory]
  [InlineData("transfer.paid", "anything", WebhookRoute.Transfer)]
  [InlineData("transfer.failed", "", WebhookRoute.Transfer)]
  [InlineData("refund.settled", "ssr_abc", WebhookRoute.CardRefund)]
  [InlineData("refund.failed", "ssr_abc", WebhookRoute.CardRefund)]
  [InlineData("refund.settled", "not-ours", WebhookRoute.WithdrawalRefund)]
  [InlineData("refund.accepted", "", WebhookRoute.WithdrawalRefund)]
  [InlineData("payment_intent.succeeded", "ssa_abc", WebhookRoute.CardCharge)]
  [InlineData("payment_intent.requires_capture", "ssa_abc", WebhookRoute.CardCharge)]
  [InlineData("payment_consent.verified", "x", WebhookRoute.CardConsent)]
  [InlineData("payment_consent.disabled", "", WebhookRoute.CardConsent)]
  [InlineData("payment_intent.succeeded", "dashboard-object", WebhookRoute.Ignore)]
  [InlineData("payment_intent.succeeded", "", WebhookRoute.Ignore)]
  [InlineData("something.else", "x", WebhookRoute.Ignore)]
  [InlineData("", "", WebhookRoute.Ignore)]
  public void Classify_follows_the_routing_table(string name, string requestId, WebhookRoute want)
  {
    AirwallexWebhookRouter.Classify(Event(name, requestId)).Should().Be(want);
  }

  [Fact]
  public void Bare_guid_payment_intent_is_a_deposit()
  {
    AirwallexWebhookRouter
      .Classify(Event("payment_intent.succeeded", Bare))
      .Should()
      .Be(WebhookRoute.Deposit);
  }

  [Fact]
  public void Prefixes_are_case_sensitive_so_a_guid_lookalike_never_matches_card_routes()
  {
    AirwallexWebhookRouter
      .Classify(Event("payment_intent.succeeded", "SSA_abc"))
      .Should()
      .Be(WebhookRoute.Ignore);
  }

  [Fact]
  public void Adapter_returns_null_id_instead_of_throwing_for_non_guid_request_id()
  {
    var (id, _, _) = new AirwallexEventAdapter().ProcessEvent(
      Event("payment_intent.succeeded", "ssa_123")
    );
    id.Should().BeNull();
  }

  [Fact]
  public void Adapter_parses_a_guid_request_id_as_before()
  {
    var (id, record, complete) = new AirwallexEventAdapter().ProcessEvent(
      Event("payment_intent.succeeded", Bare)
    );
    id.Should().Be(Guid.Parse(Bare));
    complete.Should().BeTrue();
    record.Status.Should().Be("SUCCEEDED");
  }

  [Theory]
  [InlineData("\"merchant_order_id\":\"ssa_9f2\"")]
  [InlineData("\"merchant_order_id\":\"3f2504e0-4f89-11d3-9a0c-0305e82c3301\"")]
  [InlineData("\"merchant_order_id\":\"\"")]
  [InlineData("\"merchant_order_id\":\"dashboard order #7\"")]
  public void Non_guid_merchant_order_id_binds(string field)
  {
    var json = "{\"name\":\"payment_intent.succeeded\",\"data\":{\"object\":{" + field + "}}}";
    var evt = JsonSerializer.Deserialize<AirwallexEvent>(json);
    evt.Should().NotBeNull();
    evt!.Data.Object.MerchantOrderId.Should().NotBeNull();
  }

  [Fact]
  public void Missing_merchant_order_id_defaults_to_empty()
  {
    var evt = JsonSerializer.Deserialize<AirwallexEvent>(
      "{\"name\":\"payment_consent.verified\",\"data\":{\"object\":{\"id\":\"cst_1\"}}}"
    );
    evt!.Data.Object.MerchantOrderId.Should().BeEmpty();
  }

  // ---- end to end through the service (valid signature, no collaborators) ----

  private sealed class SpyPayments : IPaymentService
  {
    public Guid? Updated;
    public Guid? Completed;
    public int CompleteCalls;
    public string? ExistingStatus;
    public Exception? CompleteFails;

    public Task<Result<Payment?>> GetById(Guid id) =>
      Task.FromResult(
        ExistingStatus == null
          ? new Result<Payment?>((Payment?)null)
          : new Result<Payment?>(
            (Payment?)
              new Payment
              {
                Transaction = null,
                Wallet = new WalletPrincipal
                {
                  Id = Guid.NewGuid(),
                  UserId = "u",
                  Record = new WalletRecord
                  {
                    Usable = 0,
                    WithdrawReserve = 0,
                    BookingReserve = 0,
                  },
                },
                Principal = new PaymentPrincipal
                {
                  Reference = new PaymentReference
                  {
                    Id = id,
                    ExternalReference = "int_1",
                    Gateway = "airwallex",
                  },
                  CreatedAt = DateTime.UtcNow,
                  Statuses = new(),
                  Record = new PaymentRecord
                  {
                    Amount = 10,
                    CapturedAmount = 10,
                    Currency = "SGD",
                    LastUpdated = DateTime.UtcNow,
                    Status = ExistingStatus,
                    AdditionalData = System.Text.Json.JsonDocument.Parse("{}"),
                  },
                },
              }
          )
      );

    public Task<Result<Payment?>> UpdateById(Guid id, PaymentRecord record)
    {
      Updated = id;
      return Task.FromResult(new Result<Payment?>((Payment?)null));
    }

    public Task<Result<Payment>> CompleteById(Guid id, PaymentRecord record)
    {
      CompleteCalls++;
      Completed = id;
      return Task.FromResult(
        CompleteFails != null
          ? new Result<Payment>(CompleteFails)
          : new Result<Payment>((Payment)null!)
      );
    }

    public Task<Result<IEnumerable<PaymentPrincipal>>> Search(PaymentSearch s) => throw new();

    public Task<Result<IEnumerable<CapturedPayment>>> ListCaptured(CapturedPaymentsQuery q) =>
      throw new();

    public Task<Result<Payment?>> GetByRef(string id) => throw new();

    public Task<Result<(PaymentPrincipal, PaymentSecret)>> Create(
      Guid w,
      decimal a,
      string c,
      Guid i
    ) => throw new();

    public Task<Result<Payment?>> UpdateByRef(string r, PaymentRecord rec) => throw new();

    public Task<Result<Payment>> CompleteByRef(string r, PaymentRecord rec) => throw new();

    public Task<Result<Unit?>> DeleteById(Guid id) => throw new();

    public Task<Result<Unit?>> DeleteByRef(string r) => throw new();
  }

  private static async Task<(bool ok, SpyPayments spy)> Send(AirwallexEvent evt)
  {
    var calc = new AirwallexHmacCalculator(
      Options.Create(
        new App.StartUp.Options.PaymentOption
        {
          Airwallex = new App.StartUp.Options.AirwallexOption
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
    var spy = new SpyPayments();
    var cards = new UnitTest.Cards.SpyCardService();
    var svc = new AirwallexWebhookService(
      spy,
      null!,
      cards,
      new AirwallexEventAdapter(),
      calc,
      NullLogger<AirwallexWebhookService>.Instance
    );
    const string ts = "1700000000000";
    const string payload = "{}";
    var sig = calc.Compute(ts, payload).SuccessOrDefault()!;
    var r = await svc.ProcessEvent(evt, ts, payload, sig);
    return (r.IsSuccess(), spy);
  }

  [Theory]
  [InlineData("payment_intent.succeeded", "ssa_abc")]
  [InlineData("payment_intent.created", "ssa_abc")]
  [InlineData("refund.settled", "ssr_abc")]
  [InlineData("payment_consent.verified", "")]
  [InlineData("payment_consent.verified", "ssa_x")]
  [InlineData("payment_intent.succeeded", "dashboard-intent")]
  [InlineData("payment_intent.succeeded", "")]
  [InlineData("totally.unknown", "x")]
  public async Task Events_we_do_not_own_return_200_and_touch_nothing(string name, string rid)
  {
    var (ok, spy) = await Send(Event(name, rid));
    ok.Should().BeTrue();
    spy.Updated.Should().BeNull();
    spy.Completed.Should().BeNull();
  }

  [Fact]
  public async Task Legacy_deposit_succeeded_still_completes_the_payment()
  {
    var (ok, spy) = await Send(Event("payment_intent.succeeded", Bare));
    ok.Should().BeTrue();
    spy.Completed.Should().Be(Guid.Parse(Bare));
    spy.Updated.Should().BeNull();
  }

  [Fact]
  public async Task Legacy_deposit_progress_still_updates_the_payment()
  {
    var (ok, spy) = await Send(Event("payment_intent.created", Bare, "REQUIRES_PAYMENT_METHOD"));
    ok.Should().BeTrue();
    spy.Updated.Should().Be(Guid.Parse(Bare));
    spy.Completed.Should().BeNull();
  }

  // ---- HTTP level: raw-body signature, 200 on success, retryable failures ----

  private static (PaymentController ctl, SpyPayments spy) Controller(
    string rawBody,
    string? signatureOverride = null,
    Action<SpyPayments>? arrange = null
  )
  {
    var calc = new AirwallexHmacCalculator(
      Options.Create(
        new App.StartUp.Options.PaymentOption
        {
          Airwallex = new App.StartUp.Options.AirwallexOption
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
    var spy = new SpyPayments();
    var cards = new UnitTest.Cards.SpyCardService();
    arrange?.Invoke(spy);
    var svc = new AirwallexWebhookService(
      spy,
      null!,
      cards,
      new AirwallexEventAdapter(),
      calc,
      NullLogger<AirwallexWebhookService>.Instance
    );
    var ctl = new PaymentController(null!, null!, null!, null!, svc, null!, null!);
    const string ts = "1700000000000";
    var http = new DefaultHttpContext();
    http.Request.Headers["x-timestamp"] = ts;
    http.Request.Headers["x-signature"] =
      signatureOverride ?? calc.Compute(ts, rawBody).SuccessOrDefault()!;
    http.Request.Body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(rawBody));
    ctl.ControllerContext = new ControllerContext { HttpContext = http };
    return (ctl, spy);
  }

  private static string Body(string name, string requestId, string extra = "") =>
    "{\n  \"id\" : \"evt_1\",\n  \"name\": \""
    + name
    + "\",\n  \"data\": { \"object\": {  \"id\": \"o_1\", \"request_id\": \""
    + requestId
    + "\", \"status\": \"SUCCEEDED\", \"amount\": 10.0, \"captured_amount\": 10.00"
    + extra
    + " } }\n}";

  [Fact]
  public async Task Ignored_event_is_acknowledged_with_200_not_204()
  {
    var (ctl, spy) = Controller(Body("payment_intent.succeeded", "ssa_9"));
    var res = await ctl.Webhook();
    res.Should().BeOfType<OkResult>().Which.StatusCode.Should().Be(200);
    spy.CompleteCalls.Should().Be(0);
  }

  [Fact]
  public async Task Successful_settlement_returns_200_and_credits_once()
  {
    var (ctl, spy) = Controller(Body("payment_intent.succeeded", Bare));
    (await ctl.Webhook()).Should().BeOfType<OkResult>();
    spy.CompleteCalls.Should().Be(1);
    spy.Completed.Should().Be(Guid.Parse(Bare));
  }

  [Fact]
  public async Task Pretty_printed_signed_body_verifies_over_the_original_bytes()
  {
    // whitespace, non-Guid merchant_order_id, extra unknown fields and a string
    // amount: none of it may stop a validly signed delivery reaching the router
    var raw = Body(
      "payment_consent.verified",
      "",
      ", \"merchant_order_id\": \"dashboard #7\", \"surprise\": {\"a\": [1, 2]}, \"descriptor\": \"caf\u00e9\""
    );
    var (ctl, _) = Controller(raw);
    (await ctl.Webhook()).Should().BeOfType<OkResult>();
  }

  [Fact]
  public async Task A_shape_the_typed_model_rejects_is_still_acknowledged_when_signed()
  {
    var raw =
      "{\"name\":\"payment_consent.verified\",\"data\":{\"object\":{\"id\":\"c1\",\"amount\":\"not-a-number\"}}}";
    var (ctl, spy) = Controller(raw);
    (await ctl.Webhook()).Should().BeOfType<OkResult>();
    spy.CompleteCalls.Should().Be(0);
  }

  [Fact]
  public async Task A_signed_non_object_body_is_acknowledged()
  {
    var (ctl, _) = Controller("[1,2,3]");
    (await ctl.Webhook()).Should().BeOfType<OkResult>();
  }

  [Fact]
  public async Task A_wrong_signature_is_403_and_never_echoes_a_digest()
  {
    var (ctl, spy) = Controller(
      Body("payment_intent.succeeded", Bare),
      signatureOverride: "deadbeef"
    );
    var res = await ctl.Webhook();
    res.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(403);
    spy.CompleteCalls.Should().Be(0);
    System
      .Text.Json.JsonSerializer.Serialize(ctl.HttpContext.Items.Values.Where(v => v is not null))
      .Should()
      .NotContain("deadbeef");
  }

  [Fact]
  public async Task A_body_changed_after_signing_is_rejected()
  {
    var (ctl, spy) = Controller(Body("payment_intent.succeeded", Bare));
    ctl.HttpContext.Request.Body = new MemoryStream(
      System.Text.Encoding.UTF8.GetBytes(Body("payment_intent.succeeded", Bare, ",\"x\":1"))
    );
    (await ctl.Webhook()).Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(403);
    spy.CompleteCalls.Should().Be(0);
  }

  [Fact]
  public async Task A_retryable_handler_failure_is_not_a_2xx()
  {
    var (ctl, _) = Controller(
      Body("payment_intent.succeeded", Bare),
      arrange: s => s.CompleteFails = new HttpRequestException("db down")
    );
    // an unmapped failure surfaces as a server error, so the gateway retries
    var act = async () => await ctl.Webhook();
    await act.Should().ThrowAsync<AggregateException>();
  }

  [Fact]
  public async Task A_replayed_success_for_an_already_credited_deposit_is_acknowledged_without_crediting_again()
  {
    var (ctl, spy) = Controller(
      Body("payment_intent.succeeded", Bare),
      arrange: s => s.ExistingStatus = "SUCCEEDED"
    );
    (await ctl.Webhook()).Should().BeOfType<OkResult>();
    spy.CompleteCalls.Should().Be(0);
  }

  [Fact]
  public async Task A_success_for_a_not_yet_credited_deposit_still_credits()
  {
    var (ctl, spy) = Controller(
      Body("payment_intent.succeeded", Bare),
      arrange: s => s.ExistingStatus = "REQUIRES_PAYMENT_METHOD"
    );
    (await ctl.Webhook()).Should().BeOfType<OkResult>();
    spy.CompleteCalls.Should().Be(1);
  }

  [Fact]
  public async Task A_success_event_with_no_captured_amount_is_never_credited()
  {
    var raw =
      "{\"name\":\"payment_intent.succeeded\",\"data\":{\"object\":{\"request_id\":\""
      + Bare
      + "\",\"status\":\"SUCCEEDED\",\"amount\":\"10\"}}}";
    var (ctl, spy) = Controller(raw);
    (await ctl.Webhook()).Should().BeOfType<OkResult>();
    spy.CompleteCalls.Should().Be(0);
  }
}
