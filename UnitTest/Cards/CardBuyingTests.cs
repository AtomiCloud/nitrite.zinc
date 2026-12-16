using Domain.Booking;
using Domain.Card;
using Domain.Exceptions;
using FluentAssertions;

namespace UnitTest.Cards;

// CARD-V1 section 2.5: authorise in buying/{id}; the seat goes to the next
// booking when the card is declined
public class CardBuyingTests
{
  private static CardOperationException Err<T>(CSharp_Result.Result<T> r) =>
    (CardOperationException)r.FailureOrDefault()!;

  private static CardAuthOutcome Declined(string code = "do_not_honor", bool mustVoid = false) =>
    new() { Kind = CardAuthKind.Declined, IntentId = "int_x", Code = code, Message = "no", MustVoid = mustVoid };

  // ---- approve ----

  [Fact]
  public async Task ApprovedAuthorisationMovesTheBookingToBuying()
  {
    // Arrange
    var h = new BuyingHarness();
    // Act
    var r = await h.Buyer.Buy(h.Booking.Principal.Id);

    // Assert
    r.IsSuccess().Should().BeTrue();
    r.SuccessOrDefault()!.Status.Status.Should().Be(BookStatus.Buying);
    h.Bookings.Booking!.Principal.Status.Status.Should().Be(BookStatus.Buying, "the guarded write moved it");
    var c = h.Charges.Charges.Single();
    c.State.Should().Be(CardChargeState.Authorized);
    c.IntentId.Should().StartWith("int_");
    h.Gateway.Voids.Should().BeEmpty();
    h.Mail.Sent.Should().BeEmpty();
  }

  [Fact]
  public async Task TheCardIsAuthorisedWithItsConsentCustomerAndOrderId()
  {
    // Arrange
    var h = new BuyingHarness();
    // Act
    await h.Buyer.Buy(h.Booking.Principal.Id);

    // Assert
    var a = h.Gateway.Auths.Single();
    a.ConsentId.Should().Be("cst_1");
    a.CustomerId.Should().Be("cus_user-1");
    a.ChargeOrderId.Should().Be($"ssa_{h.Charges.Charges.Single().Id:N}");
    a.BookingId.Should().Be(h.Booking.Principal.Id);
    a.Timeout.Should().Be(TimeSpan.FromSeconds(10));
  }

  [Fact]
  public async Task AuthTimeoutComesFromSettings()
  {
    // Arrange
    var h = new BuyingHarness(tweak: s => s with { AuthTimeoutSeconds = 3 });
    // Act
    await h.Buyer.Buy(h.Booking.Principal.Id);
    // Assert
    h.Gateway.Auths.Single().Timeout.Should().Be(TimeSpan.FromSeconds(3));
  }

  // D5: no card fee
  [Fact]
  public async Task TheChargeIsExactlyThePriceWithNoFee()
  {
    // Arrange
    var h = new BuyingHarness(price: 26.40m);
    // Act
    await h.Buyer.Buy(h.Booking.Principal.Id);
    // Assert
    h.Gateway.Auths.Single().Amount.Should().Be(26.40m);
    h.Charges.Charges.Single().Amount.Should().Be(26.40m);
  }

  [Fact]
  public async Task ThePriorityFeeIsPartOfTheCardTotal()
  {
    // Arrange
    var h = new BuyingHarness(price: 26.40m, priorityFee: 5.00m);
    // Act
    await h.Buyer.Buy(h.Booking.Principal.Id);
    // Assert
    h.Gateway.Auths.Single().Amount.Should().Be(31.40m);
  }

  // ---- decline ----

  [Fact]
  public async Task DeclineIs402MarksTheCardInvalidAndKeepsTheBookingPending()
  {
    // Arrange
    var h = new BuyingHarness();
    h.Gateway.Answer = _ => Declined();

    // Act
    var e = Err(await h.Buyer.Buy(h.Booking.Principal.Id));

    // Assert
    e.Kind.Should().Be(CardFailureKind.PaymentRequired);
    e.Code.Should().Be(CardCodes.CardDeclined);
    h.Bookings.UpdateCalls.Should().Be(0, "the booking stays Pending and keeps its place");
    var c = h.Charges.Charges.Single();
    c.State.Should().Be(CardChargeState.Declined);
    c.DeclineCode.Should().Be("do_not_honor");
    var card = h.Cards.Repo.Cards.Single(x => x.Id == h.Card.Id);
    card.Status.Should().Be(SavedCardStatus.Invalid);
    card.InvalidReason.Should().Be("do_not_honor");
    card.InvalidAt.Should().NotBeNull();
  }

