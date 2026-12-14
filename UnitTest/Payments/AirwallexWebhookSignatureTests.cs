using App.Error;
using App.Error.V1;
using App.Modules.Payments.Airwallex;
using App.StartUp.Options;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace UnitTest.Payments;

// The webhook is public. A rejection must never reveal the digest we expected:
// echoing it lets anyone get a valid signature for any made-up event (e.g. a
// fake successful top-up) by sending it once with a wrong signature.
public class AirwallexWebhookSignatureTests
{
  private static AirwallexHmacCalculator Calc(string key = "test-webhook-key") =>
    new(
      Options.Create(
        new PaymentOption
        {
          Airwallex = new AirwallexOption
          {
            Enabled = true,
            WebhookKey = key,
            ApiKey = "",
            BaseAddress = "",
            ClientId = "",
          },
        }
      )
    );

  private static AirwallexWebhookService Service(AirwallexHmacCalculator calc) =>
    new(null!, null!, null!, null!, calc, NullLogger<AirwallexWebhookService>.Instance);

  [Fact]
  public async Task Wrong_signature_is_rejected_without_revealing_the_expected_digest()
  {
    var calc = Calc();
    const string ts = "1700000000000";
    const string payload = "{\"id\":\"evt_fake\",\"name\":\"payment_intent.succeeded\"}";
    var expected = calc.Compute(ts, payload).SuccessOrDefault()!;

    var result = await Service(calc)
      .ProcessEvent(new AirwallexEvent(), ts, payload, "deadbeef");

    result.IsFailure().Should().BeTrue();
    var ex = result.FailureOrDefault().Should().BeOfType<DomainProblemException>().Subject;
    var problem = ex.Problem.Should().BeOfType<Unauthorized>().Subject;
    problem.Required.Should().BeEmpty();
    problem.Granted.Should().BeEmpty();
    System.Text.Json.JsonSerializer.Serialize(problem).Should().NotContain(expected);
  }

  [Theory]
  [InlineData("abc123", "abc123", true)]
  [InlineData("abc123", "ABC123", true)]
  [InlineData("abc123", " abc123 ", true)]
  [InlineData("abc123", "abc124", false)]
  [InlineData("abc123", "abc12", false)]
  [InlineData("abc123", "", false)]
  [InlineData("abc123", null, false)]
  [InlineData("", "", false)]
  public void SignatureMatches_compares_exactly(string expected, string? supplied, bool match) =>
    AirwallexWebhookService.SignatureMatches(expected, supplied).Should().Be(match);
}
