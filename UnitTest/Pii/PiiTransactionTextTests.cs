using Domain.Booking;
using Domain.Transaction;
using FluentAssertions;

namespace UnitTest.Pii;

// Wallet / transaction text is shown to staff unmasked, so it must never
// embed a passenger's name or passport.
public class PiiTransactionTextTests
{
  [Fact]
  public void Generated_transaction_text_never_contains_passenger_details()
  {
    var booking = PiiKit.BookingPrincipalOf().Record;
    var g = new TransactionGenerator();
    var create = g.CreateBooking(26m, booking);

    var all = new[]
    {
      create,
      g.CreateCardBooking(26m, booking),
      g.CompleteBooking(create, booking),
      g.RefundBooking(create, booking),
      g.CancelBooking(create, booking),
    };

    foreach (var t in all)
    {
      (t.Name + " " + t.Description).Should()
        .NotContainAny(PiiKit.VictimName, PiiKit.VictimPassport, "LIM", "MEI");
    }
  }
}
