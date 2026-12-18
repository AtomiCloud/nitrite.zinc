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

  private static (AirwallexWebhookService svc, Spy spy, AirwallexHmacCalculator calc) Make()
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
      new AirwallexWebhookService(null!, (IWithdrawalService)spy, null!, new AirwallexEventAdapter(), calc, NullLogger<AirwallexWebhookService>.Instance),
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

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken c)
    {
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
    public Task<Result<string>> GetToken() => Task.FromResult("tok".ToResult());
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
}
