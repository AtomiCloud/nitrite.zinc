using CSharp_Result;
using Domain.Card;

namespace App.Modules.Bookings.API.V1;

// Adds the customer-facing card payment summary to booking reads (the trips page). Card bookings only: wallet
// bookings keep every payment field null.
public interface IBookingPaymentEnricher
{
  Task<Result<IEnumerable<BookingPrincipalRes>>> Enrich(IEnumerable<BookingPrincipalRes> bookings);
  Task<Result<BookingPrincipalRes>> Enrich(BookingPrincipalRes booking);
  Task<Result<BookingRes>> Enrich(BookingRes booking);
}

public class BookingPaymentEnricher(
  IBookingPaymentReader reader,
  Domain.PayNow.IPayNowRefundLedger? payNow = null,
  Domain.PayNow.IPayNowOrderRepository? payNowOrders = null
) : IBookingPaymentEnricher
{
  public async Task<Result<IEnumerable<BookingPrincipalRes>>> Enrich(IEnumerable<BookingPrincipalRes> bookings)
  {
    var cards = await this.EnrichCards(bookings);
    if (cards.IsFailure() || payNow == null)
      return cards;
    return await this.EnrichPayNow(cards.Get().ToList());
  }

  // PayNow: paid up front. The state comes from the booking's ORDER: AwaitingPayment (QR open), Paid (paid in time,
  // or paid late and owed back), Unpaid (the QR expired / was abandoned: no money moved), UnderReview (paid, but not
  // what was asked). A refund owed by PayNow transfer shows as Pending until it is paid out
  private async Task<Result<IEnumerable<BookingPrincipalRes>>> EnrichPayNow(List<BookingPrincipalRes> list)
  {
    var ids = list.Where(b => b.PaymentMethod == "paynow").Select(b => b.Id).ToList();
    if (ids.Count == 0)
      return list.AsEnumerable().ToResult();
    var refunds = await payNow!.ForBookings(ids);
    if (refunds.IsFailure())
      return refunds.FailureOrDefault()!;
    var map = refunds.Get();
    IReadOnlyDictionary<Guid, Domain.PayNow.PayNowOrderStatus> orders = new Dictionary<Guid, Domain.PayNow.PayNowOrderStatus>();
    if (payNowOrders != null)
    {
      var read = await payNowOrders.StatusForBookings(ids);
      if (read.IsFailure())
        return read.FailureOrDefault()!;
      orders = read.Get();
    }
    return list
      .Select(b =>
      {
        if (b.PaymentMethod != "paynow")
          return b;
        var refund = map.TryGetValue(b.Id, out var r) ? r : null;
        return b with
        {
          PaymentState = PayNowPaymentState(b.Status, orders.TryGetValue(b.Id, out var o) ? o : null),
          RefundState = refund?.Status switch
          {
            null => "None",
            Domain.PayNow.PayNowRefundStatus.Settled or Domain.PayNow.PayNowRefundStatus.ManuallyPaid => "Settled",
            Domain.PayNow.PayNowRefundStatus.Failed or Domain.PayNow.PayNowRefundStatus.RequireManualIntervention => "Failed",
            _ => "Pending",
          },
          RefundAmount = refund?.Amount,
        };
      })
      .ToList()
      .AsEnumerable()
      .ToResult();
  }

  public static string PayNowPaymentState(string bookingStatus, Domain.PayNow.PayNowOrderStatus? order) =>
    order switch
    {
      Domain.PayNow.PayNowOrderStatus.AwaitingPayment => "AwaitingPayment",
      Domain.PayNow.PayNowOrderStatus.Paid or Domain.PayNow.PayNowOrderStatus.LatePaid => "Paid",
      Domain.PayNow.PayNowOrderStatus.Expired or Domain.PayNow.PayNowOrderStatus.Cancelled => "Unpaid",
      Domain.PayNow.PayNowOrderStatus.RequireManualIntervention => "UnderReview",
      // no order found (should not happen): fall back on the booking status
      _ => bookingStatus == "AwaitingPayment" ? "AwaitingPayment" : "Paid",
    };

  private async Task<Result<IEnumerable<BookingPrincipalRes>>> EnrichCards(IEnumerable<BookingPrincipalRes> bookings)
  {
    var list = bookings.ToList();
    var card = list.Where(b => b.PaymentMethod == "card" && b.UserId != null).ToList();
    if (card.Count == 0)
      return list.AsEnumerable().ToResult();
    var summaries = await reader.Summaries(card.Select(b => (b.Id, b.UserId!)).ToArray());
    if (summaries.IsFailure())
      return summaries.FailureOrDefault()!;
    var map = summaries.Get();
    return list
      .Select(b =>
        b.PaymentMethod != "card" || b.UserId == null
          ? b
          : b.WithPayment(map.TryGetValue(b.Id, out var s) ? s : new BookingPaymentSummary())
      )
      .ToList()
      .AsEnumerable()
      .ToResult();
  }

  public async Task<Result<BookingPrincipalRes>> Enrich(BookingPrincipalRes booking) =>
    (await this.Enrich([booking])).Select(x => x.Single());

  public async Task<Result<BookingRes>> Enrich(BookingRes booking) =>
    (await this.Enrich(booking.Principal)).Select(p => booking with { Principal = p });
}
