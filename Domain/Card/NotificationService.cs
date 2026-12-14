using CSharp_Result;
using Domain.Booking;
using Microsoft.Extensions.Logging;

namespace Domain.Card;

public class CardNotificationService(
  IBookingEmailNotifier emailNotifier,
  ILogger<CardNotificationService> logger
) : ICardNotificationService
{
  public async Task<Result<Unit>> NotifyCardDeclined(CardDeclinedNotice notice)
  {
    var user = notice.Booking.User;
    if (string.IsNullOrWhiteSpace(user.Record.Email))
    {
      logger.LogWarning("Cannot send card-declined email: user {UserId} has no email", user.Id);
      return new Unit();
    }
    return await emailNotifier.SendNotification(
      new BookingEmailNotificationRequest
      {
        User = user,
        Booking = notice.Booking.Principal,
        Type = BookingEmailNotificationType.CardDeclined,
        Card = notice.Card,
        ReactivationToken = notice.ReactivationToken,
      }
    );
  }
}