  public static TheoryData<string> EveryDeclineKindIs402Data =>
    new()
    {
      { "insufficient_funds" },
      { "authentication_required" },
      { "pending_review" },
      { "partial_authorization" },
    };

  [Theory]
  [MemberData(nameof(EveryDeclineKindIs402Data))]
  public async Task EveryDeclineKindIs402(string code)
  {
    // Arrange
    var h = new BuyingHarness();
    h.Gateway.Answer = _ => Declined(code, mustVoid: code != "insufficient_funds");
    // Act
    Err(await h.Buyer.Buy(h.Booking.Principal.Id)).Kind.Should().Be(CardFailureKind.PaymentRequired);
    // Assert
    h.Charges.Charges.Single().DeclineCode.Should().Be(code);
  }

  [Fact]
  public async Task ASoftDeclineOrPartialThatLeftAnAuthorisationIsVoided()
  {
    // Arrange
    var h = new BuyingHarness();
    h.Gateway.Answer = _ => Declined("authentication_required", mustVoid: true);
    // Act
    await h.Buyer.Buy(h.Booking.Principal.Id);
    // Assert
    h.Gateway.Voids.Should().Equal("int_x");
  }

  [Fact]
  public async Task AHardDeclineHasNothingToVoid()
  {
    // Arrange
    var h = new BuyingHarness();
    h.Gateway.Answer = _ => Declined();
    // Act
    await h.Buyer.Buy(h.Booking.Principal.Id);
    // Assert
    h.Gateway.Voids.Should().BeEmpty();
  }

  [Fact]
  public async Task DeclineEmailsTheCustomerOnceWithTheReactivationButton()
  {
    // Arrange
    var h = new BuyingHarness();
    h.Gateway.Answer = _ => Declined();
    // Act
    await h.Buyer.Buy(h.Booking.Principal.Id);

    // Assert
    var n = h.Mail.Sent.Single();
    n.Card.Last4.Should().Be("4242");
    n.Booking.Principal.Id.Should().Be(h.Booking.Principal.Id);
    n.ReactivationToken.Should().NotBeNullOrEmpty();
    // and the token really revives this card (D3), once
    (await h.Service.Reactivate(null, n.ReactivationToken)).SuccessOrDefault()!.Status.Should().Be(SavedCardStatus.Active);
  }

  [Fact]
  public async Task OnceTheCardWasReactivatedTheNextDeclineEmailHasNoButton()
  {
    // Arrange
    // D2: a second decline on the same card
    var h = new BuyingHarness();
    h.Gateway.Answer = _ => Declined();
    await h.Buyer.Buy(h.Booking.Principal.Id);
    var first = h.Mail.Sent.Single();
    await h.Service.Reactivate(null, first.ReactivationToken);

    // outside the 6h throttle window: a new decline email is allowed
    h.Cards.Clock.Advance(TimeSpan.FromHours(7));
    // Act
    await h.Buyer.Buy(h.Booking.Principal.Id);

    // Assert
    h.Mail.Sent.Should().HaveCount(2);
    h.Mail.Sent[1].ReactivationToken.Should().BeNull("this card used its one reactivation");
    h.Cards.Repo.Cards.Single(x => x.Id == h.Card.Id).Status.Should().Be(SavedCardStatus.Invalid);
  }

  [Fact]
  public async Task AtMostOneDeclineEmailPerUserPerWindow()
  {
    // Arrange
    var h = new BuyingHarness();
    h.Gateway.Answer = _ => Declined();
    await h.Buyer.Buy(h.Booking.Principal.Id);
    // reactivated and declined again within 6h
    await h.Service.Reactivate("user-1", null);
    h.Cards.Clock.Advance(TimeSpan.FromHours(1));
    // Act
    await h.Buyer.Buy(h.Booking.Principal.Id);

    // Assert
    h.Mail.Sent.Should().HaveCount(1);
    h.Charges.Charges.Count(c => c.State == CardChargeState.Declined).Should().Be(2);
  }

  [Fact]
  public async Task AFailingEmailNeverChangesTheAnswer()
  {
    // Arrange
    var h = new BuyingHarness();
    h.Gateway.Answer = _ => Declined();
    h.Mail.Throws = true;

    // Act
    Err(await h.Buyer.Buy(h.Booking.Principal.Id)).Code.Should().Be(CardCodes.CardDeclined);
    // Assert
    h.Cards.Repo.Cards.Single(x => x.Id == h.Card.Id).Status.Should().Be(SavedCardStatus.Invalid);
  }

  // ---- unknown / not sent ----

