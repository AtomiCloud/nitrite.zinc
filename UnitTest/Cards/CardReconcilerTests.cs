using Domain.Booking;
using Domain.Card;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace UnitTest.Cards;

// every Unknown / orphaned hold ends in a FINAL state decided by the gateway, never a guess
public class CardReconcilerTests
{
  private static readonly DateTime Later = new(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);

  private static (BuyingHarness h, CardChargeReconciler r, CardCharge c) WithCharge(
    CardChargeState state,
    string? intent = "int_1",
    BookStatus booking = BookStatus.Pending
  )
  {
    var h = new BuyingHarness();
    h.Charges.BookingStatusForUnresolved = booking;
    var made = h.Charges.OpenAuthorizing(h.Booking.Principal.Id, h.Card.Id, "user-1", 26m).Result.SuccessOrDefault()!;
    h.Charges.Transition(made.Id, CardChargeState.Authorizing, state, intent).Wait();
    var r = new CardChargeReconciler(h.Charges, h.Gateway, h.Cards.Repo, NullLogger<CardChargeReconciler>.Instance);
    return (h, r, h.Charges.Charges.Single());
  }

  private static GatewayIntent Intent(GatewayIntentState s) => new() { IntentId = "int_1", State = s, Amount = 26m };

  public static TheoryData<GatewayIntentState, bool, int> UnknownOutcomes =>
    new()
    {
      // gateway state, did we have to cancel, voids issued
      { GatewayIntentState.Cancelled, false, 0 },
      { GatewayIntentState.RequiresCapture, true, 1 },
      { GatewayIntentState.Open, true, 1 },
    };

  [Theory]
  [MemberData(nameof(UnknownOutcomes))]
  public async Task AnUnknownChargeBecomesVoidedOnlyOnceTheGatewayConfirmsNothingIsHeld(GatewayIntentState s, bool cancels, int voids)
  {
    // Arrange
    var (h, r, _) = WithCharge(CardChargeState.Unknown);
    h.Gateway.Intents["int_1"] = Intent(s);

    // Act
    var rep = await r.Run(Later);

    // Assert
    rep.Voided.Should().Be(1);
    h.Charges.Charges.Single().State.Should().Be(CardChargeState.Voided);
    h.Gateway.Voids.Count.Should().Be(voids);
    cancels.Should().Be(voids > 0);
  }

  [Fact]
  public async Task AFailedCancelLeavesTheChargeClaimedAndLive()
  {
    // Arrange
    var (h, r, _) = WithCharge(CardChargeState.Unknown);
    h.Gateway.Intents["int_1"] = Intent(GatewayIntentState.RequiresCapture);
    h.Gateway.VoidSucceeds = false;

    // Act
    var rep = await r.Run(Later);

    // Assert
    rep.Voided.Should().Be(0);
    // the cancel was claimed (Voiding, still live: the booking waits) and the worker finishes it
    h.Charges.Charges.Single().State.Should().Be(CardChargeState.Voiding);
    CardChargeStates.Live.Should().Contain(CardChargeState.Voiding);
  }

  [Fact]
  public async Task AnEmptyLookupByRecordedIntentNeverReleasesTheGuard()
  {
    // Arrange
    var (h, r, c) = WithCharge(CardChargeState.Unknown);
    // the gateway answers "no such intent" for an id we recorded: that needs a human, not a void

    // Act & Assert
    (await r.Run(Later)).Voided.Should().Be(0);

    // Assert
    h.Charges.Charges.Single().State.Should().Be(CardChargeState.Unknown);
    h.Gateway.Settled.Should().BeEmpty();
    h.Charges.Backoffs[c.Id].Should().Be(1);
  }

  [Fact]
  public async Task AnEmptyLookupByOrderIsOnlyReleasedAfterAConfirmedCancel()
  {
    // Arrange
    var (h, r, c) = WithCharge(CardChargeState.Unknown, intent: null);
    h.Gateway.SettleSucceeds = false;
    // Act & Assert
    (await r.Run(Later)).Voided.Should().Be(0);
    // Assert
    h.Charges.Charges.Single().State.Should().Be(CardChargeState.Unknown, "no positive confirmation: still guarded");

    h.Charges.Backoffs.Clear();
    h.Gateway.SettleSucceeds = true;
    (await r.Run(Later)).Voided.Should().Be(1);
    h.Charges.Charges.Single().State.Should().Be(CardChargeState.Voided);
    h.Gateway.Settled.Should().Contain(c.OrderId);
  }

  [Fact]
  public async Task AChargeTheGatewayCouldNotSettleBacksOffInsteadOfBlockingTheQueueForever()
  {
    // Arrange
    var (h, r, c) = WithCharge(CardChargeState.Unknown);
    h.Gateway.LookupFails = true;

    // Act
    await r.Run(Later);

    // Assert
    h.Charges.Backoffs[c.Id].Should().Be(1);
    (await h.Charges.ListUnresolved(Later, 50)).SuccessOrDefault()!.Should().BeEmpty("backed off: later rows get their turn");
  }

