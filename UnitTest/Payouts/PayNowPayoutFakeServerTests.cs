using System.Net.Http.Json;
using App.Modules.Payments.Airwallex;
using App.Modules.Payouts.Data;
using CSharp_Result;
using Domain.Exceptions;
using Domain.Payout;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace UnitTest.Payouts;

// PayNowPayoutClient -> AirwallexPayNowGateway -> real HTTP -> scripts/fake-airwallex (no mocks in between).
// Opt-in: ZINC_TEST_FAKE_AIRWALLEX (e.g. http://127.0.0.1:9989/, started with FAKE_AIRWALLEX_PORT=9989 bun scripts/fake-airwallex/server.ts).
public class PayNowPayoutFakeServerTests
{
  private static readonly string? Fake = Environment.GetEnvironmentVariable("ZINC_TEST_FAKE_AIRWALLEX");

  private sealed class Factory(HttpClient c) : IHttpClientFactory
  {
    public HttpClient CreateClient(string name) => c;
  }

  private sealed class Auth : IGatewayAuthenticator
  {
    public Task<Result<string>> GetToken() => Task.FromResult("tok".ToResult());
  }

  private static (PayNowPayoutClient client, HttpClient http) Make()
  {
    var http = new HttpClient { BaseAddress = new Uri(Fake!) };
    var aw = new AirWallexClient(new Factory(http), new Auth(), NullLogger<AirWallexClient>.Instance);
    return (new PayNowPayoutClient(new AirwallexPayNowGateway(aw)), http);
  }

  private static PayNowPayoutRequest Req(string key, decimal amount = 5.5m, string mobile = "91234567") =>
    new()
    {
      PayoutKey = key,
      Amount = amount,
      Reference = PayoutReference.Refund("SnatcherSeal", amount, key[..6]),
      Remarks = "refund " + key,
      Payee = PayNowPayoutClient.Payee("Tan Mei Ling", mobile).SuccessOrDefault()!,
    };

  [Fact]
  public async Task ARefundPayoutIsCreatedOnceAndFollowsTheTransferToPaid()
  {
    if (Fake == null)
      return;
    var (c, http) = Make();
    var key = Guid.NewGuid().ToString("N");
    var first = (await c.Send(Req(key))).SuccessOrDefault()!;
    first.Transfer.Outcome.Should().Be(PayoutOutcome.InFlight);
    // sending it again (a retry, a double trigger) never creates a second transfer
    var again = (await c.Send(Req(key))).SuccessOrDefault()!;
    again.Transfer.Id.Should().Be(first.Transfer.Id);

    // the gateway moves it: processing -> paid
    (await http.PostAsJsonAsync($"_fake/transfers/{first.Transfer.Id}/transition", new { status = "paid", webhook = false })).EnsureSuccessStatusCode();
    var seen = (await c.Status(first.RequestId, first.Transfer.Id)).SuccessOrDefault()!;
    seen.Outcome.Should().Be(PayoutOutcome.Paid);
    // and the request id alone finds it too (no transfer id stored yet)
    (await c.Status(first.RequestId, null)).SuccessOrDefault()!.Id.Should().Be(first.Transfer.Id);
  }

  [Fact]
  public async Task AFailedTransferIsReportedWithItsFailureCodeAndANewAttemptPaysOnce()
  {
    if (Fake == null)
      return;
    var (c, http) = Make();
    var key = Guid.NewGuid().ToString("N");
    var first = (await c.Send(Req(key))).SuccessOrDefault()!;
    (await http.PostAsJsonAsync($"_fake/transfers/{first.Transfer.Id}/transition", new { status = "failed", failureType = "ACCOUNT_CLOSED", webhook = false })).EnsureSuccessStatusCode();
    var failed = (await c.Status(first.RequestId, first.Transfer.Id)).SuccessOrDefault()!;
    failed.Outcome.Should().Be(PayoutOutcome.Failed);
    failed.FailureCode.Should().Be("ACCOUNT_CLOSED");

    // the same attempt is dead: a retry with the same key is the SAME request id and so the same failed transfer
    (await c.Send(Req(key))).SuccessOrDefault()!.Transfer.Outcome.Should().Be(PayoutOutcome.Failed);
    // only an explicit next attempt (after the admin fixed the payee) makes a new transfer
    var second = (await c.Send(Req(key) with { Attempt = 2 })).SuccessOrDefault()!;
    second.RequestId.Should().EndWith("_2");
    second.Transfer.Id.Should().NotBe(first.Transfer.Id);
  }

  [Fact]
  public async Task TheGatewaysDefiniteRejectionsAreNotAmbiguous()
  {
    if (Fake == null)
      return;
    var (c, _) = Make();
    // over the fake's balance: balance_insufficient is a definitive 400
    var r = await c.Send(Req(Guid.NewGuid().ToString("N"), amount: 9999m));
    r.FailureOrDefault().Should().BeOfType<PayoutRejectedException>();
  }
}