  [Fact]
  public async Task TimeoutIs409CardAuthUnknownAndTheChargeStaysUnknown()
  {
    // Arrange
    var h = new BuyingHarness();
    h.Gateway.Answer = _ => new CardAuthOutcome { Kind = CardAuthKind.Unknown, IntentId = "int_t" };

    // Act
    var e = Err(await h.Buyer.Buy(h.Booking.Principal.Id));

    // Assert
    e.Kind.Should().Be(CardFailureKind.Conflict);
    e.Code.Should().Be(CardCodes.CardAuthUnknown);
    var c = h.Charges.Charges.Single();
    c.State.Should().Be(CardChargeState.Unknown);
    c.IntentId.Should().Be("int_t");
    h.Bookings.UpdateCalls.Should().Be(0);
    h.Cards.Repo.Cards.Single(x => x.Id == h.Card.Id).Status.Should().Be(SavedCardStatus.Active, "an unknown outcome is not the card's fault");
    h.Mail.Sent.Should().BeEmpty();
  }

  [Fact]
  public async Task AnUnknownChargeBlocksASecondAuthorisation()
  {
    // Arrange
    var h = new BuyingHarness();
    h.Gateway.Answer = _ => new CardAuthOutcome { Kind = CardAuthKind.Unknown };
    // Act
    await h.Buyer.Buy(h.Booking.Principal.Id);

    // Assert
    var again = Err(await h.Buyer.Buy(h.Booking.Principal.Id));

    again.Code.Should().Be(CardCodes.CardAuthUnknown);
    h.Gateway.Auths.Should().HaveCount(1, "an open charge must never be authorised twice");
  }

  [Fact]
  public async Task NeverReachingTheGatewayFreesTheBookingAgain()
  {
    // Arrange
    var h = new BuyingHarness();
    h.Gateway.Answer = _ => new CardAuthOutcome { Kind = CardAuthKind.NotSent, Code = "auth_failed" };

    // Act
    Err(await h.Buyer.Buy(h.Booking.Principal.Id)).Code.Should().Be(CardCodes.CardAuthUnknown);

    // Assert
    h.Charges.Charges.Single().State.Should().Be(CardChargeState.Voided);
    h.Cards.Repo.Cards.Single(x => x.Id == h.Card.Id).Status.Should().Be(SavedCardStatus.Active);
    // not live any more: the booking may be authorised again
    (await h.Buyer.Buy(h.Booking.Principal.Id)).IsFailure().Should().BeTrue();
    h.Gateway.Auths.Should().HaveCount(2);
  }

  // ---- races and guards ----

  [Fact]
  public async Task DoubleBuyingMakesOneCharge()
  {
    // Arrange
    var h = new BuyingHarness();
    // Act
    var first = await h.Buyer.Buy(h.Booking.Principal.Id);
    var second = await h.Buyer.Buy(h.Booking.Principal.Id);

    // Assert
    first.IsSuccess().Should().BeTrue();
    // the booking is Buying now: the guard refuses it
    second.FailureOrDefault().Should().BeOfType<InvalidBookingOperationException>();
    h.Charges.Charges.Should().ContainSingle();
    h.Gateway.Auths.Should().ContainSingle();
  }

  [Fact]
  public async Task AConcurrentOpenChargeIsRefusedWithoutCallingTheGateway()
  {
    // Arrange
    var h = new BuyingHarness();
    await h.Charges.OpenAuthorizing(h.Booking.Principal.Id, h.Card.Id, "user-1", 26m);

    // Act
    var e = Err(await h.Buyer.Buy(h.Booking.Principal.Id));

    // Assert
    e.Code.Should().Be(CardCodes.CardAuthUnknown);
    h.Gateway.Auths.Should().BeEmpty();
  }

  [Fact]
  public async Task CancelledWhileAuthorisingIs409StaleAndTheAuthorisationIsVoided()
  {
    // Arrange
    var h = new BuyingHarness();
    // the customer cancels while the gateway call is in flight
    h.Gateway.OnAuthorize = () =>
      h.Bookings.Booking = h.Booking with
      {
        Principal = h.Booking.Principal with { Status = new BookingStatus { Status = BookStatus.Cancelled, CompletedAt = DateTime.UtcNow } },
      };

    // Act
    var e = Err(await h.Buyer.Buy(h.Booking.Principal.Id));

    // Assert
    e.Kind.Should().Be(CardFailureKind.Conflict);
    e.Code.Should().Be(CardCodes.Stale);
    h.Gateway.Voids.Should().ContainSingle();
    h.Charges.Charges.Single().State.Should().Be(CardChargeState.Voided);
    h.Bookings.UpdateCalls.Should().Be(0);
  }

