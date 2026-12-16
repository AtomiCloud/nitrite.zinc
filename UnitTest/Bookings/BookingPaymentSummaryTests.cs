using App.Modules.Bookings.API.V1;
using CSharp_Result;
using Domain.Card;
using FluentAssertions;

namespace UnitTest.Bookings;

public class BookingPaymentSummaryTests
{
  private static readonly DateTime T0 = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

  private static ChargedCard Charge(CardChargeState state, decimal amount = 12.5m, decimal captured = 0,
    int minutes = 0, string brand = "visa", string last4 = "4242") =>
    new(new CardCharge
    {
      Id = Guid.NewGuid(),
      BookingId = Guid.NewGuid(),
      SavedCardId = Guid.NewGuid(),
      UserId = "user",
      Amount = amount,
      IntentId = "int_secret",
      State = state,
      DeclineCode = "do_not_honor",
      CapturedAmount = captured,
      CreatedAt = T0,
      UpdatedAt = T0.AddMinutes(minutes),
    }, brand, last4);

  [Theory]
  [InlineData(CardChargeState.Authorized, BookingPaymentState.Authorized)]
  [InlineData(CardChargeState.Capturing, BookingPaymentState.Authorized)]
  [InlineData(CardChargeState.Voiding, BookingPaymentState.Authorized)]
  [InlineData(CardChargeState.Captured, BookingPaymentState.Captured)]
  [InlineData(CardChargeState.CaptureFailed, BookingPaymentState.CaptureFailed)]
  [InlineData(CardChargeState.Voided, BookingPaymentState.Voided)]
  public void MapsEveryShownChargeStateAndShowsTheCardThatWasUsed(CardChargeState state, BookingPaymentState expected)
  {
    var s = BookingPaymentSummaries.Summarize([Charge(state, captured: state == CardChargeState.Captured ? 12.5m : 0)]);
    s.PaymentState.Should().Be(expected);
    s.PaymentAmount.Should().Be(12.5m);
    s.CardBrand.Should().Be("visa");
    s.CardLast4.Should().Be("4242");
    s.RefundState.Should().Be(BookingRefundState.None);
    s.RefundAmount.Should().BeNull();
  }

  [Theory]
  [InlineData(CardChargeState.Authorizing)]
  [InlineData(CardChargeState.Unknown)]
  [InlineData(CardChargeState.Declined)]
  public void AnAttemptThatHeldNothingIsNotShown(CardChargeState state)
  {
    var s = BookingPaymentSummaries.Summarize([Charge(state)]);
    s.PaymentState.Should().BeNull();
    s.PaymentAmount.Should().BeNull();
    s.CardBrand.Should().BeNull();
    s.CardLast4.Should().BeNull();
  }

  [Fact]
  public void NoChargeAtAllIsAnEmptySummaryWithNoRefund()
  {
    var s = BookingPaymentSummaries.Summarize([]);
    s.PaymentState.Should().BeNull();
    s.RefundState.Should().Be(BookingRefundState.None);
  }

  [Fact]
  public void CapturedShowsTheAmountActuallyTakenNotTheHeldAmount()
  {
    var s = BookingPaymentSummaries.Summarize([Charge(CardChargeState.Captured, amount: 12.5m, captured: 10m)]);
    s.PaymentAmount.Should().Be(10m);
  }

  [Fact]
  public void MoneyTakenBeatsAnEarlierReleasedHoldAndTheNewestWinsATie()
  {
    var voided = Charge(CardChargeState.Voided, brand: "mastercard", last4: "1111", minutes: 10);
    var captured = Charge(CardChargeState.Captured, captured: 12.5m, brand: "visa", last4: "4242", minutes: 1);
    var s = BookingPaymentSummaries.Summarize([voided, captured]);
    s.PaymentState.Should().Be(BookingPaymentState.Captured);
    s.CardLast4.Should().Be("4242");

    var older = Charge(CardChargeState.Voided, last4: "0001", minutes: 1);
    var newer = Charge(CardChargeState.Voided, last4: "0002", minutes: 2);
    BookingPaymentSummaries.Summarize([older, newer]).CardLast4.Should().Be("0002");
  }

  [Fact]
  public void ARefundedChargeIsCapturedWithASettledRefundOfWhatWasTaken()
  {
    var s = BookingPaymentSummaries.Summarize([Charge(CardChargeState.Refunded, amount: 12.5m, captured: 12.5m)]);
    s.PaymentState.Should().Be(BookingPaymentState.Captured);
    s.RefundState.Should().Be(BookingRefundState.Settled);
    s.RefundAmount.Should().Be(12.5m);
  }

  [Theory]
  [InlineData(CardRefundStatus.Due, BookingRefundState.Pending)]
  [InlineData(CardRefundStatus.Requested, BookingRefundState.Pending)]
  [InlineData(CardRefundStatus.Accepted, BookingRefundState.Pending)]
  [InlineData(CardRefundStatus.Settled, BookingRefundState.Settled)]
  [InlineData(CardRefundStatus.Failed, BookingRefundState.Failed)]
  public void TheRefundRowDrivesTheRefundStateAndTheAmountThatIsBeingSent(CardRefundStatus status, BookingRefundState expected)
  {
    var s = BookingPaymentSummaries.Summarize(
      [Charge(CardChargeState.Captured, amount: 20m, captured: 20m)],
      new BookingRefundView(status, 10m)
    );

    s.PaymentState.Should().Be(BookingPaymentState.Captured);
    s.PaymentAmount.Should().Be(20m);
    s.RefundState.Should().Be(expected);
    s.RefundAmount.Should().Be(10m, "the entitlement after the termination fee, not the whole capture");
  }

