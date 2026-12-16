using App.Modules.Payments.Airwallex;
using CSharp_Result;
using Domain.Card;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace UnitTest.Cards;

// CARD-V1 section 2.1/2.3: payment_consent.* goes to the card service (which
// re-reads the consent from the gateway); every other event never touches it.
public class CardWebhookRoutingTests
{
  private static (AirwallexWebhookService svc, AirwallexHmacCalculator calc) Make(SpyCardService cards)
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
    return (
      new AirwallexWebhookService(
        null!,
        null!,
        cards,
        new AirwallexEventAdapter(),
        calc,
        NullLogger<AirwallexWebhookService>.Instance
      ),
      calc
    );
  }

  private static async Task<Result<Unit>> Send(AirwallexWebhookService svc, AirwallexHmacCalculator calc, string name, string objectId, string requestId = "")
  {
    var evt = new AirwallexEvent
    {
      Name = name,
      Data = new AirwallexEventData
      {
        Object = new AirwallexEventDataObject { Id = objectId, RequestId = requestId },
      },
    };
    const string ts = "1700000000000";
    return await svc.ProcessEvent(evt, ts, "{}", calc.Compute(ts, "{}").SuccessOrDefault()!);
  }

  public static TheoryData<string> ConsentEventsGoToTheCardServiceWithTheConsentIdData =>
    new()
    {
      { "payment_consent.verified" },
      { "payment_consent.disabled" },
      { "payment_consent.created" },
    };

  [Theory]
  [MemberData(nameof(ConsentEventsGoToTheCardServiceWithTheConsentIdData))]
  public async Task ConsentEventsGoToTheCardServiceWithTheConsentId(string name)
  {
    // Arrange
    var cards = new SpyCardService();
    var (svc, calc) = Make(cards);

    // Act
    var r = await Send(svc, calc, name, "cst_42");

    // Assert
    r.IsSuccess().Should().BeTrue();
    cards.ConsentEvents.Should().Equal("cst_42");
  }

  public static TheoryData<string, string> OtherEventsNeverTouchTheCardServiceData =>
    new()
    {
      { "payment_intent.succeeded", "ssa_1" },
      { "payment_intent.requires_capture", "ssa_1" },
      { "refund.settled", "ssr_1" },
      { "some.future_event", "" },
    };

  [Theory]
  [MemberData(nameof(OtherEventsNeverTouchTheCardServiceData))]
  public async Task OtherEventsNeverTouchTheCardService(string name, string rid)
  {
    // Arrange
    var cards = new SpyCardService();
    var (svc, calc) = Make(cards);

    // Act
    (await Send(svc, calc, name, "obj_1", rid)).IsSuccess().Should().BeTrue();

    // Assert
    cards.ConsentEvents.Should().BeEmpty();
  }

  [Fact]
  public async Task AFailureInTheCardServiceMakesTheWebhookRetryable()
  {
    // Arrange
    var cards = new SpyCardService
    {
      OnConsent = _ =>
        new CardOperationException(CardFailureKind.Unavailable, CardCodes.GatewayUnavailable, "down"),
    };
    var (svc, calc) = Make(cards);

    // Act & Assert
    (await Send(svc, calc, "payment_consent.verified", "cst_1")).IsFailure().Should().BeTrue();
  }

  [Fact]
  public async Task AnUnsignedConsentEventIsRejectedBeforeAnythingRuns()
  {
    // Arrange
    var cards = new SpyCardService();
    var (svc, _) = Make(cards);
    var evt = new AirwallexEvent { Name = "payment_consent.verified" };

    // Act
    var r = await svc.ProcessEvent(evt, "1700000000000", "{}", "deadbeef");

    // Assert
    r.IsFailure().Should().BeTrue();
    cards.ConsentEvents.Should().BeEmpty();
  }
}
