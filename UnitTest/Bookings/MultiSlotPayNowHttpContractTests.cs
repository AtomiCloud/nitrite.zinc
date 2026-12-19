using App.StartUp.Options;
using CSharp_Result;
using Domain.Booking;
using Domain.PayNow;
using Microsoft.Extensions.DependencyInjection;
using UnitTest.Cards;
using UnitTest.Pii;

namespace UnitTest.Bookings;

public class MultiSlotPayNowHttpContractTests
{
  [Theory]
  [InlineData(false, false)]
  [InlineData(false, true)]
  [InlineData(true, false)]
  [InlineData(true, true)]
  public async Task PayNowQuoteAndOrderRejectAlternativeTimesAndTogether(bool order, bool together)
  {
    var rig = new BookingSubmitTests.Rig();
    var submit = Stub<IBookingSubmitService>.Make(out var requests);
    requests.Handlers[nameof(IBookingSubmitService.KeyReusedWithDifferentRequest)] = _ => Task.FromResult(false.ToResult());
    requests.Handlers[nameof(IBookingSubmitService.Quote)] = args => rig.Service.Quote(
      (string)args[0]!, (IReadOnlyList<BookingSubmitLine>)args[1]!, (string[]?)args[2], (int)args[3]!, (bool)args[4]!, (SlotAdmission?)args[5]);
    var orders = Stub<IPayNowOrderService>.Make(out var gateway);
    await using var host = await PiiHost.StartWithConfiguration(s =>
    {
      s.AddSingleton(submit);
      s.Configure<PaymentOption>(o => { o.PayNow.Enabled = true; o.PayNow.BookingsEnabled = true; });
      s.Configure<BookingOption>(o => { o.MultiTripSubmitEnabled = true; o.MaxLinesPerSubmit = 10; });
    }, orders);
    var line = new
    {
      date = "01-06-2050", time = "08:00:00", direction = "JToW", priority = false, expectedCost = "10",
      passenger = new { fullName = "Test Passenger", gender = "M", passportNumber = "P123", passportExpiry = "01-01-2060" },
      alternativeTimes = together ? null : new[] { "09:00:00" }, together,
    };
    object payload = order ? new { lines = new[] { line }, expectedTotal = "10" }
      : new { lines = new[] { line }, paymentMethod = "paynow" };
    var (status, _, raw, _) = await host.Send(HttpMethod.Post,
      "/api/v1/Booking/user/" + (order ? "paynow-orders" : "quote-lines"), "user", "", payload);
    status.Should().Be(422, raw);
    raw.Should().Contain("payment_method_unavailable");
    gateway.Calls.Should().BeEmpty("no PayNow order or QR is created for a feature line");
    rig.Creates.Should().Be(0);
  }
}
