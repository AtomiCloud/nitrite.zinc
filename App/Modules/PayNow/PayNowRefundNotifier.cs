using CSharp_Result;
using Domain.Booking;
using Domain.PayNow;

namespace App.Modules.PayNow;

// "Your PayNow refund was sent": one email per booking refund, through the booking email path (verified address only)
public class PayNowRefundNotifier(IBookingRepository bookings, IBookingEmailNotifier email) : IPayNowRefundNotifier
{
  public async Task<Result<Unit>> RefundSent(PayNowRefund refund, Func<Task<bool>>? stillValid = null)
  {
    var read = await bookings.Get(null, refund.BookingId);
    if (read.IsFailure())
      return read.FailureOrDefault()!;
    if (read.Get() is not { } b)
      return new Unit();
    // the refund may have changed (or the claim run out) while the booking was read: check right before the transport
    if (stillValid != null && !await stillValid())
      return new InvalidOperationException("Refund email not sent: its claim is no longer valid");
    return await email.SendNotification(
      new BookingEmailNotificationRequest
      {
        User = b.User,
        Booking = b.Principal,
        Type = BookingEmailNotificationType.PayNowRefundSent,
        RefundAmount = refund.Amount,
        PayNowRefund = new PayNowRefundDetails
        {
          Reason = refund.Reason,
          Amount = refund.Amount,
          SentAt = refund.SettledAt ?? refund.UpdatedAt,
          PayeePhoneMasked = PayNowMask.Phone(refund.PayeePhone),
        },
      }
    );
  }
}
