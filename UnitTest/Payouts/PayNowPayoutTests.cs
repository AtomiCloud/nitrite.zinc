using System.Net;
using System.Text;
using System.Text.Json;
using App.Modules.Payments.Airwallex;
using App.Modules.Payouts.Data;
using CSharp_Result;
using Domain.Exceptions;
using Domain.Payout;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace UnitTest.Payouts;

public class PayNowMobileAndReferenceTests
{
  [Theory]
  [InlineData("91234567", "+6591234567")]
  [InlineData("+65 9123 4567", "+6591234567")]
  [InlineData("65-8123-4567", "+6581234567")]
  [InlineData("9123-4567", "+6591234567")]
  public void SingaporeMobilesAreNormalisedToE164(string raw, string expected) =>
    PayNowMobile.Normalize(raw).Should().Be(expected);

  [Theory]
  [InlineData(null)]
  [InlineData("")]
  [InlineData("61234567")] // landline: PayNow cannot use it
  [InlineData("9123456")] // too short
  [InlineData("+447911123456")] // not Singapore
  [InlineData("912345678")] // too long
  public void ThingsThatAreNotAPayNowMobileAreRefused(string? raw) => PayNowMobile.Normalize(raw).Should().BeNull();

  [Fact]
  public void TheGatewayProxyFormIsPlus65DashEightDigits() => PayNowMobile.ToProxy("+6591234567").Should().Be("+65-91234567");

  [Fact]
  public void MaskShowsOnlyTheLastFourDigits() => PayNowMobile.Mask("+6591234567").Should().Be("+65 ••••4567");

  [Fact]
  public void ASnatcherSealRefundReferenceKeepsTheFullTextWhenItFits()
  {
    // 35 chars: 'SNATCHERSEAL REFUND $5.50 AB12CD' is 32
    PayoutReference.Refund("SnatcherSeal", 5.5m, "AB12CD", 35).Should().Be("SNATCHERSEAL REFUND $5.50 AB12CD");
  }

  [Fact]
  public void WithTheSandboxVerified140LimitAFullGuidFitsTheOwnersFormat()
  {
    var id = "0a7b00b9-13f3-4141-836a-624291e97837";
    var r = PayoutReference.Refund("SnatcherSeal", 12.5m, id);
    r.Should().Be($"SNATCHERSEAL REFUND $12.50 {id}");
    r.Length.Should().BeLessThanOrEqualTo(140);
  }

  [Fact]
  public void ALongBookingRefShortensTheRestAndKeepsTheId()
  {
    var r = PayoutReference.Refund("SnatcherSeal", 123.45m, "5f0c2a9e1b7d", 35);
    r.Length.Should().BeLessThanOrEqualTo(35);
    r.Should().EndWith("5f0c2a9e1b7d");
    r.Should().Be("SNATCHERSEAL REFUND 5f0c2a9e1b7d");
  }

  [Fact]
  public void AGuidIdKeepsItsTailWhenNothingElseFits()
  {
    var id = "0a7b00b9-13f3-4141-836a-624291e97837"; // 36 chars: cannot fit whole in 35
    var r = PayoutReference.Refund("SnatcherSeal", 10m, id, 35);
    r.Length.Should().BeLessThanOrEqualTo(35);
    r.Should().StartWith("SN ").And.EndWith("624291e97837");
  }

  [Fact]
  public void ALargerLimitKeepsTheWholeBunnyBookerStyleText()
  {
    var r = PayoutReference.Refund("BunnyBooker", 20m, "abcd1234", 140);
    r.Should().Be("BUNNYBOOKER REFUND $20.00 abcd1234");
  }

  [Fact]
  public void UnsafeCharactersNeverReachTheBankStatement() =>
    PayoutReference.Refund("SnatcherSeal", 1m, "A<b>\n;C", 140).Should().NotContainAny("<", ">", "\n", ";");
}

public class PayNowPayoutClientTests
{
  private sealed class FakeGateway : IPayNowPayoutGateway
  {
    public readonly Dictionary<string, PayNowTransfer> ByRequest = [];
    public int BeneficiariesCreated;
    public int TransfersCreated;
    public Exception? CreateFails;
    // the create call fails ambiguously AFTER the gateway took it
    public bool LandThenFail;

