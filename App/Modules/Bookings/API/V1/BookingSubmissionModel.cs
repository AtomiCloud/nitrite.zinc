using System.Security.Cryptography;
using System.Text.Json;
using Domain.Booking;
using FluentValidation;

namespace App.Modules.Bookings.API.V1;

public record BookingLineReq(string Date, string Time, string Direction,
  BookingPassengerReq Passenger, bool Priority = false, string? ExpectedCost = null)
{
  public CreateBookingReq AsPurchase() => new(Date, Time, Direction, Passenger, ExpectedCost, "card");
  public BookingSubmitLine ToDomain() => new(this.AsPurchase().Normalize().ToRecord(), Priority, ExpectedCost);
}

// PaymentMethod: "card" (default) or "paynow" (a PayNow order quote: no saved card needed or checked)
public record BookingLinesReq(IReadOnlyList<BookingLineReq> Lines, string? PaymentMethod = null)
{
  public bool IsPayNow => string.Equals(this.PaymentMethod, "paynow", StringComparison.OrdinalIgnoreCase);
}
public record SubmitBookingLinesReq(IReadOnlyList<BookingLineReq> Lines, string ExpectedTotal)
{
  // Hash the parsed wire contract before normalization. Persist no request/passenger data.
  public string RequestHash() => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this)));
}

internal class BookingLineReqValidator : AbstractValidator<BookingLineReq>
{
  public BookingLineReqValidator(bool submit)
  {
    this.RuleFor(x => x.AsPurchase().Normalize()).SetValidator(new CreateBookingReqValidator());
    if (submit)
      this.RuleFor(x => x.ExpectedCost).NotNull().Must(x => x != null && BookingPriceQuote.IsCanonical(x));
  }
}

public class BookingLinesReqValidator : AbstractValidator<BookingLinesReq>
{
  public BookingLinesReqValidator()
  {
    this.RuleFor(x => x.Lines).NotNull();
    this.RuleForEach(x => x.Lines).NotNull().SetValidator(new BookingLineReqValidator(false));
    this.RuleFor(x => x.PaymentMethod)
      .Must(m => m == null || m.Equals("card", StringComparison.OrdinalIgnoreCase) || m.Equals("paynow", StringComparison.OrdinalIgnoreCase))
      .WithMessage("PaymentMethod must be 'card' or 'paynow'");
  }
}

public class SubmitBookingLinesReqValidator : AbstractValidator<SubmitBookingLinesReq>
{
  public SubmitBookingLinesReqValidator()
  {
    this.RuleFor(x => x.Lines).NotNull();
    this.RuleForEach(x => x.Lines).NotNull().SetValidator(new BookingLineReqValidator(true));
    this.RuleFor(x => x.ExpectedTotal).NotNull().Must(x => x != null && BookingPriceQuote.IsCanonical(x));
  }
}

// One idempotency contract for the two booking-creating endpoints (submit-lines and purchase).
public static class BookingIdempotency
{
  public const string Header = "Idempotency-Key";

  // The hash covers the parsed wire body before normalization, prefixed so a purchase and a submit can never
  // share a hash. The key is scoped per user by the table's unique (user, key) index.
  public static string PurchaseHash(CreateBookingReq req) =>
    Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { Endpoint = "purchase", Body = req })));
}
