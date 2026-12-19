using System.Net.Mime;
using App.Modules.Bookings.API.V1;
using App.Modules.Common;
using App.Modules.Payments;
using App.Modules.Pii;
using App.StartUp.Options;
using App.StartUp.Registry;
using App.StartUp.Services.Auth;
using App.Utility;
using Asp.Versioning;
using CSharp_Result;
using Domain.Booking;
using Domain.Exceptions;
using Domain.PayNow;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace App.Modules.PayNow.API.V1;

// PayNow at buy: ONE QR pays for 1..N bookings (the same lines as submit-lines). The routes live under Booking/.
[ApiVersion(1.0)]
[ApiController]
[Consumes(MediaTypeNames.Application.Json)]
[Route("api/v{version:apiVersion}/Booking")]
public class PayNowOrderController(
  IPayNowOrderService orders,
  IOptions<PaymentOption> paymentOptions,
  IOptions<BookingOption> bookingOptions,
  IAuthHelper helper
) : AtomiControllerBase(helper)
{
  // body hash of a PayNow order: prefixed so it can never equal a submit-lines / purchase hash under the same key
  public static string RequestHash(SubmitBookingLinesReq req) => "paynow:" + req.RequestHash();

  [Authorize, HttpPost("{userId}/paynow-orders")]
  public async Task<ActionResult<PayNowOrderRes>> Create(
    string userId,
    [FromBody] SubmitBookingLinesReq req,
    [FromServices] IBookingSubmitService submit,
    [FromHeader(Name = BookingIdempotency.Header)] string? idempotencyKey,
    [FromServices] Domain.Discount.IDiscountService? discounts = null
  )
  {
    var result = await this.GuardOrAllAsync(userId, AuthRoles.Field, AuthRoles.Admin)
      .ThenAwait(_ => Task.FromResult(PayNowGate(paymentOptions.Value, bookingOptions.Value, req?.Lines?.Count ?? 0)))
      .ThenAwait(async _ =>
      {
        var valid = await new SubmitBookingLinesReqValidator().ValidateAsyncResult(req, "Invalid PayNow order");
        if (valid.IsSuccess() && req.Lines.Any(l => l.ToDomain().IsFeature))
          valid = new BookingSubmitException(422, "payment_method_unavailable", "Multi-slot and together bookings require the saved card");
        if (valid.IsSuccess() || req == null)
          return valid;
        // a reused key with a changed body is the documented 409, even when the new body is also malformed
        var reused = await submit.KeyReusedWithDifferentRequest(userId, idempotencyKey ?? "", RequestHash(req));
        return reused.IsSuccess() && reused.SuccessOrDefault()
          ? new BookingSubmitException(409, "idempotency_conflict", "Idempotency-Key was used for a different request")
          : valid;
      })
      .ThenAwait(valid => orders.Create(userId, idempotencyKey ?? "", RequestHash(valid),
        new BookingSubmitRequest(valid.Lines.Select(l => l.ToDomain()).ToArray(), valid.ExpectedTotal),
        this.Sub() == userId ? helper.FieldToScope(this.HttpContext.User, AuthRoles.Field).ToArray() : null,
        bookingOptions.Value.MaxLinesPerSubmit))
      .Then(o => o.ToRes(), Errors.MapNone);
    // the failure's price lines (line_problems, price_changed) hide targeted discount names from staff, as submit-lines
    if (this.Sub() != userId && result.FailureOrDefault() is BookingSubmitException bse)
      result = (Result<PayNowOrderRes>)bse.HideDiscountNames(await BookingController.PublicDiscountNames(discounts));
    return this.ReturnResult(Gateway(result));
  }

  // the customer polls this every few seconds while the QR is shown
  [Authorize, HttpGet("{userId}/paynow-orders/{orderId:guid}")]
  public async Task<ActionResult<PayNowOrderRes>> Get(string userId, Guid orderId)
  {
    var result = await this.GuardOrAllAsync(userId, AuthRoles.Field, AuthRoles.Admin)
      .ThenAwait(_ => Task.FromResult(PaymentFeatures.Require(paymentOptions.Value.PayNow.Enabled, PaymentFeatures.PayNow)))
      .ThenAwait(_ => orders.Get(userId, orderId, refresh: true))
      .ThenAwait(o => Task.FromResult(o is { } found
        ? found.ToRes().ToResult()
        : (Result<PayNowOrderRes>)new Domain.Exceptions.NotFoundException(typeof(PayNowOrder), orderId.ToString())));
    return this.ReturnResult(Gateway(result));
  }

  [Authorize, HttpPost("{userId}/paynow-orders/{orderId:guid}/cancel")]
  public async Task<ActionResult<PayNowOrderRes>> Cancel(string userId, Guid orderId)
  {
    var result = await this.GuardOrAllAsync(userId, AuthRoles.Field, AuthRoles.Admin)
      .ThenAwait(_ => Task.FromResult(PaymentFeatures.Require(paymentOptions.Value.PayNow.Enabled, PaymentFeatures.PayNow)))
      .ThenAwait(_ => orders.Cancel(userId, orderId))
      .Then(o => o.ToRes(), Errors.MapNone);
    return this.ReturnResult(Gateway(result));
  }

  // admin: every PayNow order (payee masked)
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpGet("paynow-orders")]
  public async Task<ActionResult<IEnumerable<PayNowOrderRes>>> Search([FromQuery] PayNowOrderSearchQuery query)
  {
    PayNowOrderStatus? status = null;
    if (!string.IsNullOrEmpty(query.Status))
    {
      if (!Enum.TryParse<PayNowOrderStatus>(query.Status, true, out var parsed))
        return this.ReturnResult(
          (Result<IEnumerable<PayNowOrderRes>>)new BookingSubmitException(400, "invalid_status", "Unknown PayNow order status"));
      status = parsed;
    }
    var result = await orders
      .Search(status, query.UserId, Math.Clamp(query.Limit ?? 50, 1, 200), Math.Max(query.Skip ?? 0, 0))
      .Then(x => x.Select(o => o.ToRes()), Errors.MapNone);
    return this.ReturnResult(result);
  }

  public static Result<Unit> PayNowGate(PaymentOption payment, BookingOption booking, int lines)
  {
    var on = PaymentFeatures.Require(payment.PayNow.Enabled, PaymentFeatures.PayNow)
      .Then(_ => PaymentFeatures.Require(payment.PayNow.BookingsEnabled, PaymentFeatures.PayNowBookings));
    if (on.IsFailure())
      return on;
    // one QR for several trips is the multi-trip cart: the same rollout switch as card
    return lines > 1 && !booking.MultiTripSubmitEnabled
      ? PaymentFeatures.Require(false, "booking.multiTripSubmit")
      : new Unit();
  }

  // a gateway or transport fault the domain did not classify is a 502 "paynow_unavailable", never a 500
  private static Result<T> Gateway<T>(Result<T> r) =>
    r.FailureOrDefault()
      is App.Modules.Payments.Airwallex.AirwallexCardApiException
        or HttpRequestException
        or OperationCanceledException
        or InvalidOperationException
      ? new BookingSubmitException(502, "paynow_unavailable", "PayNow is not available right now; please try again")
      : r;
}

