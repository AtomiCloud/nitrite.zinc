using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using App.Modules.Payments.Airwallex;
using App.Modules.Withdrawals.Data;
using CSharp_Result;
using Domain.Exceptions;
using Domain.Withdrawal;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace UnitTest.Payments;

public class PayoutEventRoutingTests
{
  private static AirwallexEvent Event(string name, string requestId = "") =>
    new() { Name = name, Data = new AirwallexEventData { Object = new AirwallexEventDataObject { RequestId = requestId } } };

  [Theory]
  [InlineData("payout.transfer.paid", WebhookRoute.PayoutTransfer)]
  [InlineData("payout.transfer.failed", WebhookRoute.PayoutTransfer)]
  [InlineData("payout.transfer.sent", WebhookRoute.PayoutTransfer)]
  [InlineData("payout.transfer.processing", WebhookRoute.PayoutTransfer)]
  [InlineData("payout.transfer.scheduled", WebhookRoute.PayoutTransfer)]
  [InlineData("payout.transfer.cancelled", WebhookRoute.PayoutTransfer)]
  [InlineData("payout.transfer.funding.funded", WebhookRoute.Ignore)]
  [InlineData("payout.transfer.funding.failed", WebhookRoute.Ignore)]
  [InlineData("transfer.paid", WebhookRoute.Transfer)]
  [InlineData("payout.other", WebhookRoute.Ignore)]
  public void PayoutTransferEventsAreAPokeAndTheFundingSubEventsAreIgnored(string name, WebhookRoute want) =>
    AirwallexWebhookRouter.Classify(Event(name, "00000000-0000-0000-0000-000000000001-1")).Should().Be(want);

  [Theory]
  [InlineData("ssn_8f3a", WebhookRoute.PayNowOrder)]
  // a bare guid is a wallet deposit: a PayNow order never uses one
  [InlineData("11111111-1111-1111-1111-111111111111", WebhookRoute.Deposit)]
  public void APayNowOrderIntentHasItsOwnRouteAndNeverReachesTheDepositHandler(string requestId, WebhookRoute want) =>
    AirwallexWebhookRouter.Classify(Event("payment_intent.succeeded", requestId)).Should().Be(want);
}

public class PayoutEventShapeTests
{
  [Fact]
  public void TheLayoutHoldsKeyNamesOnlyNeverValues()
  {
    var body = """{"id":"evt_secret_value","name":"payout.transfer.paid","data":{"object":{"id":"trf_1","request_id":"req_1","beneficiary":{"bank_details":{"account_name":"Tan Mei Ling","account_routing_value1":"+65-91234567"}}}}}""";
    var s = PayoutEventShape.Read(body);
    s.Layout.Should().Contain("data{object{id,request_id,beneficiary{bank_details{account_name,account_routing_value1}}}}");
    s.Layout.Should().NotContain("Tan Mei Ling").And.NotContain("9123").And.NotContain("evt_secret_value").And.NotContain("trf_1");
  }

  [Fact]
  public void IdsAreFoundUnderDataObject()
  {
    var s = PayoutEventShape.Read("""{"data":{"object":{"id":"trf_1","request_id":"r1"}}}""");
    (s.TransferId, s.RequestId).Should().Be(("trf_1", "r1"));
  }

  [Fact]
  public void FlatEventsKeepRequestIdAndTransferIdAtTheRoot()
  {
    var s = PayoutEventShape.Read("""{"id":"evt_1","name":"payout.transfer.paid","request_id":"r3","transfer_id":"trf_3"}""");
    (s.TransferId, s.RequestId).Should().Be(("trf_3", "r3"));
  }

  [Fact]
  public void ARootIdIsNeverATransferIdEvenInAFlatEvent()
  {
    var s = PayoutEventShape.Read("""{"id":"evt_1","name":"payout.transfer.paid","request_id":"r4"}""");
    s.TransferId.Should().BeNull();
    s.RequestId.Should().Be("r4");
  }