  [Fact]
  public async Task CaptureOwnedHoldsNeverFillThePageThatReconciliationReads()
  {
    // Arrange
    var (h, _, _) = WithCharge(CardChargeState.Authorized, booking: BookStatus.Buying);

    // Act & Assert
    (await h.Charges.ListUnresolved(Later, 1)).SuccessOrDefault()!.Should().BeEmpty();
  }

  [Fact]
  public async Task AnIntentFoundOnlyByOrderIdIsCancelledAndTheChargeVoided()
  {
    // Arrange
    var (h, r, c) = WithCharge(CardChargeState.Unknown, intent: null);
    h.Gateway.ByOrder[c.OrderId] = Intent(GatewayIntentState.RequiresCapture);

    // Act
    await r.Run(Later);

    // Assert
    h.Gateway.Voids.Should().ContainSingle();
    h.Charges.Charges.Single().State.Should().Be(CardChargeState.Voided);
  }

  [Fact]
  public async Task AGatewayOutageChangesNothing()
  {
    // Arrange
    var (h, r, _) = WithCharge(CardChargeState.Unknown);
    h.Gateway.LookupFails = true;

    // Act & Assert
    (await r.Run(Later)).Voided.Should().Be(0);
    h.Charges.Charges.Single().State.Should().Be(CardChargeState.Unknown);
  }

  [Fact]
  public async Task AnIntentThatSucceededUnexpectedlyIsNeverTouchedAndNeedsAHuman()
  {
    // Arrange
    var (h, r, _) = WithCharge(CardChargeState.Unknown);
    h.Gateway.Intents["int_1"] = Intent(GatewayIntentState.Succeeded);

    // Act & Assert
    (await r.Run(Later)).Voided.Should().Be(0);
    h.Gateway.Voids.Should().BeEmpty();
    h.Charges.Charges.Single().State.Should().Be(CardChargeState.Unknown);
  }

  public static TheoryData<BookStatus, CardChargeState> OrphanedHolds =>
    new()
    {
      { BookStatus.Cancelled, CardChargeState.Voided },
      { BookStatus.Pending, CardChargeState.Voided },
      { BookStatus.Terminated, CardChargeState.Voided },
      { BookStatus.Buying, CardChargeState.Authorized },
      // a replacement attempt that authorised after the ticket was delivered: the booking's own hold is Capturing
      { BookStatus.Completed, CardChargeState.Voided },
      { BookStatus.RequireManualIntervention, CardChargeState.Authorized },
      { BookStatus.Recovering, CardChargeState.Authorized },
    };

  [Theory]
  [MemberData(nameof(OrphanedHolds))]
  public async Task AnAuthorizedHoldIsReleasedOnlyWhenItsBookingIsNotBuyingRecoveringOrParked(BookStatus booking, CardChargeState expected)
  {
    // Arrange
    var (h, r, _) = WithCharge(CardChargeState.Authorized, booking: booking);

    // Act
    await r.Run(Later);

    // Assert
    h.Charges.Charges.Single().State.Should().Be(expected);
  }

  [Theory]
  [InlineData(BookStatus.RequireManualIntervention)]
  [InlineData(BookStatus.Buying)]
  [InlineData(BookStatus.Recovering)]
  public async Task AnUnknownOpenIntentOfAProtectedBookingIsNeverVoidedAutomatically(BookStatus booking)
  {
    // Arrange
    var (h, r, _) = WithCharge(CardChargeState.Unknown, booking: booking);
    h.Gateway.Intents["int_1"] = Intent(GatewayIntentState.RequiresCapture);

    // Act
    var rep = await r.Run(Later);

    // Assert
    rep.Voided.Should().Be(0);
    h.Gateway.Voids.Should().BeEmpty();
    h.Charges.Charges.Single().State.Should().Be(CardChargeState.Unknown);
  }

  [Fact]
  public async Task ABlankIntentIdIsNoIntentIdSoTheOrderLookupDecides()
  {
    // Arrange
    var (h, r, _) = WithCharge(CardChargeState.Unknown, intent: "  ");
    h.Gateway.ByOrder[h.Charges.Charges.Single().OrderId] = Intent(GatewayIntentState.Cancelled);

    // Act
    var rep = await r.Run(Later);

    // Assert
    rep.Voided.Should().Be(1, "the order-based lookup found the cancelled intent");
    h.Charges.Charges.Single().State.Should().Be(CardChargeState.Voided);
  }

  [Fact]
  public async Task FreshChargesAreLeftAloneAndRerunsAreHarmless()
  {
    // Arrange
    var (h, r, _) = WithCharge(CardChargeState.Unknown);
    h.Gateway.Intents["int_1"] = Intent(GatewayIntentState.Cancelled);

    // Act & Assert
    (await r.Run(h.Cards.Clock.GetUtcNow().UtcDateTime.AddMinutes(-1))).Voided.Should().Be(0, "too fresh");
    (await r.Run(Later)).Voided.Should().Be(1);
    (await r.Run(Later)).Voided.Should().Be(0, "already final");
  }
}