  [Theory]
  [InlineData("underpaid", BookingRefundState.Pending)]
  [InlineData("entitlement_changed", BookingRefundState.Pending)]
  [InlineData("gateway_failed", BookingRefundState.Failed)]
  [InlineData("gateway_unreachable", BookingRefundState.Failed)]
  public void AFailedRefundParkedAfterAPartialPaymentIsStillPendingForTheCustomer(string reason, BookingRefundState expected)
  {
    var s = BookingPaymentSummaries.Summarize(
      [Charge(CardChargeState.Captured, amount: 20m, captured: 20m)],
      new BookingRefundView(CardRefundStatus.Failed, 13m, reason)
    );

    s.RefundState.Should().Be(expected);
    s.RefundAmount.Should().Be(13m);
  }

  [Fact]
  public void TheRefundRowWinsOverTheLegacyRefundedChargeState()
  {
    var s = BookingPaymentSummaries.Summarize(
      [Charge(CardChargeState.Refunded, amount: 20m, captured: 20m)],
      new BookingRefundView(CardRefundStatus.Requested, 10m)
    );

    s.RefundState.Should().Be(BookingRefundState.Pending);
    s.RefundAmount.Should().Be(10m);
  }

  // ---- the response mapping and the enricher ----

  private static BookingPrincipalRes Res(string method, string? userId = "user", Guid? id = null) =>
    new(id ?? Guid.NewGuid(), userId, "01-06-2050", "08:00:00", "WToJ",
      new BookingPassengerRes("Test", "M", "01-01-2060", "P1"), DateTime.UtcNow, null, null, null, null,
      "Pending", false, 0, null, method);

  private sealed class Reader(Dictionary<Guid, BookingPaymentSummary> map) : IBookingPaymentReader
  {
    public List<(Guid, string)> Asked = [];
    public Task<Result<IReadOnlyDictionary<Guid, BookingPaymentSummary>>> Summaries(
      IReadOnlyCollection<(Guid BookingId, string UserId)> bookings)
    {
      this.Asked.AddRange(bookings);
      return Task.FromResult(new Result<IReadOnlyDictionary<Guid, BookingPaymentSummary>>(map));
    }
  }

  [Fact]
  public async Task OnlyCardBookingsAreLookedUpAndWalletBookingsKeepEveryPaymentFieldNull()
  {
    var card = Res("card");
    var wallet = Res("wallet");
    var reader = new Reader(new()
    {
      [card.Id] = new BookingPaymentSummary
      {
        PaymentState = BookingPaymentState.Captured, PaymentAmount = 12.5m, CardBrand = "visa", CardLast4 = "4242",
        RefundState = BookingRefundState.Settled, RefundAmount = 12.5m,
      },
    });
    var result = (await new BookingPaymentEnricher(reader).Enrich([card, wallet])).Get().ToList();
    reader.Asked.Should().ContainSingle().Which.Item1.Should().Be(card.Id);
    result[0].PaymentState.Should().Be("Captured");
    result[0].PaymentAmount.Should().Be(12.5m);
    result[0].CardBrand.Should().Be("visa");
    result[0].CardLast4.Should().Be("4242");
    result[0].RefundState.Should().Be("Settled");
    result[0].RefundAmount.Should().Be(12.5m);
    result[1].Should().Be(wallet);
    result[1].PaymentState.Should().BeNull();
    result[1].RefundState.Should().BeNull();
  }

  [Fact]
  public async Task ACardBookingWithNoChargeYetHasNoPaymentButRefundStateNone()
  {
    var card = Res("card");
    var one = (await new BookingPaymentEnricher(new Reader([])).Enrich(card)).Get();
    one.PaymentState.Should().BeNull();
    one.PaymentAmount.Should().BeNull();
    one.CardBrand.Should().BeNull();
    one.RefundState.Should().Be("None");
    one.RefundAmount.Should().BeNull();
  }

  [Fact]
  public async Task NoCardBookingsMeansNoLookupAtAll()
  {
    var reader = new Reader([]);
    await new BookingPaymentEnricher(reader).Enrich([Res("wallet")]);
    reader.Asked.Should().BeEmpty();
  }

  [Fact]
  public void TheJsonFieldNamesAreTheDocumentedOnesAndCarryNoProviderIds()
  {
    var json = System.Text.Json.JsonSerializer.Serialize(Res("card").WithPayment(new BookingPaymentSummary
    {
      PaymentState = BookingPaymentState.Authorized, PaymentAmount = 5m, CardBrand = "visa", CardLast4 = "4242",
    }), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
    foreach (var name in new[] { "paymentState", "paymentAmount", "cardBrand", "cardLast4", "refundState", "refundAmount" })
      json.Should().Contain($"\"{name}\":");
    json.ToLowerInvariant().Should().NotContain("intent").And.NotContain("int_secret").And.NotContain("consent");
  }
}
