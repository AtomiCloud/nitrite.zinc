using CSharp_Result;
using Domain.Booking;
using Domain.PayNow;

namespace App.Modules.PayNow;

// The receipt of a paid PayNow order: one email listing every booking, through the booking email path (so the
// verified-address rule applies)
public class PayNowNotifier(IBookingRepository bookings, IBookingEmailNotifier email, ILogger<PayNowNotifier> logger)
  : IPayNowNotifier
{
  public async Task<Result<Unit>> Receipt(PayNowOrder order)
  {
    var lines = new List<(Booking Booking, PayNowReceiptLine Line)>();
    foreach (var id in order.BookingIds)
    {
      var read = await bookings.Get(null, id);
      if (read.IsFailure())
        return read.FailureOrDefault()!;
      if (read.Get() is { } b)
        lines.Add((b, new PayNowReceiptLine(b.Principal.Record, b.Transaction.Record.Amount, b.Principal.PriorityFee ?? 0m)));
    }
    if (lines.Count == 0)
    {
      logger.LogWarning("PayNow receipt for order {OrderId}: no bookings found", order.Id);
      return new Unit();
    }
    var shares = PayNowAmounts.Allocate(order.PaidAmount ?? order.GatewayAmount,
      lines.Select(l => (l.Booking.Principal.Id, l.Line.Amount + l.Line.PriorityFee)).ToList());
    lines = lines.Select(l => (l.Booking, l.Line with { Paid = shares.TryGetValue(l.Booking.Principal.Id, out var p) ? p : null }))
      .ToList();
    var first = lines[0].Booking;
    return await email.SendNotification(
      new BookingEmailNotificationRequest
      {
        User = first.User,
        Booking = first.Principal,
        Type = BookingEmailNotificationType.PayNowReceipt,
        Receipt = new PayNowReceiptDetails
        {
          OrderId = order.Id,
          Total = order.PaidAmount ?? order.GatewayAmount,
          PaidAt = order.PaidAt ?? DateTime.UtcNow,
          PayeePhoneMasked = PayNowMask.Phone(order.PayeePhone),
          Lines = lines.Select(l => l.Line).ToList(),
        },
      }
    );
  }
}
