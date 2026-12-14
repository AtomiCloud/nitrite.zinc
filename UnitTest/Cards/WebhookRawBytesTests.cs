using System.Text;
using App.Modules.Payments.Airwallex;
using Domain.Card;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace UnitTest.Cards;

// the signature is over the EXACT bytes received: no UTF-8 decode / re-encode in between
public class WebhookRawBytesTests
{
  private static (AirwallexWebhookService svc, AirwallexHmacCalculator calc, SpyCardService cards) Make()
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
    var cards = new SpyCardService();
    return (
      new AirwallexWebhookService(null!, null!, cards, new AirwallexEventAdapter(), calc, NullLogger<AirwallexWebhookService>.Instance),
      calc,
      cards
    );
  }

  // odd escaping + non-ASCII + a byte that is not valid UTF-8 (a string round trip would turn it into U+FFFD)
  private static byte[] OddBody()
  {
    var head = Encoding.UTF8.GetBytes("{\"name\":\"payment_consent.verified\",\"data\":{\"object\":{\"id\":\"cst_\\u00e9é\"}},\"n\":\"☃ \\/ \"");
    return [.. head, 0xFF, .. Encoding.UTF8.GetBytes("}")];
  }

  [Fact]
  public void ADecodedAndReEncodedBodyWouldHaveADifferentSignature()
  {
    // Arrange
    var (_, calc, _) = Make();
    var raw = OddBody();
    var viaString = Encoding.UTF8.GetBytes(new UTF8Encoding(false).GetString(raw));

    // Act & Assert
    calc.Compute("1", raw).SuccessOrDefault().Should().NotBe(calc.Compute("1", viaString).SuccessOrDefault());
  }

  [Fact]
  public async Task ASignatureOverTheOriginalBytesIsAccepted()
  {
    // Arrange
    var (svc, calc, _) = Make();
    var raw = OddBody();

    // Act
    var r = await svc.ProcessRaw("1700000000000", raw, calc.Compute("1700000000000", raw).SuccessOrDefault()!);

    // Assert
    r.IsSuccess().Should().BeTrue();
  }

  [Fact]
  public async Task ASignatureOverTheReEncodedBodyIsRejected()
  {
    // Arrange
    var (svc, calc, _) = Make();
    var raw = OddBody();
    var viaString = Encoding.UTF8.GetBytes(new UTF8Encoding(false).GetString(raw));

    // Act
    var r = await svc.ProcessRaw("1700000000000", raw, calc.Compute("1700000000000", viaString).SuccessOrDefault()!);

    // Assert
    r.IsFailure().Should().BeTrue();
  }

  [Fact]
  public void TheBytesOverloadMatchesTheStringOverloadForPlainAscii()
  {
    // Arrange
    var (_, calc, _) = Make();
    // Act & Assert
    calc.Compute("5", Encoding.UTF8.GetBytes("{\"a\":1}")).SuccessOrDefault()
      .Should().Be(calc.Compute("5", "{\"a\":1}").SuccessOrDefault());
  }
}
