using App.Error.V1;
using App.StartUp.Options;
using App.StartUp.Registry;
using CSharp_Result;
using Domain.Booking;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.Options;

namespace App.Modules.Bookings.API.V1;

// The "payment to KTMB unclear" audit trail and its one resolution (see docs: robot endpoints, multi-slot booking).
public partial class BookingController
{
  // Tin's append-only record of one check of the KTMB wallet / ticket list for an attempt of a feature row. Any
  // status, any attempt of the row. A retry after a lost response appends another line: the trail is a log.
  [Authorize(Policy = AuthPolicies.OnlyTin), HttpPost("machine/payment-check/{id:guid}")]
  public async Task<ActionResult<BookingPaymentCheck>> RecordPaymentCheck(Guid id,
    [FromQuery, BindRequired] Guid attemptId, [FromBody] BookingPaymentCheckRequest request)
  {
    var result = await service.RecordPaymentCheck(id, attemptId, request);
    return result.IsSuccess() ? this.StatusCode(StatusCodes.Status201Created, result.Get()) : this.ReturnResult(result);
  }

  [Authorize(Policy = AuthPolicies.OnlyTin), HttpGet("machine/payment-check/{id:guid}")]
  public async Task<ActionResult<IReadOnlyList<BookingPaymentCheck>>> PaymentChecksOfAttempt(Guid id,
    [FromQuery, BindRequired] Guid attemptId) =>
    this.ReturnResult(await service.PaymentChecks(id, attemptId));

  // staff: the whole history of the booking, every attempt, or one attempt
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpGet("{id:guid}/payment-checks")]
  public async Task<ActionResult<IReadOnlyList<BookingPaymentCheck>>> PaymentChecks(Guid id,
    [FromQuery] Guid? attemptId = null) =>
    this.ReturnResult(await service.PaymentChecks(id, attemptId));

  // KTMB did not take the money: tin brings the proof, an unclear (Recovering) fenced row reopens as Pending.
  // Off by default (Booking:KtmbNotPaidEnabled): answers 409 feature_disabled and changes nothing.
  [Authorize(Policy = AuthPolicies.OnlyTin), HttpPost("machine/ktmb-not-paid/{id:guid}")]
  public async Task<ActionResult<BookingPrincipalRes>> KtmbNotPaid(Guid id,
    [FromQuery, BindRequired] Guid attemptId, [FromQuery, BindRequired] Guid payToken,
    [FromBody] KtmbNotPaidProof proof, [FromServices] IOptions<BookingOption> options)
  {
    if (!options.Value.KtmbNotPaidEnabled)
      return this.ReturnResult((Result<BookingPrincipalRes>)new BookingSubmitException(409, "feature_disabled",
        "Resolving an unclear KTMB payment as not paid is switched off"));
    var result = await service.KtmbNotPaid(id, attemptId, payToken, proof).Then(b => b?.ToRes(), Errors.MapAll);
    return this.ReturnNullableResult(result,
      new EntityNotFound("Booking not found", typeof(Booking), id.ToString()));
  }
}