  [Fact]
  public void NestedIdsWinOverRootOnes()
  {
    var s = PayoutEventShape.Read("""{"request_id":"root","transfer_id":"root_t","data":{"object":{"id":"trf_n","request_id":"nested"}}}""");
    (s.TransferId, s.RequestId).Should().Be(("trf_n", "nested"));
  }

  [Fact]
  public void IdsAreFoundDirectlyUnderDataWhenThereIsNoObject()
  {
    var s = PayoutEventShape.Read("""{"id":"evt_1","data":{"id":"trf_2","request_id":"r2","status":"PAID"}}""");
    (s.TransferId, s.RequestId).Should().Be(("trf_2", "r2"));
  }

  [Fact]
  public void TheEventIdOfTheEnvelopeIsNeverTakenForATransferId()
  {
    var s = PayoutEventShape.Read("""{"id":"evt_1","name":"payout.transfer.paid","data":{"status":"PAID"}}""");
    s.TransferId.Should().BeNull();
    s.RequestId.Should().BeNull();
  }

  [Theory]
  [InlineData(null)]
  [InlineData("")]
  [InlineData("not json")]
  [InlineData("[1,2]")]
  public void GarbageNeverThrows(string? raw) => PayoutEventShape.Read(raw).TransferId.Should().BeNull();
}

// payout.transfer.* never settles money from the body: it re-reads the payout through Reconcile (a GET at the gateway)
public class PayoutWebhookPokeTests
{
  private class Spy : DispatchProxy
  {
    public readonly List<string> Calls = [];
    public IReadOnlyList<Guid> Open = [];
    public Func<Guid, Result<WithdrawalPrincipal>>? OnReconcile;

    protected override object? Invoke(MethodInfo? m, object?[]? args)
    {
      Calls.Add(m!.Name + (m.Name == "Poke" ? ":" + args![0] : ""));
      return m.Name switch
      {
        "Search" => Task.FromResult(
          (Result<IEnumerable<WithdrawalPrincipal>>)(Open.Select(Principal).ToList() as IEnumerable<WithdrawalPrincipal>).ToResult()
        ),
        "Poke" => Task.FromResult(OnReconcile?.Invoke((Guid)args![0]!) ?? Principal((Guid)args![0]!).ToResult()),
        _ => throw new InvalidOperationException("the poke must never call " + m.Name),
      };
    }
  }

  private static WithdrawalPrincipal Principal(Guid id) =>
    new()
    {
      Id = id,
      CreatedAt = DateTime.UtcNow,
      Status = new WithdrawalStatus { Status = WithdrawStatus.Processing },
      Record = new WithdrawalRecord { Amount = 1m, Method = WithdrawalMethod.PayNow, PayNowNumber = "91234567" },
      Complete = null,
      Payout = null,
    };

  private sealed class Lines : ILogger<AirwallexWebhookService>
  {
    public readonly List<string> All = [];

    public IDisposable? BeginScope<TState>(TState state)
      where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      this.All.Add(formatter(state, exception) + " " + exception + " " + string.Join(",", (state as IEnumerable<KeyValuePair<string, object?>>)?.Select(kv => kv.Value) ?? []));
  }

  private static (AirwallexWebhookService svc, Spy spy, AirwallexHmacCalculator calc) Make(ILogger<AirwallexWebhookService>? logger = null)
  {
    AirwallexWebhookService.ResetBroadRecheckForTests();
    var spy = DispatchProxy.Create<IWithdrawalService, Spy>();
    var calc = new AirwallexHmacCalculator(
      Options.Create(
        new App.StartUp.Options.PaymentOption
        {
          Airwallex = new App.StartUp.Options.AirwallexOption { Enabled = true, WebhookKey = "k", ApiKey = "", BaseAddress = "", ClientId = "" },
        }
      )
    );
    return (
      new AirwallexWebhookService(null!, (IWithdrawalService)spy, null!, new AirwallexEventAdapter(), calc, logger ?? NullLogger<AirwallexWebhookService>.Instance),
      (Spy)(object)spy,
      calc
    );
  }

