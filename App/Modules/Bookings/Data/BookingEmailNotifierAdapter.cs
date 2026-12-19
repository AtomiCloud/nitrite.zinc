using App.StartUp.Email;
using App.StartUp.Options;
using App.StartUp.Registry;
using App.StartUp.Smtp;
using App.Utility;
using CSharp_Result;
using Domain.Booking;
using Domain.Timings;
using Microsoft.Extensions.Options;

namespace App.Modules.Bookings.Data;

public class BookingEmailNotifierAdapter(
  ISmtpClientFactory smtpClientFactory,
  IOptionsMonitor<BrandOptions> options,
  IEmailRenderer emailRenderer,
  ILogger<BookingEmailNotifierAdapter> logger
) : IBookingEmailNotifier
{
  // CompletedAt is stored UTC but user-facing emails always speak SGT
  // (GMT+8); rendering the raw UTC value shows the wrong DAY near midnight
  private static string ToSgtDate(DateTimeOffset? instant) =>
    instant?.UtcDateTime.AddHours(8).ToString("ddd, MMM dd yyyy") ?? "Not Applicable";

  public async Task<Result<(string, string)>> Rendering(BookingEmailNotificationRequest request)
  {
    logger.LogDebug(
      "Rendering {Type} email for user {UserId} booking {BookingId}",
      request.Type,
      request.User.Id,
      request.Booking.Id
    );
    var o = options.CurrentValue;
    var email = request.Type switch
    {
      BookingEmailNotificationType.Cancelled => emailRenderer.RenderEmail("booking-cancelled", new
      {
        baseUrl = o.SiteUrl,
        brandName = o.Name,
        logoUrl = o.LogoUrl,
        tagline = o.Tagline,
        whatsappUrl = o.WhatsAppUrl,
        telegramUrl = o.TelegramUrl,
        supportEmail = o.SupportEmail,
        hasWhatsApp = BrandEmailContacts.IsReal(o.WhatsAppUrl),
        hasTelegram = BrandEmailContacts.IsReal(o.TelegramUrl),
        hasSupportEmail = BrandEmailContacts.IsReal(o.SupportEmail),
        hasContact = BrandEmailContacts.HasAny(o),
        userName = request.User.Record.Username.CapitalizeUsername(),
        userEmail = request.User.Record.Email,
        bookingId = request.Booking.Id,
        direction = request.Booking.Record.Direction == TrainDirection.JToW ? "Johor Bahru → Singapore" : "Singapore → Johor Bahru",
        bookingDate = request.Booking.Record.Date.ToString("ddd, MMM dd yyyy"),
        bookingTime = request.Booking.Record.Time.ToString("HH:mm"),
        cancellationDate = ToSgtDate(request.Booking.Status.CompletedAt),
      }),
      BookingEmailNotificationType.Completed => emailRenderer.RenderEmail("booking-completed", new
      {
        baseUrl = o.SiteUrl,
        brandName = o.Name,
        logoUrl = o.LogoUrl,
        tagline = o.Tagline,
        whatsappUrl = o.WhatsAppUrl,
        telegramUrl = o.TelegramUrl,
        supportEmail = o.SupportEmail,
        hasWhatsApp = BrandEmailContacts.IsReal(o.WhatsAppUrl),
        hasTelegram = BrandEmailContacts.IsReal(o.TelegramUrl),
        hasSupportEmail = BrandEmailContacts.IsReal(o.SupportEmail),
        hasContact = BrandEmailContacts.HasAny(o),
        userName = request.User.Record.Username.CapitalizeUsername(),
        userEmail = request.User.Record.Email,
        bookingId = request.Booking.Id,
        direction = request.Booking.Record.Direction == TrainDirection.JToW ? "Johor Bahru → Singapore" : "Singapore → Johor Bahru",
        bookingDate = request.Booking.Record.Date.ToString("ddd, MMM dd yyyy"),
        bookingTime = request.Booking.Record.Time.ToString("HH:mm"),
        ticketNumber = request.Booking.Complete.TicketNumber,
        bookingNumber = request.Booking.Complete.BookingNumber,
      }),
      BookingEmailNotificationType.Refunded => emailRenderer.RenderEmail("booking-refunded", new
      {
        baseUrl = o.SiteUrl,
        brandName = o.Name,
        logoUrl = o.LogoUrl,
        tagline = o.Tagline,
        userName = request.User.Record.Username.CapitalizeUsername(),
        userEmail = request.User.Record.Email,
        whatsappUrl = o.WhatsAppUrl,
        telegramUrl = o.TelegramUrl,
        supportEmail = o.SupportEmail,
        hasWhatsApp = BrandEmailContacts.IsReal(o.WhatsAppUrl),
        hasTelegram = BrandEmailContacts.IsReal(o.TelegramUrl),
        hasSupportEmail = BrandEmailContacts.IsReal(o.SupportEmail),
        hasContact = BrandEmailContacts.HasAny(o),
        bookingId = request.Booking.Id,
        direction = request.Booking.Record.Direction == TrainDirection.JToW ? "Johor Bahru → Singapore" : "Singapore → Johor Bahru",
        bookingDate = request.Booking.Record.Date.ToString("ddd, MMM dd yyyy"),
        bookingTime = request.Booking.Record.Time.ToString("HH:mm"),
        refundDate = ToSgtDate(request.Booking.Status.CompletedAt),
      }),
      BookingEmailNotificationType.Terminated => emailRenderer.RenderEmail("booking-terminated", new
      {
        baseUrl = o.SiteUrl,
        brandName = o.Name,
        logoUrl = o.LogoUrl,
        tagline = o.Tagline,
        userName = request.User.Record.Username.CapitalizeUsername(),
        userEmail = request.User.Record.Email,
        whatsappUrl = o.WhatsAppUrl,
        telegramUrl = o.TelegramUrl,
        supportEmail = o.SupportEmail,
        hasWhatsApp = BrandEmailContacts.IsReal(o.WhatsAppUrl),
        hasTelegram = BrandEmailContacts.IsReal(o.TelegramUrl),
        hasSupportEmail = BrandEmailContacts.IsReal(o.SupportEmail),
        hasContact = BrandEmailContacts.HasAny(o),
        bookingId = request.Booking.Id,
        direction = request.Booking.Record.Direction == TrainDirection.JToW ? "Johor Bahru → Singapore" : "Singapore → Johor Bahru",
        bookingDate = request.Booking.Record.Date.ToString("ddd, MMM dd yyyy"),
        bookingTime = request.Booking.Record.Time.ToString("HH:mm"),
        terminationDate = ToSgtDate(request.Booking.Status.CompletedAt),
        isCard = request.Card != null || request.RefundAmount != null,
        cardLast4 = request.Card?.Last4 ?? "",
        refundAmount = (request.RefundAmount ?? 0m).ToString("0.00"),
      }),
      BookingEmailNotificationType.Duplicate => emailRenderer.RenderEmail("booking-duplicate", new
      {
        baseUrl = o.SiteUrl,
        brandName = o.Name,
        logoUrl = o.LogoUrl,
        tagline = o.Tagline,
        whatsappUrl = o.WhatsAppUrl,
        telegramUrl = o.TelegramUrl,
        supportEmail = o.SupportEmail,
        hasWhatsApp = BrandEmailContacts.IsReal(o.WhatsAppUrl),
        hasTelegram = BrandEmailContacts.IsReal(o.TelegramUrl),
        hasSupportEmail = BrandEmailContacts.IsReal(o.SupportEmail),
        hasContact = BrandEmailContacts.HasAny(o),
        userName = request.User.Record.Username.CapitalizeUsername(),
        userEmail = request.User.Record.Email,
        bookingId = request.Booking.Id,
        direction = request.Booking.Record.Direction == TrainDirection.JToW ? "Johor Bahru → Singapore" : "Singapore → Johor Bahru",
        bookingDate = request.Booking.Record.Date.ToString("ddd, MMM dd yyyy"),
        bookingTime = request.Booking.Record.Time.ToString("HH:mm"),
        duplicateDate = ToSgtDate(request.Booking.Status.CompletedAt),
      }),
      BookingEmailNotificationType.RequireManualIntervention => emailRenderer.RenderEmail("booking-manual-intervention", new
      {
        baseUrl = o.SiteUrl,
        brandName = o.Name,
        logoUrl = o.LogoUrl,
        tagline = o.Tagline,
        whatsappUrl = o.WhatsAppUrl,
        telegramUrl = o.TelegramUrl,
        supportEmail = o.SupportEmail,
        hasWhatsApp = BrandEmailContacts.IsReal(o.WhatsAppUrl),
        hasTelegram = BrandEmailContacts.IsReal(o.TelegramUrl),
        hasSupportEmail = BrandEmailContacts.IsReal(o.SupportEmail),
        hasContact = BrandEmailContacts.HasAny(o),
        userName = request.User.Record.Username.CapitalizeUsername(),
        userEmail = request.User.Record.Email,
        bookingId = request.Booking.Id,
        direction = request.Booking.Record.Direction == TrainDirection.JToW ? "Johor Bahru → Singapore" : "Singapore → Johor Bahru",
        bookingDate = request.Booking.Record.Date.ToString("ddd, MMM dd yyyy"),
        bookingTime = request.Booking.Record.Time.ToString("HH:mm"),
      }),
      BookingEmailNotificationType.CardRefundSent => emailRenderer.RenderEmail("card-refund-sent", new
      {
        baseUrl = o.SiteUrl,
        brandName = o.Name,
        logoUrl = o.LogoUrl,
        tagline = o.Tagline,
        whatsappUrl = o.WhatsAppUrl,
        telegramUrl = o.TelegramUrl,
        supportEmail = o.SupportEmail,
        hasWhatsApp = BrandEmailContacts.IsReal(o.WhatsAppUrl),
        hasTelegram = BrandEmailContacts.IsReal(o.TelegramUrl),
        hasSupportEmail = BrandEmailContacts.IsReal(o.SupportEmail),
        hasContact = BrandEmailContacts.HasAny(o),
        userName = request.User.Record.Username.CapitalizeUsername(),
        userEmail = request.User.Record.Email,
        bookingId = request.Booking.Id,
        direction = request.Booking.Record.Direction == TrainDirection.JToW ? "Johor Bahru → Singapore" : "Singapore → Johor Bahru",
        bookingDate = request.Booking.Record.Date.ToString("ddd, MMM dd yyyy"),
        bookingTime = request.Booking.Record.Time.ToString("HH:mm"),
        cardLast4 = request.Card?.Last4 ?? "",
        refundAmount = (request.RefundAmount ?? 0m).ToString("0.00"),
      }),
      BookingEmailNotificationType.CardDeclined => emailRenderer.RenderEmail("card-declined", new
      {
        baseUrl = o.SiteUrl,
        brandName = o.Name,
        logoUrl = o.LogoUrl,
        tagline = o.Tagline,
        whatsappUrl = o.WhatsAppUrl,
        telegramUrl = o.TelegramUrl,
        supportEmail = o.SupportEmail,
        hasWhatsApp = BrandEmailContacts.IsReal(o.WhatsAppUrl),
        hasTelegram = BrandEmailContacts.IsReal(o.TelegramUrl),
        hasSupportEmail = BrandEmailContacts.IsReal(o.SupportEmail),
        hasContact = BrandEmailContacts.HasAny(o),
        userName = request.User.Record.Username.CapitalizeUsername(),
        userEmail = request.User.Record.Email,
        bookingId = request.Booking.Id,
        direction = request.Booking.Record.Direction == TrainDirection.JToW ? "Johor Bahru → Singapore" : "Singapore → Johor Bahru",
        bookingDate = request.Booking.Record.Date.ToString("ddd, MMM dd yyyy"),
        bookingTime = request.Booking.Record.Time.ToString("HH:mm"),
        cardLast4 = request.Card?.Last4 ?? "",
        // D2: the button exists only while this card may still be revived
        hasReactivate = request.ReactivationToken != null,
        reactivateUrl = request.ReactivationToken == null ? "" : $"{o.SiteUrl.TrimEnd('/')}/card/updated?t={request.ReactivationToken}",
        manageCardUrl = $"{o.SiteUrl.TrimEnd('/')}/payment-methods",
      }),
      BookingEmailNotificationType.PayNowReceipt when request.Receipt is { } receipt => emailRenderer.RenderEmail("paynow-receipt", new
      {
        baseUrl = o.SiteUrl,
        brandName = o.Name,
        logoUrl = o.LogoUrl,
        tagline = o.Tagline,
        whatsappUrl = o.WhatsAppUrl,
        telegramUrl = o.TelegramUrl,
        supportEmail = o.SupportEmail,
        hasWhatsApp = BrandEmailContacts.IsReal(o.WhatsAppUrl),
        hasTelegram = BrandEmailContacts.IsReal(o.TelegramUrl),
        hasSupportEmail = BrandEmailContacts.IsReal(o.SupportEmail),
        hasContact = BrandEmailContacts.HasAny(o),
        userName = request.User.Record.Username.CapitalizeUsername(),
        userEmail = request.User.Record.Email,
        orderId = receipt.OrderId,
        paidDate = receipt.PaidAt.AddHours(8).ToString("ddd, MMM dd yyyy HH:mm"),
        total = receipt.Total.ToString("0.00"),
        lineCount = receipt.Lines.Count.ToString(),
        payeePhone = receipt.PayeePhoneMasked,
        lines = receipt.Lines.Select(l => new
        {
          direction = l.Booking.Direction == TrainDirection.JToW ? "Johor Bahru → Singapore" : "Singapore → Johor Bahru",
          date = l.Booking.Date.ToString("ddd, MMM dd yyyy"),
          time = l.Booking.Time.ToString("HH:mm"),
          // first name only: the full name and passport stay out of email
          passenger = l.Booking.Passenger.FullName.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "",
          amount = (l.Paid ?? l.Amount + l.PriorityFee).ToString("0.00"),
          priority = l.PriorityFee > 0,
          priorityFee = l.PriorityFee.ToString("0.00"),
        }).ToArray(),
      }),
      BookingEmailNotificationType.PayNowRefundSent when request.PayNowRefund is { } refund => emailRenderer.RenderEmail("paynow-refund-sent", new
      {
        baseUrl = o.SiteUrl,
        brandName = o.Name,
        logoUrl = o.LogoUrl,
        tagline = o.Tagline,
        whatsappUrl = o.WhatsAppUrl,
        telegramUrl = o.TelegramUrl,
        supportEmail = o.SupportEmail,
        hasWhatsApp = BrandEmailContacts.IsReal(o.WhatsAppUrl),
        hasTelegram = BrandEmailContacts.IsReal(o.TelegramUrl),
        hasSupportEmail = BrandEmailContacts.IsReal(o.SupportEmail),
        hasContact = BrandEmailContacts.HasAny(o),
        userName = request.User.Record.Username.CapitalizeUsername(),
        userEmail = request.User.Record.Email,
        bookingId = request.Booking.Id,
        direction = request.Booking.Record.Direction == TrainDirection.JToW ? "Johor Bahru → Singapore" : "Singapore → Johor Bahru",
        bookingDate = request.Booking.Record.Date.ToString("ddd, MMM dd yyyy"),
        bookingTime = request.Booking.Record.Time.ToString("HH:mm"),
        reason = Domain.PayNow.PayNowRefundReasons.Sentence(refund.Reason),
        refundAmount = refund.Amount.ToString("0.00"),
        payeePhone = refund.PayeePhoneMasked,
        refundDate = refund.SentAt.AddHours(8).ToString("ddd, MMM dd yyyy"),
      }),
      _ => throw new ArgumentOutOfRangeException(nameof(request.Type), request.Type, null)
    };



    return await email.Then(x =>
    {
      var subject = (request.Type) switch
      {
        BookingEmailNotificationType.Cancelled => $"{o.Name} - Cancelled Booking",
        BookingEmailNotificationType.Completed => $"{o.Name} - Confirmation",
        BookingEmailNotificationType.Refunded => $"{o.Name} - Refund",
        BookingEmailNotificationType.Terminated => $"{o.Name} - Terminated",
        BookingEmailNotificationType.Duplicate => $"{o.Name} - Duplicate Booking Refunded",
        BookingEmailNotificationType.RequireManualIntervention => $"{o.Name} - Booking Under Review",
        BookingEmailNotificationType.CardRefundSent => $"{o.Name} - Your refund is on its way",
        BookingEmailNotificationType.CardDeclined => $"Your card was declined: your {o.Name} booking is paused",
        BookingEmailNotificationType.PayNowReceipt => $"{o.Name} - PayNow receipt",
        BookingEmailNotificationType.PayNowRefundSent => $"{o.Name} - Your PayNow refund was sent",
        _ => throw new ArgumentOutOfRangeException(nameof(request.Type), request.Type, null)
      };
      return (subject, x);
    }, Errors.MapNone);
  }

  public async Task<Result<Unit>> SendNotification(BookingEmailNotificationRequest request)
  {
    logger.LogDebug(
      "SMTP sender: sending {Type} email for user {UserId} booking {BookingId}",
      request.Type,
      request.User.Id,
      request.Booking.Id
    );
    if (string.IsNullOrWhiteSpace(request.User.Record.Email))
    {
      logger.LogWarning("Cannot send {NotificationType} email - user {UserId} has no email address",
        request.Type, request.User.Id);
      return new Unit();
    }

    if (!BookingEmailPolicy.ShouldSend(request.User.Record, request.Type))
    {
      logger.LogInformation("Skipping {NotificationType} email - user {UserId} has an unverified address or turned booking emails off",
        request.Type, request.User.Id);
      return new Unit();
    }

    try
    {
      var o = options.CurrentValue;
      var smtpClient = smtpClientFactory.Get(SmtpProviders.Transactional);

      // Generate email content using template service
      return await this.Rendering(request)
        .ThenAwait(async r =>
        {
          var (subject, html) = r;
          var smtpMessage = new SmtpEmailMessage
          {
            To = request.User.Record.Email,
            Subject = subject,
            Body = html,
            IsHtml = true,
            FromEmail = o.SenderEmail,
            FromName = o.SenderName
          };
          logger.LogInformation("Sending {NotificationType} email notification to user {UserId}",
            request.Type, request.User.Id);
          return await smtpClient.SendAsync(smtpMessage);
        }, Errors.MapNone)
        .Then(x => new Unit(), Errors.MapNone);

    }
    catch (Exception ex)
    {
      // type + status code only: SMTP exception messages echo the recipient address
      var safe = ex as App.StartUp.Smtp.EmailSendException ?? App.StartUp.Smtp.EmailSendException.From(ex);
      logger.LogError("Failed to send {NotificationType} email notification to user {UserId}: {ErrorType} {StatusCode}",
        request.Type, request.User.Id, safe.ErrorType, safe.StatusCode);
      return safe;
    }
  }
}