  [Fact]
  public async Task AFailedVoidOfAStaleAuthorisationLeavesItAuthorizedForTheSafetyNet()
  {
    // Arrange
    var h = new BuyingHarness();
    h.Gateway.VoidSucceeds = false;
    h.Gateway.OnAuthorize = () =>
      h.Bookings.Booking = h.Booking with
      {
        Principal = h.Booking.Principal with { Status = new BookingStatus { Status = BookStatus.Cancelled, CompletedAt = DateTime.UtcNow } },
      };

    // Act
    Err(await h.Buyer.Buy(h.Booking.Principal.Id)).Code.Should().Be(CardCodes.Stale);

    // Assert
    h.Charges.Charges.Single().State.Should().Be(CardChargeState.Authorized);
  }

  public static TheoryData<BookStatus> OnlyAPendingBookingIsAuthorisedData =>
    new()
    {
      { BookStatus.Buying },
      { BookStatus.Completed },
      { BookStatus.Cancelled },
      { BookStatus.Recovering },
    };

  [Theory]
  [MemberData(nameof(OnlyAPendingBookingIsAuthorisedData))]
  public async Task OnlyAPendingBookingIsAuthorised(BookStatus status)
  {
    // Arrange
    var h = new BuyingHarness(status);
    // Act & Assert
    (await h.Buyer.Buy(h.Booking.Principal.Id)).FailureOrDefault().Should().BeOfType<InvalidBookingOperationException>();
    // Assert
    h.Charges.Charges.Should().BeEmpty();
    h.Gateway.Auths.Should().BeEmpty();
  }

  [Fact]
  public async Task ACapturedPendingBookingIsNeverAuthorised()
  {
    // Arrange
    var h = new BuyingHarness(bookingNumber: "BN-1");
    // Act & Assert
    (await h.Buyer.Buy(h.Booking.Principal.Id)).FailureOrDefault().Should().BeOfType<InvalidBookingOperationException>();
    // Assert
    h.Gateway.Auths.Should().BeEmpty();
  }

  [Fact]
  public async Task AMissingBookingIsNotFound()
  {
    // Arrange
    var h = new BuyingHarness();
    h.Bookings.Booking = null;
    // Act & Assert
    (await h.Buyer.Buy(Guid.NewGuid())).FailureOrDefault().Should().BeOfType<NotFoundException>();
  }

  public static TheoryData<SavedCardStatus> ACardThatIsNotActiveIsNotChargedData =>
    new()
    {
      { SavedCardStatus.Invalid },
      { SavedCardStatus.Removed },
    };

  [Theory]
  [MemberData(nameof(ACardThatIsNotActiveIsNotChargedData))]
  public async Task ACardThatIsNotActiveIsNotCharged(SavedCardStatus status)
  {
    // Arrange
    var h = new BuyingHarness();
    var seeded = h.Cards.Repo.Cards.Single(x => x.Id == h.Card.Id);
    h.Cards.Repo.Cards[0] = seeded with { Status = status };

    // Act
    var e = Err(await h.Buyer.Buy(h.Booking.Principal.Id));

    // Assert
    e.Code.Should().Be(CardCodes.Stale);
    h.Gateway.Auths.Should().BeEmpty();
    h.Charges.Charges.Should().BeEmpty();
  }

  [Fact]
  public async Task NoCardAtAllIsNotCharged()
  {
    // Arrange
    var h = new BuyingHarness();
    h.Cards.Repo.Cards.Clear();
    // Act & Assert
    Err(await h.Buyer.Buy(h.Booking.Principal.Id)).Code.Should().Be(CardCodes.Stale);
    // Assert
    h.Gateway.Auths.Should().BeEmpty();
  }

  // the hand-off in tin: after a decline the card is no longer Active, so the
  // user's OTHER waiting card bookings can no longer be authorised either
  [Fact]
  public async Task AfterADeclineEveryOtherBookingOfTheUserIsRefusedUntilTheCardIsFixed()
  {
    // Arrange
    var h = new BuyingHarness();
    h.Gateway.Answer = _ => Declined();
    // Act
    await h.Buyer.Buy(h.Booking.Principal.Id);

    // Arrange
    // a second booking of the same user (own buyer sharing the same card state)
    var other = BuyingHarness.MakeBooking(BookStatus.Pending, 20m, null);
    h.Bookings.Booking = other;
    // Act & Assert
    Err(await h.Buyer.Buy(other.Principal.Id)).Code.Should().Be(CardCodes.Stale);
    // Assert
    h.Gateway.Auths.Should().HaveCount(1);

    // Arrange
    // fixed: the card is Active again and the second booking is authorised
    await h.Service.Reactivate("user-1", null);
    h.Gateway.Answer = r => new CardAuthOutcome { Kind = CardAuthKind.Authorized, IntentId = "int_ok" };
    // Act & Assert
    (await h.Buyer.Buy(other.Principal.Id)).IsSuccess().Should().BeTrue();
  }
}