  private static async Task<Result<Unit>> Deliver(AirwallexWebhookService svc, AirwallexHmacCalculator calc, string body)
  {
    var raw = Encoding.UTF8.GetBytes(body);
    return await svc.ProcessRaw("1700000000000", raw, calc.Compute("1700000000000", raw).SuccessOrDefault()!);
  }

  [Fact]
  public async Task ABodyNamingOurPayoutRechecksThatOneWithdrawalAndNothingElse()
  {
    var (svc, spy, calc) = Make();
    var id = Guid.NewGuid();
    var r = await Deliver(svc, calc, """{"name":"payout.transfer.paid","data":{"object":{"id":"trf_1","request_id":"@ID-2","status":"PAID"}}}""".Replace("@ID", id.ToString()));
    r.IsSuccess().Should().BeTrue();
    spy.Calls.Should().Equal($"Poke:{id}");
  }

  [Fact]
  public async Task TheRequestIdIsFoundEvenWhenItSitsDirectlyUnderData()
  {
    var (svc, spy, calc) = Make();
    var id = Guid.NewGuid();
    var r = await Deliver(svc, calc, """{"name":"payout.transfer.sent","data":{"id":"trf_1","request_id":"@ID-1","status":"SENT"}}""".Replace("@ID", id.ToString()));
    r.IsSuccess().Should().BeTrue();
    spy.Calls.Should().Equal($"Poke:{id}");
  }

  [Fact]
  public async Task ABodyWithNoIdentifiablePayoutRechecksEveryOpenPayout()
  {
    var (svc, spy, calc) = Make();
    var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
    spy.Open = [a, b];
    var r = await Deliver(svc, calc, """{"name":"payout.transfer.paid","data":{"status":"PAID"}}""");
    r.IsSuccess().Should().BeTrue();
    spy.Calls.Should().Equal("Search", $"Poke:{a}", $"Poke:{b}");
  }

  [Fact]
  public async Task AnotherBodyWithNoIdWithinTheWindowDoesNotRepeatTheBroadRecheck()
  {
    var (svc, spy, calc) = Make();
    spy.Open = [Guid.NewGuid()];
    await Deliver(svc, calc, """{"name":"payout.transfer.sent","data":{"status":"SENT"}}""");
    var callsAfterFirst = spy.Calls.Count;
    var r = await Deliver(svc, calc, """{"name":"payout.transfer.paid","data":{"status":"PAID"}}""");
    r.IsSuccess().Should().BeTrue();
    spy.Calls.Count.Should().Be(callsAfterFirst, "the sweep covers the rest");
  }

  [Fact]
  public async Task AForeignRequestIdAlsoRechecksTheOpenPayoutsBecauseTheBodyIsNotTrusted()
  {
    var (svc, spy, calc) = Make();
    var a = Guid.NewGuid();
    spy.Open = [a];
    await Deliver(svc, calc, """{"name":"payout.transfer.paid","data":{"object":{"id":"trf_x","request_id":"made-by-hand"}}}""");
    spy.Calls.Should().Equal("Search", $"Poke:{a}");
  }

  [Fact]
  public async Task AMissingOrForeignGuidRequestIdFallsBackToTheBoundedOpenPayoutRecheck()
  {
    var (svc, spy, calc) = Make();
    var ghost = Guid.NewGuid();
    var open = Guid.NewGuid();
    spy.Open = [open];
    spy.OnReconcile = id => id == ghost ? new NotAPayNowPayoutException() : new WithdrawalPrincipalStub(id).Value;
    var r = await Deliver(svc, calc, """{"name":"payout.transfer.paid","data":{"object":{"request_id":"@ID-1"}}}""".Replace("@ID", ghost.ToString()));
    r.IsSuccess().Should().BeTrue();
    spy.Calls.Should().Equal($"Poke:{ghost}", "Search", $"Poke:{open}");
  }

