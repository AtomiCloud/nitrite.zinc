using System.Net.Mime;
using App.Modules.Common;
using App.StartUp.Registry;
using App.StartUp.Services.Auth;
using App.Utility;
using Asp.Versioning;
using CSharp_Result;
using Domain.Booking;
using Domain.PayNow;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace App.Modules.PayNow.API.V1;

// Admin view of what PayNow-paid bookings are owed and where each refund is (docs/contributor/payment/features/paynow-refunds.mdx)
[ApiVersion(1.0)]
[ApiController]
[Consumes(MediaTypeNames.Application.Json)]
[Route("api/v{version:apiVersion}/Booking")]
public class PayNowRefundController(IPayNowRefundService refunds, IAuthHelper helper) : AtomiControllerBase(helper)
{
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpGet("paynow-refunds")]
  public async Task<ActionResult<IEnumerable<PayNowRefundRes>>> Search([FromQuery] PayNowRefundSearchQuery query)
  {
    PayNowRefundStatus? status = null;
    if (!string.IsNullOrEmpty(query.Status))
    {
      if (!Enum.TryParse<PayNowRefundStatus>(query.Status, true, out var parsed) || !Enum.IsDefined(parsed)
        || int.TryParse(query.Status, out _))
        return this.ReturnResult(
          (Result<IEnumerable<PayNowRefundRes>>)new BookingSubmitException(400, "invalid_status", "Unknown PayNow refund status"));
      status = parsed;
    }
    var result = await refunds
      .Search(status, query.UserId, Math.Clamp(query.Limit ?? 50, 1, 200), Math.Max(query.Skip ?? 0, 0))
      .Then(x => x.Select(r => r.ToRes()), Errors.MapNone);
    return this.ReturnResult(result);
  }

  // send again (a failed / parked refund gets a fresh request id, to the customer's CURRENT PayNow details)
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("paynow-refunds/{id:guid}/retry")]
  public async Task<ActionResult<PayNowRefundRes>> Retry(Guid id)
  {
    var result = await refunds.Retry(id).Then(r => r.ToRes(), Errors.MapNone);
    return this.ReturnResult(Gateway(result));
  }

  // step 1 of paying by hand: take the refund out of the sender's hands (refused while a payout of ours is alive)
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("paynow-refunds/{id:guid}/manual-reserve")]
  public async Task<ActionResult<PayNowRefundRes>> ManualReserve(Guid id)
  {
    var result = await refunds.ReserveManual(id).Then(r => r.ToRes(), Errors.MapNone);
    return this.ReturnResult(Gateway(result));
  }

  // the reserved refund was NOT paid by hand after all: back to a human-held state (Retry may follow)
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("paynow-refunds/{id:guid}/manual-release")]
  public async Task<ActionResult<PayNowRefundRes>> ManualRelease(Guid id)
  {
    var result = await refunds.ReleaseManual(id).Then(r => r.ToRes(), Errors.MapNone);
    return this.ReturnResult(Gateway(result));
  }

  // step 2: the reserved refund was paid outside the gateway (bank app): records the reference, sends the email
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("paynow-refunds/{id:guid}/manual-paid")]
  public async Task<ActionResult<PayNowRefundRes>> ManualPaid(Guid id, [FromBody] PayNowManualPaidReq req)
  {
    var result = await refunds.MarkManuallyPaid(id, req?.Reference ?? string.Empty).Then(r => r.ToRes(), Errors.MapNone);
    return this.ReturnResult(Gateway(result));
  }

  private static Result<T> Gateway<T>(Result<T> r) =>
    r.FailureOrDefault()
      is App.Modules.Payments.Airwallex.AirwallexCardApiException
        or HttpRequestException
        or OperationCanceledException
        or InvalidOperationException
      ? new BookingSubmitException(502, "payout_unavailable", "The payout gateway is not available right now; try again")
      : r;
}

public record PayNowRefundSearchQuery(string? Status, string? UserId, int? Limit, int? Skip);

public record PayNowManualPaidReq(string? Reference);

// staff-only and always masked: an admin who must pay by hand reveals the payee through the audited PII reveal
public record PayNowRefundRes(
  Guid Id,
  Guid BookingId,
  Guid OrderId,
  string UserId,
  string Amount,
  string Reason,
  string Status,
  string PayeeNameMasked,
  string PayeePhoneMasked,
  int Generation,
  int Attempts,
  string? FailureReason,
  DateTime? PayableAt,
  DateTime? SettledAt,
  string? ManualReference,
  DateTime? EmailSentAt,
  DateTime CreatedAt,
  DateTime UpdatedAt
);

public static class PayNowRefundMapper
{
  public static PayNowRefundRes ToRes(this PayNowRefund r) =>
    new(
      r.Id,
      r.BookingId,
      r.OrderId,
      r.UserId,
      r.Amount.ToString("0.00", global::System.Globalization.CultureInfo.InvariantCulture),
      r.Reason.ToString(),
      r.Status.ToString(),
      Domain.Pii.PiiMask.Name(r.PayeeLegalName),
      Domain.Pii.PiiMask.Phone(r.PayeePhone),
      r.Generation,
      r.Attempts,
      r.FailureReason,
      r.PayableAt,
      r.SettledAt,
      r.ManualReference,
      r.EmailSentAt,
      r.CreatedAt,
      r.UpdatedAt
    );
}
