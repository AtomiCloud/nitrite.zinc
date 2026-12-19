using App.Error.V1;
using App.StartUp.Registry;
using CSharp_Result;
using Domain.Booking;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace App.Modules.Bookings.API.V1;

public partial class BookingController
{
  private async Task<Result<BookingRes>> WithPartyMembers(BookingRes booking)
  {
    if (booking.Principal.PartyId == null)
      return booking;
    var members = await service.Search(new BookingSearch
    { PartyId = booking.Principal.PartyId, UserId = booking.Principal.UserId, Limit = 10, Skip = 0 });
    return members.IsFailure()
      ? members.FailureOrDefault()!
      : booking with { PartyMembers = members.Get().Select(b => b.Id).ToArray() };
  }

  [Authorize(Policy = AuthPolicies.OnlyTin), HttpPost("machine/paying/{id:guid}")]
  public async Task<ActionResult<BookingPayGrantRes>> Paying(Guid id,
    [FromQuery, BindRequired] Guid attemptId, [FromQuery, BindRequired] Guid payToken)
  {
    var result = await service.Paying(id, attemptId, payToken).Then(b => b == null ? null
      : new BookingPayGrantRes(b.PayStartedAt!.Value, b.BuyAttemptId!.Value, b.PayToken!.Value), Errors.MapAll);
    return this.ReturnNullableResult(result,
      new EntityNotFound("Booking not found", typeof(Booking), id.ToString()));
  }

  [Authorize(Policy = AuthPolicies.OnlyTin), HttpPost("machine/pay-not-sent/{id:guid}")]
  public async Task<ActionResult<BookingPrincipalRes>> PayNotSent(Guid id,
    [FromQuery, BindRequired] Guid attemptId, [FromQuery, BindRequired] Guid payToken)
  {
    var result = await service.PayNotSent(id, attemptId, payToken).Then(b => b?.ToRes(), Errors.MapAll);
    return this.ReturnNullableResult(result,
      new EntityNotFound("Booking not found", typeof(Booking), id.ToString()));
  }

  [Authorize(Policy = AuthPolicies.OnlyTin), HttpGet("machine/attempt-evidence/{id:guid}")]
  public async Task<ActionResult<IReadOnlyList<BookingAttemptEvidence>>> AttemptEvidence(Guid id,
    [FromQuery, BindRequired] Guid attemptId)
  {
    var result = await service.AttemptEvidence(id, attemptId);
    return this.ReturnResult(result);
  }

  [Authorize(Policy = AuthPolicies.OnlyTin), HttpPost("machine/attempt-evidence/{id:guid}")]
  public async Task<ActionResult<BookingAttemptEvidence>> RecordAttemptEvidence(Guid id,
    [FromQuery, BindRequired] Guid attemptId, [FromBody] BookingAttemptEvidenceRequest request,
    [FromQuery] Guid? payToken = null)
  {
    var result = await service.RecordAttemptEvidence(id, attemptId, payToken, request);
    return this.ReturnResult(result);
  }
}