  [Fact]
  public async Task ACardRefundTargetFallsBackToTheRecheckToo()
  {
    // Poke is PayNow-only: the service answers NotAPayNowPayoutException for a card refund, so the webhook falls back
    var (svc, spy, calc) = Make();
    var card = Guid.NewGuid();
    var open = Guid.NewGuid();
    spy.Open = [open];
    spy.OnReconcile = id => id == card ? new NotAPayNowPayoutException() : new WithdrawalPrincipalStub(id).Value;
    await Deliver(svc, calc, """{"name":"payout.transfer.paid","data":{"object":{"request_id":"@ID"}}}""".Replace("@ID", card.ToString()));
    spy.Calls.Should().Equal($"Poke:{card}", "Search", $"Poke:{open}");
  }

  [Fact]
  public async Task AnAlreadyDecidedTargetOfOursDoesNotFallBack()
  {
    var (svc, spy, calc) = Make();
    var id = Guid.NewGuid();
    spy.OnReconcile = _ => new InvalidWithdrawalOperationException("done", WithdrawStatus.Completed, WithdrawalOperations.Reconcile);
    await Deliver(svc, calc, """{"name":"payout.transfer.paid","data":{"object":{"request_id":"@ID-1"}}}""".Replace("@ID", id.ToString()));
    spy.Calls.Should().Equal($"Poke:{id}");
  }

  [Fact]
  public async Task AFlatEventWithRootRequestIdPokesThatWithdrawal()
  {
    var (svc, spy, calc) = Make();
    var id = Guid.NewGuid();
    await Deliver(svc, calc, """{"id":"evt_1","name":"payout.transfer.paid","request_id":"@ID-1","transfer_id":"trf_1"}""".Replace("@ID", id.ToString()));
    spy.Calls.Should().Equal($"Poke:{id}");
  }

  private const string Sentinel = "SENTINEL-9f3c";

  [Theory]
  [InlineData("""{"id":"evt_SENTINEL-9f3c","name":"payout.transfer.paid","request_id":"req_SENTINEL-9f3c","transfer_id":"trf_SENTINEL-9f3c"}""")]
  [InlineData("""{"id":"evt_SENTINEL-9f3c","name":"payout.transfer.paid","data":{"object":{"id":"trf_SENTINEL-9f3c","request_id":"req_SENTINEL-9f3c","beneficiary":{"bank_details":{"account_name":"Name SENTINEL-9f3c"}}}}}""")]
  [InlineData("""{"name":"payout.transfer.processing","data":{"id":"trf_SENTINEL-9f3c","request_id":"3f2504e0-4f89-11d3-9a0c-0305e82c3301-SENTINEL-9f3c"}}""")]
  [InlineData("""{"id":"evt_SENTINEL-9f3c","name":"payout.transfer.funding.funded","data":{"object":{"id":"fund_SENTINEL-9f3c","request_id":"req_SENTINEL-9f3c"}}}""")]
  [InlineData("""{"name":"payment_intent.succeeded","data":{"object":{"id":"int_SENTINEL-9f3c","request_id":"ssn_SENTINEL-9f3c"}}}""")]
  public async Task NoLogLineEverCarriesAnIdValueFromAPayoutFundingOrSsnEvent(string body)
  {
    var logs = new Lines();
    var (svc, spy, calc) = Make(logs);
    spy.Open = [];
    var r = await Deliver(svc, calc, body);
    r.IsSuccess().Should().BeTrue();
    logs.All.Should().NotBeEmpty("the route is logged");
    logs.All.Should().NotContain(l => l.Contains(Sentinel, StringComparison.Ordinal), "no provider-controlled id value is logged");
    logs.All.Should().NotContain(l => l.Contains("3f2504e0", StringComparison.Ordinal), "nor a withdrawal id");
  }

  [Fact]
  public async Task NoLogLineCarriesAWithdrawalIdWhenTheRecheckFails()
  {
    var logs = new Lines();
    var (svc, spy, calc) = Make(logs);
    var id = Guid.NewGuid();
    spy.OnReconcile = _ => new InvalidOperationException("gateway down");
    await Deliver(svc, calc, """{"name":"payout.transfer.paid","data":{"object":{"request_id":"@ID-1"}}}""".Replace("@ID", id.ToString()));
    logs.All.Should().NotBeEmpty();
    logs.All.Should().NotContain(l => l.Contains(id.ToString(), StringComparison.OrdinalIgnoreCase));
  }

