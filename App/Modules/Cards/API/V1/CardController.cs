using System.Net.Mime;
using App.Error.V1;
using App.Modules.Common;
using App.Modules.Payments;
using App.StartUp.Options;
using App.StartUp.Registry;
using App.StartUp.Services.Auth;
using App.Utility;
using Asp.Versioning;
using CSharp_Result;
using Domain.Card;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace App.Modules.Cards.API.V1;

// CARD-V1 section 2.3. The customer is always the signed-in user (the Logto
// sub): there is no userId in the URL, so one customer can never touch another's card.
[ApiVersion(1.0)]
[ApiController]
[Consumes(MediaTypeNames.Application.Json)]
[Route("api/v{version:apiVersion}/[controller]")]
public class CardController(
  ICardService service,
  CompleteCardSetupReqValidator completeValidator,
  IOptions<PaymentOption> paymentOptions,
  IAuthHelper authHelper,
  ICardChargeRepository chargeRepo,
  ICardSettlement settlement,
  ICardRefunds refunds
) : AtomiControllerBase(authHelper)
{
  private Task<Result<Unit>> Enabled() =>
    PaymentFeatures.RequireAsync(paymentOptions.Value.Card.Enabled, PaymentFeatures.Card);

  private Result<string> Me() =>
    this.Sub() is { Length: > 0 } s
      ? s
      : new CardOperationException(
        CardFailureKind.Unauthenticated,
        CardCodes.TokenInvalid,
        "Sign in first"
      );

  private CardRes Show(SavedCard c) => c.ToRes(service.CanReactivate(c));

  // admin worklist: charges in a state (CaptureFailed, Unknown, Capturing, ...)
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpGet("charges")]
  public async Task<ActionResult<IEnumerable<CardChargeRes>>> Charges([FromQuery] string state = "CaptureFailed", [FromQuery] int limit = 100)
  {
    if (!Enum.TryParse<CardChargeState>(state, true, out var st))
      return this.BadRequest("Unknown charge state");
    var r = await this
      .Enabled()
      .ThenAwait(_ => chargeRepo.ListByState(st, Math.Clamp(limit, 1, 500)))
      .Then(l => l.Select(c => c.ToRes()), Errors.MapNone);
    return this.ReturnResult(r);
  }

  // admin worklist: refunds in a status (Failed, Requested, ...). Support access: stays available when new card
  // activity (Card.Enabled) is switched off, because refunds owed to cards keep being worked either way.
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpGet("refunds")]
  public async Task<ActionResult<IEnumerable<CardRefundRes>>> Refunds([FromQuery] string status = "Failed", [FromQuery] int limit = 100)
  {
    if (!Enum.TryParse<CardRefundStatus>(status, true, out var st))
      return this.BadRequest("Unknown refund status");
    var r = (await refunds.List(st, Math.Clamp(limit, 1, 500))).Then(l => l.Select(x => x.ToRes()), Errors.MapNone);
    return this.ReturnResult(r);
  }

  // admin: send a Failed refund again. The same request id while the failure is ambiguous; a new one only after the
  // gateway authoritatively failed it and the outstanding amount was reconciled. Answers what really happened
  // (Reopened=false: it was not Failed; Status: where it ended). Stays available when Card.Enabled is off.
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("refunds/{id:guid}/retry")]
  public async Task<ActionResult<CardRefundRetryRes>> RetryRefund(Guid id)
  {
    var r = (await refunds.AdminRetry(id)).Then(s => new CardRefundRetryRes(s != null, s?.ToString()), Errors.MapNone);
    return this.ReturnResult(r);
  }

  // admin: release one open authorisation by hand (never one that belongs to a buying / bought booking)
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("charges/{id:guid}/void")]
  public async Task<ActionResult<bool>> VoidCharge(Guid id)
  {
    var r = await this.Enabled().ThenAwait(_ => settlement.AdminVoid(id));
    return this.ReturnResult(r);
  }

  // admin: write off a CaptureFailed charge once its gateway hold is released (lets the account be erased)
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("charges/{id:guid}/resolve")]
  public async Task<ActionResult<bool>> ResolveCharge(Guid id)
  {
    var r = await this.Enabled().ThenAwait(_ => settlement.AdminResolve(id));
    return this.ReturnResult(r);
  }

  // the current card, or 404
  [Authorize, HttpGet]
  public async Task<ActionResult<CardRes>> Get()
  {
    var r = await this
      .Enabled()
      .ThenAwait(_ => this.Me().ToAsyncResult())
      .ThenAwait(me => service.GetCurrent(me))
      .Then(c => c == null ? null : this.Show(c), Errors.MapNone);
    return this.ReturnNullableResult(
      r,
      new App.Error.V1.EntityNotFound("No saved card", typeof(SavedCard), this.Sub() ?? "none")
    );
  }

  // start a card save: the browser element needs the returned client secret
  [Authorize, HttpPost("setup")]
  public async Task<ActionResult<CardSetupRes>> Setup()
  {
    var r = await this
      .Enabled()
      .ThenAwait(_ => this.Me().ToAsyncResult())
      .ThenAwait(me => service.Setup(me))
      .Then(s => s.ToRes(), Errors.MapNone);
    return this.ReturnResult(r);
  }

  // the browser finished 3DS: zinc re-reads the consent and only a VERIFIED one activates
  [Authorize, HttpPost("setup/{setupId:guid}/complete")]
  public async Task<ActionResult<CardRes>> Complete(
    Guid setupId,
    [FromBody] CompleteCardSetupReq req
  )
  {
    var r = await this
      .Enabled()
      .ThenAwait(_ => this.Me().ToAsyncResult())
      .ThenAwait(me =>
        completeValidator
          .ValidateAsyncResult(req, "Invalid CompleteCardSetupReq")
          .ThenAwait(v => service.Complete(me, setupId, v.ConsentId))
      )
      .Then(this.Show, Errors.MapNone);
    return this.ReturnResult(r);
  }

  // remove the current card; its waiting bookings stay queued but are skipped
  [Authorize, HttpDelete]
  public async Task<ActionResult> Remove()
  {
    var r = await this
      .Enabled()
      .ThenAwait(_ => this.Me().ToAsyncResult())
      .ThenAwait(me => service.Remove(me));
    return this.ReturnUnitResult(r);
  }

  // "I have updated my card". Signed in, or anonymously with the email token.
  [AllowAnonymous, HttpPost("reactivate")]
  public async Task<ActionResult<CardRes>> Reactivate([FromBody] ReactivateCardReq? req)
  {
    var token = string.IsNullOrWhiteSpace(req?.Token) ? null : req.Token;
    var r = await this
      .Enabled()
      .ThenAwait(_ => service.Reactivate(token == null ? this.Sub() : null, token))
      .Then(this.Show, Errors.MapNone);
    return this.ReturnResult(r);
  }

  // What the email landing page shows before Confirm. GET never changes anything
  // (mail scanners open links), so this only reads.
  [AllowAnonymous, HttpGet("reactivate/preview")]
  public async Task<ActionResult<CardTokenPreviewRes>> Preview([FromQuery] string? token)
  {
    var r = await this
      .Enabled()
      .ThenAwait(_ => service.PeekToken(token ?? string.Empty))
      .Then(c => new CardTokenPreviewRes(c.Brand, c.Last4, c.ExpMonth, c.ExpYear), Errors.MapNone);
    return this.ReturnResult(r);
  }
}
