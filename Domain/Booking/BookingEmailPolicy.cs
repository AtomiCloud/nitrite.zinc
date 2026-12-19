using Domain.User;

namespace Domain.Booking;

public static class BookingEmailPolicy
{
  // Completed carries the ticket and CardDeclined is transactional (the booking is
  // paused until the user acts), so both are sent even when the user turned
  // booking emails off; every other booking email honours the opt-out
  public static bool AlwaysSent(BookingEmailNotificationType type) =>
    type
      is BookingEmailNotificationType.Completed
        or BookingEmailNotificationType.CardDeclined
        or BookingEmailNotificationType.CardRefundSent
        // money was taken: the receipt is transactional
        or BookingEmailNotificationType.PayNowReceipt
        or BookingEmailNotificationType.PayNowRefundSent;

  // Only a VERIFIED address is ever mailed (the identity provider verifies the address with a code).
  // This holds for every type, including the always-sent transactional ones: null (never reported)
  // counts as unverified.
  public static bool IsMailable(UserRecord user) =>
    !string.IsNullOrWhiteSpace(user.Email) && user.EmailVerified == true;

  public static bool ShouldSend(UserRecord user, BookingEmailNotificationType type) =>
    IsMailable(user) && (user.EmailNotifications || AlwaysSent(type));
}