  private sealed record WithdrawalPrincipalStub(Guid Id)
  {
    public Result<WithdrawalPrincipal> Value =>
      new WithdrawalPrincipal
      {
        Id = Id,
        CreatedAt = DateTime.UtcNow,
        Status = new WithdrawalStatus { Status = WithdrawStatus.Processing },
        Record = new WithdrawalRecord { Amount = 1m, Method = WithdrawalMethod.PayNow, PayNowNumber = "91234567" },
        Complete = null,
        Payout = null,
      }.ToResult();
  }

  [Fact]
  public async Task TheBodyStatusNeverSettlesAnything()
  {
    // 'PAID' in the body, but the only thing the poke may do is Reconcile (the spy throws on CompletePayout / FailPayout)
    var (svc, spy, calc) = Make();
    var id = Guid.NewGuid();
    var r = await Deliver(svc, calc, """{"name":"payout.transfer.paid","data":{"object":{"request_id":"@ID-1","status":"PAID"}}}""".Replace("@ID", id.ToString()));
    r.IsSuccess().Should().BeTrue();
    spy.Calls.Should().NotContain(c => c.StartsWith("CompletePayout") || c.StartsWith("FailPayout"));
  }

  [Fact]
  public async Task AnAlreadyDecidedWithdrawalOrAFailedLookupIsStillAcknowledged()
  {
    var (svc, spy, calc) = Make();
    var id = Guid.NewGuid();
    spy.OnReconcile = _ => new InvalidWithdrawalOperationException("done", WithdrawStatus.Completed, WithdrawalOperations.Reconcile);
    (await Deliver(svc, calc, """{"name":"payout.transfer.paid","data":{"object":{"request_id":"@ID-1"}}}""".Replace("@ID", id.ToString()))).IsSuccess().Should().BeTrue();
    spy.OnReconcile = _ => new InvalidOperationException("gateway down");
    (await Deliver(svc, calc, """{"name":"payout.transfer.paid","data":{"object":{"request_id":"@ID-1"}}}""".Replace("@ID", id.ToString()))).IsSuccess().Should().BeTrue();
  }

  [Fact]
  public async Task TheFundingSubEventsDoNothing()
  {
    var (svc, spy, calc) = Make();
    (await Deliver(svc, calc, """{"name":"payout.transfer.funding.funded","data":{"status":"FUNDED"}}""")).IsSuccess().Should().BeTrue();
    spy.Calls.Should().BeEmpty();
  }
}