    public Task<Result<string>> CreateBeneficiary(PayNowPayee payee)
    {
      this.BeneficiariesCreated++;
      return Task.FromResult($"ben_{this.BeneficiariesCreated}".ToResult());
    }

    public Task<Result<PayNowTransfer?>> FindTransfer(string requestId) =>
      Task.FromResult(this.ByRequest.GetValueOrDefault(requestId).ToResult());

    public Task<Result<PayNowTransfer>> CreateTransfer(string requestId, string beneficiaryId, decimal amount, string reference, string? remarks)
    {
      if (this.CreateFails is { } e && !this.LandThenFail)
        return Task.FromResult((Result<PayNowTransfer>)e);
      if (this.ByRequest.TryGetValue(requestId, out var dup))
        return Task.FromResult(dup.ToResult());
      this.TransfersCreated++;
      var t = new PayNowTransfer { Id = $"trf_{this.TransfersCreated}", RequestId = requestId, Status = "PROCESSING", Outcome = PayoutOutcome.InFlight };
      this.ByRequest[requestId] = t;
      return Task.FromResult(this.LandThenFail ? (Result<PayNowTransfer>)this.CreateFails! : t.ToResult());
    }

    public Task<Result<PayNowTransfer?>> GetTransfer(string transferId) =>
      Task.FromResult(this.ByRequest.Values.FirstOrDefault(x => x.Id == transferId).ToResult());
  }

  private static PayNowPayoutRequest Req(string key = "refund1", int attempt = 1, decimal amount = 12.5m) =>
    new()
    {
      PayoutKey = key,
      Attempt = attempt,
      Amount = amount,
      Reference = "SNATCHERSEAL REFUND $12.50 AB12CD",
      Payee = PayNowPayoutClient.Payee("Tan Mei Ling", "91234567").SuccessOrDefault()!,
    };

  [Fact]
  public async Task APayoutCreatesOneBeneficiaryAndOneTransferWithADeterministicRequestId()
  {
    var g = new FakeGateway();
    var r = (await new PayNowPayoutClient(g).Send(Req())).SuccessOrDefault()!;
    r.RequestId.Should().Be("ssp_refund1_1");
    r.BeneficiaryId.Should().Be("ben_1");
    r.Transfer.Outcome.Should().Be(PayoutOutcome.InFlight);
    g.TransfersCreated.Should().Be(1);
  }

  [Fact]
  public async Task TheSameRefundSentTwiceNeverPaysTwice()
  {
    var g = new FakeGateway();
    var c = new PayNowPayoutClient(g);
    var a = (await c.Send(Req())).SuccessOrDefault()!;
    var b = (await c.Send(Req())).SuccessOrDefault()!;
    b.Transfer.Id.Should().Be(a.Transfer.Id);
    g.TransfersCreated.Should().Be(1, "the second call finds the transfer of the same request id first");
    g.BeneficiariesCreated.Should().Be(1, "and does not even create another beneficiary");
  }

