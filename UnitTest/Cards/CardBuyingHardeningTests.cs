using Domain.Booking;
using Domain.Card;
using FluentAssertions;

namespace UnitTest.Cards;

// Review fixes on card buying: the decisive write is guarded on the CURRENT booking, an unverified
// void never frees the booking for a second hold, a failed record is "unknown", never a guess.
public class CardBuyingHardeningTests
{
  private static CardOperationException Err<T>(CSharp_Result.Result<T> r) =>
    (CardOperationException)r.FailureOrDefault()!;

  // simulate a concurrent cancel that committed WHILE the gateway was working
  private static void CancelDuringAuthorisation(BuyingHarness h) =>
    h.Gateway.OnAuthorize = () =>
      h.Bookings.Booking = h.Bookings.Booking! with
      {
        Principal = h.Bookings.Booking.Principal with
        {
          Status = new BookingStatus { Status = BookStatus.Cancelled, CompletedAt = DateTime.UtcNow },
        },
      };

  [Fact]
  public async Task ACancelThatWinsTheRaceIsNeverOverwrittenAndTheHoldIsVoided()
  {
    // Arrange
    var h = new BuyingHarness();
    CancelDuringAuthorisation(h);

    // Act
    var e = Err(await h.Buyer.Buy(h.Booking.Principal.Id));

    // Assert
    e.Code.Should().Be(CardCodes.Stale);
    h.Bookings.Booking!.Principal.Status.Status.Should().Be(BookStatus.Cancelled, "the cancel is final");
    h.Gateway.Voids.Should().ContainSingle();
    h.Charges.Charges.Single().State.Should().Be(CardChargeState.Voided);
  }

  [Fact]
  public async Task AFailedVoidAfterALostRaceKeepsTheHoldLiveForTheSafetyNet()
  {
    // Arrange
    var h = new BuyingHarness();
    CancelDuringAuthorisation(h);
    h.Gateway.VoidSucceeds = false;

    // Act
    await h.Buyer.Buy(h.Booking.Principal.Id);

    // Assert
    var c = h.Charges.Charges.Single();
    c.State.Should().Be(CardChargeState.Authorized);
    CardChargeStates.Live.Should().Contain(c.State, "a second hold must stay impossible");
  }

  [Fact]
  public async Task AFailedDatabaseWriteAfterAuthorisationIsUnknownNotAGuess()
  {
    // Arrange
    var h = new BuyingHarness();
    h.Charges.FailAuthorizeWrite = true;

    // Act
    var e = Err(await h.Buyer.Buy(h.Booking.Principal.Id));

    // Assert
    e.Code.Should().Be(CardCodes.CardAuthUnknown);
    h.Gateway.Voids.Should().BeEmpty("we cannot tell whether the commit happened");
    h.Charges.Charges.Single().State.Should().Be(CardChargeState.Authorizing, "the sweep promotes it to Unknown");
  }

  [Fact]
  public async Task ADeclineWhoseVoidFailedStaysLiveSoACardFixCannotPlaceASecondHold()
  {
    // Arrange
    var h = new BuyingHarness();
    h.Gateway.Answer = _ =>
      new CardAuthOutcome { Kind = CardAuthKind.Declined, IntentId = "int_x", Code = "authentication_required", MustVoid = true };
    h.Gateway.VoidSucceeds = false;

    // Act
    var e = Err(await h.Buyer.Buy(h.Booking.Principal.Id));

    // Assert
    e.Code.Should().Be(CardCodes.CardDeclined, "the customer still gets the decline answer");
    var c = h.Charges.Charges.Single();
    c.State.Should().Be(CardChargeState.Unknown);
    CardChargeStates.Live.Should().Contain(c.State);
    (await h.Charges.OpenAuthorizing(h.Booking.Principal.Id, h.Card.Id, "user-1", 1m)).SuccessOrDefault()
      .Should().BeNull("the open hold blocks a second charge after the card is reactivated");
  }