public class PayNowPhoneRoutingTests
{
  private sealed class Handler : HttpMessageHandler
  {
    public string? Body;
    public int Called;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken c)
    {
      Called++;
      Body = r.Content == null ? null : await r.Content.ReadAsStringAsync(c);
      return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("""{"id":"trf_1","status":"SCHEDULED"}""", Encoding.UTF8, "application/json") };
    }
  }

  private sealed class Factory(HttpMessageHandler h) : IHttpClientFactory
  {
    public HttpClient CreateClient(string name) => new(h, false) { BaseAddress = new Uri("https://gateway.test/") };
  }

  private sealed class Auth : IGatewayAuthenticator
  {
    public int Calls;

    public Task<Result<string>> GetToken()
    {
      this.Calls++;
      return Task.FromResult("tok".ToResult());
    }
  }

  [Theory]
  [InlineData("91234567", "+65-91234567")]
  [InlineData("+6591234567", "+65-91234567")]
  [InlineData("+65-91234567", "+65-91234567")]
  [InlineData("65 9123 4567", "+65-91234567")]
  public void ThePayNowProxyIsPlus65DashEightDigits(string raw, string want) => AirwallexPayoutGateway.ToPayNowId(raw).Should().Be(want);

  [Fact]
  public async Task TheTransferUsesThePhoneNumberRoutingTheGatewayAccepts()
  {
    var h = new Handler();
    var gw = new AirwallexPayoutGateway(new AirWallexClient(new Factory(h), new Auth(), NullLogger<AirWallexClient>.Instance));
    var r = await gw.CreatePayout(new PayoutRequest { RequestId = "req-1", Amount = 5m, PayNowNumber = "91234567", LegalName = "Tan Mei Ling" });
    r.IsSuccess().Should().BeTrue();
    var bank = JsonDocument.Parse(h.Body!).RootElement.GetProperty("beneficiary").GetProperty("bank_details");
    bank.GetProperty("account_routing_type1").GetString().Should().Be("phone_number");
    bank.GetProperty("account_routing_value1").GetString().Should().Be("+65-91234567");
    bank.GetProperty("account_name").GetString().Should().Be("Tan Mei Ling");
    bank.GetProperty("local_clearing_system").GetString().Should().Be("FAST");
    h.Body.Should().NotContain("paynow_id");
  }

  // money columns load with scale 8; transfers/create rejects anything but 2 decimals (400 validation_failed,
  // SS staging 19 Dec 2026). Every amount we send to Airwallex goes out with exactly two.
  [Theory]
  [InlineData("14.00000000", "14.00")]
  [InlineData("0.01000000", "0.01")]
  [InlineData("5", "5.00")]
  [InlineData("9.6", "9.60")]
  [InlineData("12176.89", "12176.89")]
  public async Task TheTransferAmountIsSentWithExactlyTwoDecimals(string stored, string sent)
  {
    var h = new Handler();
    var gw = new AirwallexPayoutGateway(new AirWallexClient(new Factory(h), new Auth(), NullLogger<AirWallexClient>.Instance));
    var amount = decimal.Parse(stored, System.Globalization.CultureInfo.InvariantCulture);
    var r = await gw.CreatePayout(new PayoutRequest { RequestId = "req-1", Amount = amount, PayNowNumber = "91234567", LegalName = "Tan Mei Ling" });
    r.IsSuccess().Should().BeTrue();
    var field = JsonDocument.Parse(h.Body!).RootElement.GetProperty("transfer_amount");
    field.GetRawText().Should().Be(sent);
    field.GetDecimal().Should().Be(amount);
  }

  [Theory]
  [InlineData("14.00000000", "14.00")]
  [InlineData("1", "1.00")]
  [InlineData("9.60000000", "9.60")]
  public void EveryRequestAmountIsWrittenWithExactlyTwoDecimals(string stored, string sent)
  {
    var amount = decimal.Parse(stored, System.Globalization.CultureInfo.InvariantCulture);
    static string Of(object o, string name) => JsonDocument.Parse(JsonSerializer.Serialize(o, o.GetType())).RootElement.GetProperty(name).GetRawText();
    Of(new AirwallexCreateRefundReq { RequestId = "rf-1", PaymentIntentId = "int_1", Amount = amount, Reason = "R" }, "amount").Should().Be(sent);
    Of(new AirwallexCreateIntentReq { RequestId = Guid.NewGuid(), Amount = amount, Currency = "SGD", MerchantOrderId = Guid.NewGuid() }, "amount").Should().Be(sent);
    Of(new AirwallexCreateCardIntentReq { RequestId = "ssk_1", Amount = amount, Currency = "SGD", CustomerId = "cus_1", MerchantOrderId = "m" }, "amount").Should().Be(sent);
    Of(new AirwallexPayNowCreateReq { RequestId = "ssn_1", Amount = amount, Currency = "SGD", MerchantOrderId = "ssn_1" }, "amount").Should().Be(sent);
    Of(new AirwallexCaptureCardIntentReq { RequestId = "ssk_1", Amount = amount }, "amount").Should().Be(sent);
    Of(new AirwallexCaptureCardIntentReq { RequestId = "ssk_1", Amount = null }, "amount").Should().Be("null");
  }

  // never rounded and never a throw inside the send (that would read as an unknown outcome): written as it is,
  // so the gateway refuses it with a 4xx as it always did
  [Theory]
  [InlineData("1.005", "1.005")]
  [InlineData("14.00500000", "14.00500000")]
  [InlineData("-1.00000000", "-1.00")]
  public void ASubCentAmountIsWrittenUnroundedAndNeverThrows(string stored, string sent)
  {
    var amount = decimal.Parse(stored, System.Globalization.CultureInfo.InvariantCulture);
    var json = JsonSerializer.Serialize(new AirwallexCreateRefundReq { RequestId = "rf-1", PaymentIntentId = "int_1", Amount = amount, Reason = "R" });
    JsonDocument.Parse(json).RootElement.GetProperty("amount").GetRawText().Should().Be(sent);
  }

  [Theory]
  [InlineData("14.005")]
  [InlineData("0.001")]
  [InlineData("0")]
  [InlineData("-1.00")]
  public async Task ASubCentOrNonPositivePayoutIsRefusedAndNeverSent(string stored)
  {
    var h = new Handler();
    var auth = new Auth();
    var gw = new AirwallexPayoutGateway(new AirWallexClient(new Factory(h), auth, NullLogger<AirWallexClient>.Instance));
    var amount = decimal.Parse(stored, System.Globalization.CultureInfo.InvariantCulture);
    var r = await gw.CreatePayout(new PayoutRequest { RequestId = "req-1", Amount = amount, PayNowNumber = "91234567", LegalName = "Tan Mei Ling" });
    r.FailureOrDefault().Should().BeOfType<PayoutRejectedException>();
    h.Called.Should().Be(0);
    auth.Calls.Should().Be(0);
  }

  [Theory]
  [InlineData("14.005")]
  [InlineData("0")]
  public async Task ASubCentOrNonPositiveCardRefundIsRefusedAndNeverSent(string stored)
  {
    var h = new Handler();
    var auth = new Auth();
    var gw = new AirwallexRefundGateway(new AirWallexClient(new Factory(h), auth, NullLogger<AirWallexClient>.Instance));
    var amount = decimal.Parse(stored, System.Globalization.CultureInfo.InvariantCulture);
    var r = await gw.CreateRefund(new RefundRequest { RequestId = "rf-1", PaymentIntentId = "int_1", Amount = amount });
    r.FailureOrDefault().Should().BeOfType<RefundCreateFailedException>()
      .Which.Diagnostic.Should().Be(App.Modules.Pii.RefundDiagnostic.NotWholeCents);
    // staff see the fixed refusal, not "details hidden"
    App.Modules.Pii.RefundDiagnostic.Safe(((RefundCreateFailedException)r.FailureOrDefault()!).Diagnostic)
      .Should().Be(App.Modules.Pii.RefundDiagnostic.NotWholeCents);
    h.Called.Should().Be(0);
    auth.Calls.Should().Be(0);
  }
}