  [Fact]
  public async Task ConcurrentSendsOfTheSameRefundNeverCreateTwoTransfersAtTheGateway()
  {
    var g = new FakeGateway();
    var c = new PayNowPayoutClient(g);
    // the gateway itself dedupes on the request id (7-day window); the fake does too
    await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => c.Send(Req())));
    g.TransfersCreated.Should().Be(1);
  }

  [Fact]
  public async Task ADefinitiveRejectionFailsWithNothingCreated()
  {
    var g = new FakeGateway { CreateFails = new PayoutRejectedException("invalid_proxy") };
    var r = await new PayNowPayoutClient(g).Send(Req());
    r.FailureOrDefault().Should().BeOfType<PayoutRejectedException>();
    g.ByRequest.Should().BeEmpty();
  }

  [Fact]
  public async Task AnAmbiguousFailureThatDidLandIsRecoveredFromTheGateway()
  {
    var g = new FakeGateway { CreateFails = new HttpRequestException("timeout"), LandThenFail = true };
    var r = (await new PayNowPayoutClient(g).Send(Req())).SuccessOrDefault()!;
    r.Transfer.Id.Should().Be("trf_1");
    g.TransfersCreated.Should().Be(1);
  }

  [Fact]
  public async Task AnAmbiguousFailureThatDidNotLandIsRetriedWithTheSameRequestId()
  {
    var g = new FakeGateway { CreateFails = new HttpRequestException("timeout") };
    var c = new PayNowPayoutClient(g);
    (await c.Send(Req())).FailureOrDefault().Should().BeOfType<HttpRequestException>();
    g.CreateFails = null;
    var r = (await c.Send(Req())).SuccessOrDefault()!;
    r.RequestId.Should().Be("ssp_refund1_1");
    g.TransfersCreated.Should().Be(1);
  }

  [Fact]
  public async Task ANewAttemptIsANewRequestIdAndAnotherTransfer()
  {
    var g = new FakeGateway();
    var c = new PayNowPayoutClient(g);
    await c.Send(Req());
    var second = (await c.Send(Req(attempt: 2))).SuccessOrDefault()!;
    second.RequestId.Should().Be("ssp_refund1_2");
    g.TransfersCreated.Should().Be(2);
  }

  [Theory]
  [InlineData(0)]
  [InlineData(-1)]
  [InlineData(1.234)]
  public async Task AnInvalidAmountIsRefusedBeforeTheGateway(double amount)
  {
    var g = new FakeGateway();
    (await new PayNowPayoutClient(g).Send(Req(amount: (decimal)amount))).FailureOrDefault().Should().BeOfType<PayoutRejectedException>();
    g.BeneficiariesCreated.Should().Be(0);
  }

  [Fact]
  public void ThePayeeNeedsALegalNameAndASingaporeMobile()
  {
    PayNowPayoutClient.Payee("", "91234567").IsFailure().Should().BeTrue();
    PayNowPayoutClient.Payee("A", "91234567").IsFailure().Should().BeTrue();
    PayNowPayoutClient.Payee("Tan Mei Ling", "61234567").IsFailure().Should().BeTrue();
    var ok = PayNowPayoutClient.Payee("  Tan   Mei Ling ", "9123 4567").SuccessOrDefault()!;
    ok.LegalName.Should().Be("Tan Mei Ling");
    ok.Mobile.Should().Be("+6591234567");
  }

  [Fact]
  public void RequestIdsRoundTripTheRefundIdAndAttempt()
  {
    PayNowPayoutClient.Parse("ssp_3f2a9c_2").Should().Be(("3f2a9c", 2));
    PayNowPayoutClient.Parse("ssp_a_b_3").Should().Be(("a_b", 3));
    PayNowPayoutClient.Parse("00000000-0000-0000-0000-000000000000-1").Should().BeNull("not minted by us");
    PayNowPayoutClient.Parse("ssp_nope").Should().BeNull();
  }

  [Theory]
  [InlineData("PAID", PayoutOutcome.Paid)]
  [InlineData("paid", PayoutOutcome.Paid)]
  [InlineData("FAILED", PayoutOutcome.Failed)]
  [InlineData("CANCELLED", PayoutOutcome.Failed)]
  [InlineData("PROCESSING", PayoutOutcome.InFlight)]
  [InlineData("SENT", PayoutOutcome.InFlight)]
  [InlineData("IN_APPROVAL", PayoutOutcome.InFlight)]
  [InlineData("OVERDUE", PayoutOutcome.InFlight)]
  [InlineData(null, PayoutOutcome.InFlight)]
  public void TransferStatusesMapToOutcomes(string? status, PayoutOutcome expected) => PayNowStatuses.Map(status).Should().Be(expected);
}

