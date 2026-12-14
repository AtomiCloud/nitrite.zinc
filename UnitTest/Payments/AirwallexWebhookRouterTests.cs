using System.Text.Json;
using App.Modules.Payments.Airwallex;
using CSharp_Result;
using Domain.Payment;
using Domain.Withdrawal;
using FluentAssertions;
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

    public Task<Result<Payment?>> UpdateById(Guid id, PaymentRecord record)
    {
      Updated = id;
      return Task.FromResult(new Result<Payment?>((Payment?)null));
    }

    public Task<Result<Payment>> CompleteById(Guid id, PaymentRecord record)
    {
      Completed = id;
      return Task.FromResult(new Result<Payment>((Payment)null!));
    }

    public Task<Result<IEnumerable<PaymentPrincipal>>> Search(PaymentSearch s) => throw new();

    public Task<Result<IEnumerable<CapturedPayment>>> ListCaptured(CapturedPaymentsQuery q) =>
      throw new();

    public Task<Result<Payment?>> GetById(Guid id) => throw new();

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
            WebhookKey = "k",
            ApiKey = "",
            BaseAddress = "",
            ClientId = "",
          },
        }
      )
    );
    var spy = new SpyPayments();
    var svc = new AirwallexWebhookService(
      spy,
      null!,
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
}
