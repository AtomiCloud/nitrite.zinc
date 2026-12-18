using System.Net.Mime;
using App.Error.V1;
using App.Modules.Bookings.API.V1;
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
  IPiiTicketLinks links,
  IBookingService bookings,
  IBookingImageEnricher enrich,
  RevealPiiReqValidator revealValidator,
  BookingPiiAccessReqValidator accessValidator,
  PiiAuditQueryValidator auditValidator,
  ILogger<PiiController> logger,
  IAuthHelper h
) : AtomiControllerBase(h)
{
  // 200: the unmasked bundle of that user only. 403 reveal_username_mismatch
  // (wrong username OR unknown user, same body). 429 reveal_rate_limited.
  // The same gates apply when the target is the caller's own id.
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("User/{userId}/pii/reveal")]
  [TypeFilter(typeof(PiiInvalidRequestAuditFilter), Order = PiiInvalidRequestAuditFilter.FilterOrder, Arguments = [PiiAccessKind.UsernameReveal])]
  public async Task<ActionResult<PiiRevealRes>> Reveal(string userId, [FromBody] RevealPiiReq req)
  {
    var actor = this.Sub();
    if (actor == null)
      return this.ReturnResult(
        (Result<PiiRevealRes>)new Unauthenticated("You are not authenticated").ToException()
      );

    var ip = this.RequesterIp();
    var validated = PiiSubject.IsWellFormed(userId)
      ? await revealValidator.ValidateAsyncResult(req, "Invalid RevealPiiReq")
      : (Result<RevealPiiReq>)
        new ValidationError(
          "Invalid RevealPiiReq",
          new Dictionary<string, string[]> { ["userId"] = ["Not a valid user id"] }
        ).ToException();
    if (validated.IsFailure())
    {
      // a rejected request still leaves a (counted) audit row; past the limit it is a 429
      var rejected = await service.RecordRejected(actor, userId, ip);
      var limited = rejected.FailureOrDefault() as Domain.Exceptions.PiiRevealRateLimitedException;
      if (rejected.IsFailure() && limited == null)
        logger.LogError("Could not audit a rejected PII reveal request");
      return this.ReturnResult(
        (Result<PiiRevealRes>)(limited ?? validated.FailureOrDefault()!)
      );
    }

    var r = validated.SuccessOrDefault()!;
    var revealed = await service.Reveal(
      new PiiRevealRequest
      {
        ActorUserId = actor,
        SubjectUserId = userId,
        Username = r.Username,
        Reason = r.Reason,
        RequesterIp = ip,
      }
    );

    this.Response.Headers.CacheControl = "no-store";
    if (revealed.IsFailure())
      return this.ReturnResult((Result<PiiRevealRes>)revealed.FailureOrDefault()!);

    var bundle = revealed.SuccessOrDefault()!;
    var urls = await this.TicketLinks(bundle);
    return this.Ok(bundle.ToRes(urls));
  }

  // The payout number of ONE PayNow withdrawal that needs a manual payout
  // (Pending / RequireManualIntervention): staff must pay the real number and
  // have no username to type. Audited with reason manual_payout. 409
  // pii_scope_not_applicable for any other state (that attempt is audited too).
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("Withdrawal/{id:guid}/payout-details")]
  public async Task<ActionResult<PayoutDetailsRes>> PayoutDetails(Guid id)
  {
    var actor = this.Sub();
    if (actor == null)
      return this.ReturnResult(
        (Result<PayoutDetailsRes>)new Unauthenticated("You are not authenticated").ToException()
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
  // Terminated / Refunded). Audited with the purpose as the reason. The ticket
  // link lives no longer than ExpiresAt.
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("Booking/{id:guid}/pii/access")]
  [TypeFilter(typeof(PiiInvalidRequestAuditFilter), Order = PiiInvalidRequestAuditFilter.FilterOrder, Arguments = [PiiAccessKind.BookingAccess])]
  public async Task<ActionResult<BookingPiiAccessRes>> BookingAccess(
    Guid id,
    [FromBody] BookingPiiAccessReq req
  )
  {
    var actor = this.Sub();
    if (actor == null)
      return this.ReturnResult(
        (Result<BookingPiiAccessRes>)new Unauthenticated("You are not authenticated").ToException()
      );
    var checkedReq = await accessValidator.ValidateAsyncResult(req, "Invalid BookingPiiAccessReq");
    if (checkedReq.IsFailure())
      await scoped.RecordRejected(actor, id, this.RequesterIp());
    var granted = await Task.FromResult(checkedReq)
      .ThenAwait(r => scoped.BookingAccess(actor, id, r.Purpose.ToPurpose(), this.RequesterIp()));
    this.Response.Headers.CacheControl = "no-store";
    if (granted.IsFailure())
      return this.ReturnResult((Result<BookingPiiAccessRes>)granted.FailureOrDefault()!);

    var access = granted.SuccessOrDefault()!;
    string? link = null;
    if (access.TicketKey != null)
    {
      // the grant is already audited: a signing problem means no link, never a 5xx
      link = await this.SafeLink(access.TicketKey, access.ExpiresAt, id);
    }
    return this.Ok(access.ToRes(link));
  }

  // Staff repair of a COMPLETED booking's ticket (replace a dangling file
  // reference, backfill the booking / ticket numbers) without the machine
  // role. Same service as Booking/ticket/{id}; first writes an audit row with
  // reason ticket_repair and refuses anything that is not Completed. The
  // booking comes back masked like every other staff view.
  [Authorize(Policy = AuthPolicies.OnlyAdmin)]
  [HttpPost("Admin/booking/{id:guid}/ticket-repair")]
  [TypeFilter(typeof(PiiInvalidRequestAuditFilter), Order = PiiInvalidRequestAuditFilter.FilterOrder, Arguments = [PiiAccessKind.TicketRepair])]
  [Consumes(MediaTypeNames.Multipart.FormData)]
  public async Task<ActionResult<BookingPrincipalRes>> RepairTicket(
    Guid id,
    IFormFile file,
    // multipart FIELDS (the admin client sends them next to the file), not query
    [FromForm] string? bookingNo = null,
    [FromForm] string? ticketNo = null,
    [FromServices] TicketNumbersReqValidator numbersValidator = null!
  )
  {
    var actor = this.Sub();
    if (actor == null)
      return this.ReturnResult(
        (Result<BookingPrincipalRes>)new Unauthenticated("You are not authenticated").ToException()
      );

    // the multipart field is authoritative; a client that only knows the query
    // string (the older shape) is still honoured when the field is absent
    // a field that IS present but blank is an explicit omission, not a missing key
    if (!this.Request.Form.ContainsKey("bookingNo"))
      bookingNo = this.Request.Query["bookingNo"].FirstOrDefault();
    if (!this.Request.Form.ContainsKey("ticketNo"))
      ticketNo = this.Request.Query["ticketNo"].FirstOrDefault();
    var ip = this.RequesterIp();
    var numbers = await numbersValidator.ValidateAsyncResult(
      new TicketNumbersReq(bookingNo, ticketNo),
      "Invalid ticket numbers"
    );
    if (numbers.IsFailure())
    {
      // a malformed reference is refused before anything is read or changed, and is on record
      await scoped.RecordRejected(actor, id, ip, PiiAccessKind.TicketRepair);
      return this.ReturnResult((Result<BookingPrincipalRes>)numbers.FailureOrDefault()!);
    }
    using var stream = new MemoryStream();
    try
    {
      await file.CopyToAsync(stream);
    }
    catch (Exception)
    {
      // the upload could not be read: nothing was changed, and the attempt is on record
      await scoped.RecordTicketRepairRefused(actor, id, false, ip);
      return this.ReturnResult(
        (Result<BookingPrincipalRes>)new global::System.IO.IOException("The uploaded file could not be read")
      );
    }
    // the audit row is appended INSIDE the repair transaction (after the booking
    // update), so "Success" exists only for a repair that committed
    var repaired = await bookings.AttachTicket(
      id,
      bookingNo,
      ticketNo,
      stream,
      b => scoped.RecordTicketRepaired(actor, b, ip)
    );
    if (repaired.IsFailure())
    {
      // a refusal or failure is its own, separate row
      var why = repaired.FailureOrDefault();
      var refusal = await scoped.RecordTicketRepairRefused(
        actor,
        id,
        why is Domain.Exceptions.InvalidBookingOperationException or Domain.Exceptions.NotFoundException,
        ip
      );
      if (refusal.IsFailure())
        logger.LogError("Could not audit a refused ticket repair for booking {Booking}", id);
    }
    var x = await Task.FromResult(repaired)
      .Then(b => b?.ToRes(), Errors.MapAll)
      .ThenAwait(b => App.Utility.Utils.ToNullableTaskResultOr(b, r => enrich.Enrich(r)));
    return this.ReturnNullableResult(
      x,
      new EntityNotFound("Booking not found", typeof(Booking), id.ToString())
    );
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
    // the list names staff and subjects: never cached by a proxy or the browser
    this.Response.Headers.CacheControl = "no-store";
    return this.ReturnResult(x);
  }

  // Success means "the authorisation committed": a link that cannot be signed
  // (failed Result or a throw) degrades to null and is logged by id, nothing more.
  private async Task<string?> SafeLink(string key, DateTime expiresAt, Guid booking)
  {
    try
    {
      var link = await links.Short(key, expiresAt);
      if (link.IsSuccess())
        return link.SuccessOrDefault();
    }
    catch (Exception e)
    {
      logger.LogWarning("Ticket link signing threw for booking {Booking} ({Type})", booking, e.GetType().Name);
      return null;
    }
    logger.LogWarning("No ticket link signed for booking {Booking}", booking);
    return null;
  }

  // a ticket that cannot be resolved degrades to no link, never a failed reveal;
  // each link lives no longer than the reveal
  private async Task<IReadOnlyDictionary<Guid, string?>> TicketLinks(PiiReveal bundle)
  {
    var withTicket = bundle.Bookings.Where(b => b.TicketKey != null).ToArray();
    var resolved = await Task.WhenAll(
      withTicket.Select(async b =>
      {
        return (b.BookingId, Link: await this.SafeLink(b.TicketKey!, bundle.ExpiresAt, b.BookingId));
      })
    );
    return resolved.ToDictionary(x => x.BookingId, x => x.Link);
  }

  // The normalised connection address. ForwardedHeaders middleware (configured with
  // explicit Pii:KnownProxies / Pii:KnownNetworks) has already replaced it with the
  // client address when - and only when - the direct peer is one of our proxies;
  // a caller can never choose the stored value with a header of their own.
  private string? RequesterIp()
  {
    var ip = this.HttpContext.Connection.RemoteIpAddress;
    if (ip is { IsIPv4MappedToIPv6: true })
      ip = ip.MapToIPv4();
    return ip?.ToString();
  }
}