public class AirwallexPayNowGatewayTests
{
  private sealed class Handler(Func<HttpRequestMessage, string?, HttpResponseMessage> answer) : HttpMessageHandler
  {
    public readonly List<(string Call, string? Body)> Calls = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken c)
    {
      var body = r.Content == null ? null : await r.Content.ReadAsStringAsync(c);
      this.Calls.Add(($"{r.Method} {r.RequestUri!.PathAndQuery}", body));
      return answer(r, body);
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

  private static HttpResponseMessage Json(string body, HttpStatusCode s = HttpStatusCode.OK) =>
    new(s) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

  private static (AirwallexPayNowGateway g, Handler h) Make(Func<HttpRequestMessage, string?, HttpResponseMessage> f)
  {
    var h = new Handler(f);
    return (new AirwallexPayNowGateway(new AirWallexClient(new Factory(h), new Auth(), NullLogger<AirWallexClient>.Instance)), h);
  }

  private static readonly PayNowPayee Payee = new() { LegalName = "Tan Mei Ling", Mobile = "+6591234567" };

  [Fact]
  public async Task TheBeneficiaryCarriesTheLegalNameAndThePayNowMobile()
  {
    var (g, h) = Make((_, _) => Json("""{"beneficiary_id":"ben_9"}""", HttpStatusCode.Created));
    (await g.CreateBeneficiary(Payee)).SuccessOrDefault().Should().Be("ben_9");
    var body = JsonDocument.Parse(h.Calls.Single().Body!).RootElement;
    body.GetProperty("transfer_methods")[0].GetString().Should().Be("LOCAL");
    var b = body.GetProperty("beneficiary");
    b.GetProperty("entity_type").GetString().Should().Be("PERSONAL");
    b.GetProperty("first_name").GetString().Should().Be("Tan");
    b.GetProperty("last_name").GetString().Should().Be("Mei Ling");
    var bank = b.GetProperty("bank_details");
    bank.GetProperty("account_name").GetString().Should().Be("Tan Mei Ling");
    bank.GetProperty("bank_country_code").GetString().Should().Be("SG");
    bank.GetProperty("account_currency").GetString().Should().Be("SGD");
    bank.GetProperty("account_routing_type1").GetString().Should().Be("phone_number");
    bank.GetProperty("account_routing_value1").GetString().Should().Be("+65-91234567");
    bank.GetProperty("local_clearing_system").GetString().Should().Be("FAST");
  }

  [Fact]
  public async Task AOneWordLegalNameStillHasBothNameParts()
  {
    var (g, h) = Make((_, _) => Json("""{"id":"ben_1"}""", HttpStatusCode.Created));
    await g.CreateBeneficiary(Payee with { LegalName = "Sukarno" });
    var b = JsonDocument.Parse(h.Calls.Single().Body!).RootElement.GetProperty("beneficiary");
    b.GetProperty("first_name").GetString().Should().Be("Sukarno");
    b.GetProperty("last_name").GetString().Should().Be("Sukarno");
  }

  [Fact]
  public async Task TheTransferIsSgdLocalWithTheReferenceAndTheInternalRemarks()
  {
    var (g, h) = Make((_, _) => Json("""{"id":"trf_1","request_id":"ssp_r_1","status":"NEW"}""", HttpStatusCode.Created));
    var t = (await g.CreateTransfer("ssp_r_1", "ben_9", 12.5m, "SNATCHERSEAL REFUND $12.50 AB12CD", "internal note")).SuccessOrDefault()!;
    t.Id.Should().Be("trf_1");
    t.Outcome.Should().Be(PayoutOutcome.InFlight);
    var b = JsonDocument.Parse(h.Calls.Single().Body!).RootElement;
    b.GetProperty("request_id").GetString().Should().Be("ssp_r_1");
    b.GetProperty("beneficiary_id").GetString().Should().Be("ben_9");
    b.GetProperty("source_currency").GetString().Should().Be("SGD");
    b.GetProperty("transfer_currency").GetString().Should().Be("SGD");
    b.GetProperty("transfer_amount").GetDecimal().Should().Be(12.5m);
    b.GetProperty("transfer_method").GetString().Should().Be("LOCAL");
    b.GetProperty("reference").GetString().Should().Be("SNATCHERSEAL REFUND $12.50 AB12CD");
    b.GetProperty("remarks").GetString().Should().Be("internal note");
    b.GetProperty("reason").GetString().Should().NotBeNullOrEmpty();
  }

  [Theory]
  [InlineData(HttpStatusCode.BadRequest, true)]
  [InlineData(HttpStatusCode.UnprocessableEntity, true)]
  [InlineData(HttpStatusCode.InternalServerError, false)]
  [InlineData(HttpStatusCode.TooManyRequests, false)]
  [InlineData(HttpStatusCode.RequestTimeout, false)]
  public async Task OnlyADefinitive4xxProvesNothingWasCreated(HttpStatusCode status, bool rejected)
  {
    var (g, _) = Make((_, _) => Json("""{"code":"validation_failed"}""", status));
    var f = (await g.CreateTransfer("ssp_r_1", "ben_9", 1m, "x", null)).FailureOrDefault();
    (f is PayoutRejectedException).Should().Be(rejected);
  }

  [Fact]
  public async Task ADuplicateRequestIdIsAmbiguousNotARejection()
  {
    // the gateway already has a transfer under this request id: the client must look it up, not give up
    var (g, _) = Make((_, _) => Json("""{"code":"duplicate_request_id"}""", HttpStatusCode.BadRequest));
    (await g.CreateTransfer("ssp_r_1", "ben_9", 1m, "x", null)).FailureOrDefault().Should().NotBeOfType<PayoutRejectedException>();
  }

  [Fact]
  public async Task FindByRequestIdTrustsOnlyAnExactMatch()
  {
    var (g, h) = Make((_, _) => Json("""{"items":[{"id":"trf_x","request_id":"ssp_other_1","status":"PAID"},{"id":"trf_1","request_id":"ssp_r_1","status":"PAID","fee_amount":0.5}]}"""));
    var t = (await g.FindTransfer("ssp_r_1")).SuccessOrDefault()!;
    t.Id.Should().Be("trf_1");
    t.Outcome.Should().Be(PayoutOutcome.Paid);
    t.Fee.Should().Be(0.5m);
    h.Calls.Single().Call.Should().Be("GET /api/v1/transfers?request_id=ssp_r_1");

    var (none, _) = Make((_, _) => Json("""{"items":[{"id":"trf_x","request_id":"ssp_other_1","status":"PAID"}]}"""));
    (await none.FindTransfer("ssp_r_1")).SuccessOrDefault().Should().BeNull();
  }

  [Fact]
  public async Task AFailedTransferKeepsTheGatewaysFailureCode()
  {
    var (g, _) = Make((_, _) => Json("""{"id":"trf_1","request_id":"ssp_r_1","status":"FAILED","failure_type":"INCORRECT_ROUTING","failure_reason":"90701: Account closed"}"""));
    var t = (await g.GetTransfer("trf_1")).SuccessOrDefault()!;
    t.Outcome.Should().Be(PayoutOutcome.Failed);
    t.FailureCode.Should().Be("INCORRECT_ROUTING");
    t.FailureDetail.Should().Be("90701: Account closed");
  }

  [Fact]
  public async Task AMissingTransferIsNullNotAnError()
  {
    var (g, _) = Make((_, _) => Json("""{"code":"resource_not_found"}""", HttpStatusCode.NotFound));
    (await g.GetTransfer("trf_none")).SuccessOrDefault().Should().BeNull();
  }

  private static AirwallexEvent Evt(string name, string requestId, string status, string id = "trf_1") =>
    new() { Name = name, Data = new AirwallexEventData { Object = new AirwallexEventDataObject { RequestId = requestId, Status = status, Id = id } } };

  [Theory]
  [InlineData("payout.transfer.paid", "PAID", PayoutOutcome.Paid)]
  [InlineData("transfer.paid", "PAID", PayoutOutcome.Paid)]
  [InlineData("payout.transfer.failed", "FAILED", PayoutOutcome.Failed)]
  [InlineData("payout.transfer.processing", "PROCESSING", PayoutOutcome.InFlight)]
  public void AWebhookOfOursMapsToTheRefundAndAttempt(string name, string status, PayoutOutcome outcome)
  {
    var (payoutKey, attempt, transfer) = AirwallexPayNowGateway.FromEvent(Evt(name, "ssp_refund9_2", status))!.Value;
    payoutKey.Should().Be("refund9");
    attempt.Should().Be(2);
    transfer.Outcome.Should().Be(outcome);
  }

  [Fact]
  public void WebhooksOfOtherThingsAreNotOurs()
  {
    AirwallexPayNowGateway.FromEvent(Evt("payout.transfer.paid", "11111111-1111-1111-1111-111111111111-1", "PAID")).Should().BeNull();
    AirwallexPayNowGateway.FromEvent(Evt("payment_intent.succeeded", "ssp_x_1", "SUCCEEDED")).Should().BeNull();
  }
}