  [Theory]
  [InlineData(null)]
  [InlineData("")]
  [InlineData("  ")]
  public async Task ADeclineThatMustBeCancelledButHasNoIntentReferenceStaysUnknownForTheReconciler(string? blank)
  {
    // Arrange
    var h = new BuyingHarness();
    h.Gateway.Answer = _ =>
      new CardAuthOutcome { Kind = CardAuthKind.Declined, IntentId = blank, Code = "partial_authorization", MustVoid = true };

    // Act
    var e = Err(await h.Buyer.Buy(h.Booking.Principal.Id));

    // Assert
    e.Code.Should().Be(CardCodes.CardDeclined);
    var c = h.Charges.Charges.Single();
    c.State.Should().Be(CardChargeState.Unknown, "not a Declined that frees the guard: the order lookup must find and cancel the hold");
    c.IntentId.Should().BeNull();
    h.Gateway.Voids.Should().BeEmpty();
  }

  [Fact]
  public async Task ADeclineWhoseVoidWorkedEndsAsDeclined()
  {
    // Arrange
    var h = new BuyingHarness();
    h.Gateway.Answer = _ =>
      new CardAuthOutcome { Kind = CardAuthKind.Declined, IntentId = "int_x", Code = "authentication_required", MustVoid = true };

    // Act
    await h.Buyer.Buy(h.Booking.Principal.Id);

    // Assert
    h.Charges.Charges.Single().State.Should().Be(CardChargeState.Declined);
    h.Gateway.Voids.Should().ContainSingle();
  }

  [Fact]
  public async Task AnAuthorisationWithoutAnIntentIdIsUnknown()
  {
    // Arrange
    var h = new BuyingHarness();
    h.Gateway.Answer = _ => new CardAuthOutcome { Kind = CardAuthKind.Authorized, IntentId = null };

    // Act
    Err(await h.Buyer.Buy(h.Booking.Principal.Id)).Code.Should().Be(CardCodes.CardAuthUnknown);
    // Assert
    h.Bookings.Booking!.Principal.Status.Status.Should().Be(BookStatus.Pending);
  }

  [Fact]
  public async Task AStrandedAuthorizingChargeIsPromotedToUnknownAfterTheCutoff()
  {
    // Arrange
    var h = new BuyingHarness();
    h.Gateway.OnAuthorize = () => throw new InvalidOperationException("process died");
    // Act
    await Assert.ThrowsAsync<InvalidOperationException>(() => h.Buyer.Buy(h.Booking.Principal.Id));
    // Assert
    var c = h.Charges.Charges.Single();
    c.State.Should().Be(CardChargeState.Authorizing);

    // Act
    (await h.Charges.PromoteStaleAuthorizing(c.UpdatedAt.AddMinutes(-1))).SuccessOrDefault().Should().Be(0, "still fresh");
    (await h.Charges.PromoteStaleAuthorizing(c.UpdatedAt.AddMinutes(1))).SuccessOrDefault().Should().Be(1);

    // Assert
    h.Charges.Charges.Single().State.Should().Be(CardChargeState.Unknown);
  }
}

public class BookingEmailRedactionTests
{
  [Fact]
  public void TheBearerTokenAndTheCardNeverAppearInTheRequestOrNoticeText()
  {
    // Arrange
    var h = new BuyingHarness();
    const string token = "SECRET.bearer.token";
    var req = new BookingEmailNotificationRequest
    {
      User = h.Booking.User,
      Booking = h.Booking.Principal,
      Type = BookingEmailNotificationType.CardDeclined,
      Card = h.Card,
      ReactivationToken = token,
    };
    var notice = new CardDeclinedNotice { Booking = h.Booking, Card = h.Card, ReactivationToken = token };

    // Act
    var text = req.ToString() + " " + notice.ToString() + $" {req} {notice}";

    // Assert
    text.Should().NotContain(token).And.NotContain("cst_1");
    text.Should().Contain("HasReactivationToken = True");
  }
}
