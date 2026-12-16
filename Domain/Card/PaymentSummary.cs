using CSharp_Result;

namespace Domain.Card;

// What a customer sees about the card behind one of their card bookings. No provider ids, intent ids or decline
// text: only the state, the amounts and the card's brand / last four.
public enum BookingPaymentState
{
  // the issuer is holding the money (a capture or release may be in flight)
  Authorized,

  // the money was taken
  Captured,

  // the ticket was delivered but the capture failed; payment is being chased
  CaptureFailed,

  // the hold was released; nothing was taken
  Voided,
}

public enum BookingRefundState
{
  None,
  Pending,
  Settled,
  Failed,
}

public record BookingPaymentSummary
{
  // null: no card money is held or taken for the booking (not charged yet, or every attempt was declined)
  public BookingPaymentState? PaymentState { get; init; }
  public decimal? PaymentAmount { get; init; }

  // the card that was actually charged / held, not the user's current card
  public string? CardBrand { get; init; }
  public string? CardLast4 { get; init; }
  public BookingRefundState RefundState { get; init; } = BookingRefundState.None;
  public decimal? RefundAmount { get; init; }
}

// a charge together with the card it used
public record ChargedCard(CardCharge Charge, string? Brand, string? Last4);

// the booking's refund to the card as the customer may see it: the state and the amount that is (to be) sent
public record BookingRefundView(CardRefundStatus Status, decimal Amount, string? FailureReason = null);

public static class BookingPaymentSummaries
{
  // The booking's single most relevant charge: money taken beats a failed capture, beats a hold, beats a released
  // hold; the newest wins a tie. Declined / unresolved attempts hold nothing and are never shown.
  public static BookingPaymentSummary Summarize(IEnumerable<ChargedCard> charges, BookingRefundView? refund = null)
  {
    var best = charges
      .Select(c => (c, rank: Rank(c.Charge.State)))
      .Where(x => x.rank > 0)
      .OrderByDescending(x => x.rank)
      .ThenByDescending(x => x.c.Charge.UpdatedAt)
      .Select(x => x.c)
      .FirstOrDefault();
    if (best == null)
      return new BookingPaymentSummary();

    var charge = best.Charge;
    var state = charge.State switch
    {
      CardChargeState.Captured or CardChargeState.Refunded => BookingPaymentState.Captured,
      CardChargeState.CaptureFailed => BookingPaymentState.CaptureFailed,
      CardChargeState.Voided => BookingPaymentState.Voided,
      // Authorized, Capturing and Voiding: the hold is still open until the gateway confirms the outcome
      _ => BookingPaymentState.Authorized,
    };
    var taken = state == BookingPaymentState.Captured;
    // the card refund row (WP7) is the truth: owed or in flight = Pending, done = Settled, parked for an admin = Failed.
    // Without one, a charge in the legacy Refunded state is a settled refund of what was taken.
    var (refundState, refundAmount) = refund switch
    {
      { Status: CardRefundStatus.Settled } => (BookingRefundState.Settled, (decimal?)refund.Amount),
      // parked for an admin after a PARTIAL payment (underpaid / the entitlement changed): still being worked on, and
      // part of the money was sent, so the customer sees it as pending, not as a failed refund
      { Status: CardRefundStatus.Failed, FailureReason: "underpaid" or "entitlement_changed" } => (BookingRefundState.Pending, refund.Amount),
      { Status: CardRefundStatus.Failed } => (BookingRefundState.Failed, refund.Amount),
      not null => (BookingRefundState.Pending, refund.Amount),
      _ when charge.State == CardChargeState.Refunded => (BookingRefundState.Settled, charge.CapturedAmount),
      _ => (BookingRefundState.None, null),
    };
    return new BookingPaymentSummary
    {
      PaymentState = state,
      PaymentAmount = taken ? charge.CapturedAmount : charge.Amount,
      CardBrand = best.Brand,
      CardLast4 = best.Last4,
      RefundState = refundState,
      RefundAmount = refundAmount,
    };
  }

  private static int Rank(CardChargeState s) =>
    s switch
    {
      CardChargeState.Captured or CardChargeState.Refunded => 4,
      CardChargeState.CaptureFailed => 3,
      CardChargeState.Authorized or CardChargeState.Capturing or CardChargeState.Voiding => 2,
      CardChargeState.Voided => 1,
      _ => 0,
    };
}

public interface IBookingPaymentReader
{
  // One summary per requested booking. A charge is only used when it and its card belong to the booking's own
  // user, so a summary can never carry another user's card. Bookings with no charge are absent from the map.
  Task<Result<IReadOnlyDictionary<Guid, BookingPaymentSummary>>> Summaries(
    IReadOnlyCollection<(Guid BookingId, string UserId)> bookings
  );
}
