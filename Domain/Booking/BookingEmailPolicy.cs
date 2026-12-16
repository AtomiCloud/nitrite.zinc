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
        or BookingEmailNotificationType.CardRefundSent;

  public static bool ShouldSend(UserRecord user, BookingEmailNotificationType type) =>
    !string.IsNullOrWhiteSpace(user.Email) && (user.EmailNotifications || AlwaysSent(type));
}
