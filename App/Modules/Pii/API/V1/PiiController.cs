using System.Net.Mime;
using App.Modules.Common;
using App.StartUp.Registry;
using App.StartUp.Services.Auth;
using App.Utility;
using Asp.Versioning;
using CSharp_Result;
using Domain.Booking;
using Domain.Pii;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace App.Modules.Pii.API.V1;

// Staff see customers' names, passports and emails MASKED by default (see
// PiiMaskingFilter). This controller is the only way to see the real values:
// type the username exactly as the customer gave it in their support request.
// Every attempt, successful or not, is written to an append-only audit table.
[ApiVersion(1.0)]
[ApiController]
[Consumes(MediaTypeNames.Application.Json)]
[Route("api/v{version:apiVersion}")]
public class PiiController(
  IPiiRevealService service,
  IPiiScopedAccessService scoped,
  IBookingStorage storage,
  RevealPiiReqValidator revealValidator,
  BookingPiiAccessReqValidator accessValidator,
  PiiAuditQueryValidator auditValidator,
  ILogger<PiiController> logger,
  IAuthHelper h
) : AtomiControllerBase(h)
{
  // 200: the unmasked bundle of that user only. 403 reveal_username_mismatch
  // (wrong username OR unknown user, same body). 429 reveal_rate_limited.
  // Revealing your own id is a no-op (200, nothing audited).
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("User/{userId}/pii/reveal")]
  public async Task<ActionResult<PiiRevealRes>> Reveal(string userId, [FromBody] RevealPiiReq req)
  {
    var actor = this.Sub();
    if (actor == null)
      return this.ReturnResult(
        (Result<PiiRevealRes>)new App.Error.V1.Unauthenticated("You are not authenticated").ToException()
      );

    var revealed = await revealValidator
      .ValidateAsyncResult(req, "Invalid RevealPiiReq")
      .ThenAwait(r =>
        service.Reveal(
          new PiiRevealRequest
          {
            ActorUserId = actor,
            SubjectUserId = userId,
            Username = r.Username,
            Reason = r.Reason,
            RequesterIp = this.RequesterIp(),
          }
        )
      );

    if (revealed.IsFailure())
      return this.ReturnResult((Result<PiiRevealRes>)revealed.FailureOrDefault()!);

    var bundle = revealed.SuccessOrDefault()!;
    var links = await this.TicketLinks(bundle);
    this.Response.Headers.CacheControl = "no-store";
    return this.Ok(bundle.ToRes(links));
  }

  // The payout number of ONE PayNow withdrawal that needs a manual payout
  // (Pending / RequireManualIntervention): staff must pay the real number and
  // have no username to type. Audited as reason "manual payout". 409
  // pii_scope_not_applicable for any other state (that attempt is audited too).
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("Withdrawal/{id:guid}/payout-details")]
  public async Task<ActionResult<PayoutDetailsRes>> PayoutDetails(Guid id)
  {
    var actor = this.Sub();
    if (actor == null)
      return this.ReturnResult(
        (Result<PayoutDetailsRes>)new App.Error.V1.Unauthenticated("You are not authenticated").ToException()
      );
    var x = await scoped
      .PayoutDetails(actor, id, this.RequesterIp())
      .Then(d => d.ToRes(), Errors.MapAll);
    this.Response.Headers.CacheControl = "no-store";
    return this.ReturnResult(x);
  }

  // A booking's passenger + ticket for staff work that cannot wait for a
  // username, gated by the booking's status per purpose (manual_intervention:
  // RequireManualIntervention; ticket_repair: Completed; terminate_refund:
  // Terminated / Refunded). Audited with the purpose as the reason.
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("Booking/{id:guid}/pii/access")]
  public async Task<ActionResult<BookingPiiAccessRes>> BookingAccess(
    Guid id,
    [FromBody] BookingPiiAccessReq req
  )
  {
    var actor = this.Sub();
    if (actor == null)
      return this.ReturnResult(
        (Result<BookingPiiAccessRes>)new App.Error.V1.Unauthenticated("You are not authenticated").ToException()
      );
    var granted = await accessValidator
      .ValidateAsyncResult(req, "Invalid BookingPiiAccessReq")
      .ThenAwait(r => scoped.BookingAccess(actor, id, r.Purpose.ToPurpose(), this.RequesterIp()));
    if (granted.IsFailure())
      return this.ReturnResult((Result<BookingPiiAccessRes>)granted.FailureOrDefault()!);

    var access = granted.SuccessOrDefault()!;
    string? link = null;
    if (access.TicketKey != null)
    {
      var resolved = await storage.Get(access.TicketKey);
      if (resolved.IsSuccess())
        link = resolved.SuccessOrDefault();
      else
        logger.LogWarning(resolved.FailureOrDefault(), "Failed to resolve ticket link for booking {Booking}", id);
    }
    this.Response.Headers.CacheControl = "no-store";
    return this.Ok(access.ToRes(link));
  }

  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpGet("Admin/pii-audit")]
  public async Task<ActionResult<PiiAuditPageRes>> Audit([FromQuery] PiiAuditQuery query)
  {
    var x = await auditValidator
      .ValidateAsyncResult(query, "Invalid PiiAuditQuery")
      .ThenAwait(q => service.SearchAudit(q.ToDomain()))
      .Then(
        p => new PiiAuditPageRes(
          p.Items.Select(a => a.ToRes()).ToArray(),
          Math.Max(query.Page ?? 1, 1),
          PiiRevealPolicy.PageSize,
          p.Total
        ),
        Errors.MapAll
      );
    return this.ReturnResult(x);
  }

  // a ticket that cannot be resolved degrades to no link, never a failed reveal
  private async Task<IReadOnlyDictionary<Guid, string?>> TicketLinks(PiiReveal bundle)
  {
    var withTicket = bundle.Bookings.Where(b => b.TicketKey != null).ToArray();
    var resolved = await Task.WhenAll(
      withTicket.Select(async b =>
      {
        var link = await storage.Get(b.TicketKey!);
        if (link.IsFailure())
          logger.LogWarning(link.FailureOrDefault(), "Failed to resolve ticket link for revealed booking {Booking}", b.BookingId);
        return (b.BookingId, Link: link.IsSuccess() ? link.SuccessOrDefault() : null);
      })
    );
    return resolved.ToDictionary(x => x.BookingId, x => x.Link);
  }

  // best effort: first hop of X-Forwarded-For (set by the ingress), else the socket peer
  private string? RequesterIp()
  {
    var forwarded = this.Request.Headers["X-Forwarded-For"].FirstOrDefault()?.Split(',')[0].Trim();
    var ip = string.IsNullOrEmpty(forwarded)
      ? this.HttpContext.Connection.RemoteIpAddress?.ToString()
      : forwarded;
    return ip is { Length: > 64 } ? ip[..64] : ip;
  }
}
