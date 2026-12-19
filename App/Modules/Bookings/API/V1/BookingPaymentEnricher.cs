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

public class BookingPaymentEnricher(IBookingPaymentReader reader, Domain.PayNow.IPayNowRefundLedger? payNow = null)
  : IBookingPaymentEnricher
{
  public async Task<Result<IEnumerable<BookingPrincipalRes>>> Enrich(IEnumerable<BookingPrincipalRes> bookings)
  {
    var cards = await this.EnrichCards(bookings);
    if (cards.IsFailure() || payNow == null)
      return cards;
    return await this.EnrichPayNow(cards.Get().ToList());
  }

  // PayNow: paid up front, so the state is AwaitingPayment until the order is paid, then Paid; a refund owed by
  // PayNow transfer shows as Pending until it is paid out
  private async Task<Result<IEnumerable<BookingPrincipalRes>>> EnrichPayNow(List<BookingPrincipalRes> list)
  {
    var ids = list.Where(b => b.PaymentMethod == "paynow").Select(b => b.Id).ToList();
    if (ids.Count == 0)
      return list.AsEnumerable().ToResult();
    var refunds = await payNow!.ForBookings(ids);
    if (refunds.IsFailure())
      return refunds.FailureOrDefault()!;
    var map = refunds.Get();
    return list
      .Select(b =>
      {
        if (b.PaymentMethod != "paynow")
          return b;
        var refund = map.TryGetValue(b.Id, out var r) ? r : null;
        return b with
        {
          PaymentState = b.Status == "AwaitingPayment" ? "AwaitingPayment" : "Paid",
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
