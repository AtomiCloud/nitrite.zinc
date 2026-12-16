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

public class BookingPaymentEnricher(IBookingPaymentReader reader) : IBookingPaymentEnricher
{
  public async Task<Result<IEnumerable<BookingPrincipalRes>>> Enrich(IEnumerable<BookingPrincipalRes> bookings)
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