public class PayoutLookupIdentityTests
{
  private sealed class Routes(Dictionary<string, (HttpStatusCode, string)> answers) : HttpMessageHandler
  {
    public readonly List<string> Asked = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken c)
    {
      var path = r.RequestUri!.PathAndQuery.TrimStart('/');
      this.Asked.Add(path);
      var (code, body) = answers.TryGetValue(path, out var a) ? a : (HttpStatusCode.NotFound, "{}");
      return Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }
  }

  private sealed class Factory(HttpMessageHandler h) : IHttpClientFactory
  {
    public HttpClient CreateClient(string name) => new(h, false) { BaseAddress = new Uri("https://gateway.test/") };
  }

  private sealed class Auth : IGatewayAuthenticator
  {
    public Task<Result<string>> GetToken() => Task.FromResult("tok".ToResult());
  }

  private static AirwallexPayoutGateway Gw(Routes h) =>
    new(new AirWallexClient(new Factory(h), new Auth(), NullLogger<AirWallexClient>.Instance));

  [Fact]
  public async Task A_lookup_by_transfer_id_answered_with_another_transfer_is_an_error()
  {
    var h = new Routes(new() { ["api/v1/transfers/trf_1"] = (HttpStatusCode.OK, """{"id":"trf_2","status":"PAID","request_id":"ssp_a"}""") });

    (await Gw(h).GetPayoutStatus("ssp_a", "trf_1")).IsFailure().Should().BeTrue();
  }

  [Theory]
  [InlineData("""{"items":[{"id":"trf_9","status":"PAID","request_id":"ssp_other"}]}""")]
  [InlineData("""{"items":[{"id":"trf_9","status":"PAID"}]}""")]
  [InlineData("""{"items":[{"id":"trf_8","status":"PAID","request_id":"ssp_a"},{"id":"trf_9","status":"PAID","request_id":"ssp_b"}]}""")]
  public async Task A_request_id_lookup_answered_with_other_or_unnamed_transfers_is_an_error_not_NotFound(string body)
  {
    var h = new Routes(new() { ["api/v1/transfers?request_id=ssp_a"] = (HttpStatusCode.OK, body) });

    (await Gw(h).GetPayoutStatus("ssp_a", null)).IsFailure().Should().BeTrue();
  }

  [Theory]
  [InlineData(HttpStatusCode.NotFound, "{}")]
  [InlineData(HttpStatusCode.OK, "{}")]
  [InlineData(HttpStatusCode.OK, """{"items":null}""")]
  [InlineData(HttpStatusCode.OK, """{"items":[],"has_more":true}""")]
  public async Task An_incomplete_request_id_lookup_is_an_error_not_NotFound(HttpStatusCode code, string body)
  {
    var h = new Routes(new() { ["api/v1/transfers?request_id=ssp_a"] = (code, body) });

    (await Gw(h).GetPayoutStatus("ssp_a", null)).IsFailure().Should().BeTrue();
  }

  [Fact]
  public async Task A_transfer_naming_another_request_id_is_an_error()
  {
    var h = new Routes(new() { ["api/v1/transfers/trf_1"] = (HttpStatusCode.OK, """{"id":"trf_1","status":"PAID","request_id":"ssp_b"}""") });

    (await Gw(h).GetPayoutStatus("ssp_a", "trf_1")).IsFailure().Should().BeTrue();
  }

  [Fact]
  public async Task A_create_whose_claim_was_revoked_after_login_is_never_dispatched()
  {
    var h = new Routes([]);

    var r = await Gw(h).CreatePayout(new PayoutRequest
    {
      RequestId = "ssp_a", Amount = 5m, PayNowNumber = "91234567", StillOwned = () => Task.FromResult(false),
    });

    r.IsFailure().Should().BeTrue();
    h.Asked.Should().BeEmpty();
  }

  [Fact]
  public async Task Only_an_empty_request_id_lookup_is_NotFound()
  {
    var h = new Routes(new() { ["api/v1/transfers?request_id=ssp_a"] = (HttpStatusCode.OK, """{"items":[]}""") });

    (await Gw(h).GetPayoutStatus("ssp_a", null)).Get().Outcome.Should().Be(PayoutOutcome.NotFound);
  }

  [Fact]
  public async Task A_create_past_its_deadline_is_never_dispatched()
  {
    var h = new Routes([]);

    var r = await Gw(h).CreatePayout(new PayoutRequest
    {
      RequestId = "ssp_a", Amount = 5m, PayNowNumber = "91234567", NotAfter = DateTime.UtcNow.AddSeconds(-1),
    });

    r.IsFailure().Should().BeTrue();
    h.Asked.Should().BeEmpty();
  }

  [Fact]
  public async Task A_transfer_id_the_gateway_does_not_know_falls_back_to_the_request_id()
  {
    var h = new Routes(new()
    {
      ["api/v1/transfers?request_id=ssp_a"] = (HttpStatusCode.OK, """{"items":[{"id":"trf_9","status":"PAID","request_id":"ssp_a"}]}"""),
    });

    var r = (await Gw(h).GetPayoutStatus("ssp_a", "trf_1")).Get();

    r.Outcome.Should().Be(PayoutOutcome.Settled);
    r.ConfirmationNumber.Should().Be("trf_9");
    r.RequestId.Should().Be("ssp_a");
    h.Asked.Should().Equal("api/v1/transfers/trf_1", "api/v1/transfers?request_id=ssp_a");
  }
}