public record PayNowOrderSearchQuery(string? Status, string? UserId, int? Limit, int? Skip);

public record PayNowPayeeRes(string LegalName, string Phone);

// The argon contract (docs/contributor/payment/features/paynow-orders.mdx)
// Payee + ClientSecret are the owner's: PiiMasking masks the payee and drops the secret for anyone else
public record PayNowOrderRes(
  Guid OrderId,
  string UserId,
  string Status,
  IReadOnlyList<Guid> BookingIds,
  int LineCount,
  string Total,
  string Currency,
  DateTime ExpiresAt,
  string? QrCode,
  string? QrPageUrl,
  string? IntentId,
  string? ClientSecret,
  PayNowPayeeRes Payee,
  DateTime? PaidAt,
  string Message
);

public static class PayNowOrderMapper
{
  public static PayNowOrderRes ToRes(this PayNowOrder o) =>
    new(
      o.Id,
      o.UserId,
      o.Status.ToString(),
      o.BookingIds,
      o.BookingIds.Count,
      o.GatewayAmount.ToString("0.00", global::System.Globalization.CultureInfo.InvariantCulture),
      o.Currency,
      DateTime.SpecifyKind(o.ExpiresAt, DateTimeKind.Utc),
      o.IsOpen ? o.QrCode : null,
      o.IsOpen ? o.QrPageUrl : null,
      o.IntentId,
      o.IsOpen ? o.ClientSecret : null,
      new PayNowPayeeRes(o.PayeeLegalName, o.PayeePhone),
      o.PaidAt,
      $"{o.BookingIds.Count} separate bookings"
    );
}
