using System.Net.Mime;
using App.Error.V1;
using App.Modules.Common;
using App.Modules.Payments;
using App.Modules.Pii;
using App.Modules.Timings.API.V1;
using App.StartUp.Options;
using App.StartUp.Registry;
using App.StartUp.Services.Auth;
using App.Utility;
using Asp.Versioning;
using CSharp_Result;
using Domain;
using Domain.Booking;
using Domain.Card;
using Domain.Cost;
using Domain.Discount;
using Domain.Schedule;
using Domain.Timings;
using Domain.User;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.Options;
using Utils = App.Utility.Utils;

namespace App.Modules.Bookings.API.V1;

[ApiVersion(1.0)]
[ApiController]
[Consumes(MediaTypeNames.Application.Json)]
[Route("api/v{version:apiVersion}/[controller]")]
public partial class BookingController(
  IBookingService service,
  ICostCalculator costCalculator,
  CreateBookingReqValidator createBookingReqValidator,
  BookingSearchQueryValidator bookingSearchQueryValidator,
  ReserveBookingQueryValidator reserveBookingQueryValidator,
  BookingCountQueryValidator countQueryValidator,
  SetPrioritySettingsReqValidator setPrioritySettingsReqValidator,
  PriorityEligibilityQueryValidator priorityEligibilityQueryValidator,
  IPrioritySettingsRepository prioritySettingsRepo,
  IPriorityAccessRepository priorityAccessRepo,
  IBookingAnalysisRepository analysisRepo,
  IKtmbCostRepository ktmbCostRepo,
  IKtmbFxRateRepository ktmbFxRateRepo,
  IUserService userService,
  IOptions<TerminatorOption> terminatorOptions,
  IOptions<RecoveryOption> recoveryOptions,
  IBookingKtmbCheckService ktmbCheckService,
  BookingKtmbCheckResultReqValidator ktmbCheckResultValidator,
  ILogger<BookingController> logger,
  IBookingImageEnricher enrich,
  IBookingPaymentEnricher paymentEnrich,
  ITimingRepository timingRepo,
  IScheduleRepository scheduleRepo,
  IOptions<PaymentOption> paymentOptions,
  IAuthHelper helper
) : AtomiControllerBase(helper)
{
  // the booking filters / sorts that read masked passenger data
  private static (string Field, bool Used)[] HiddenBookingFields(SearchBookingQuery q) =>
  [
    (nameof(q.PassportNumber), !string.IsNullOrEmpty(q.PassportNumber)),
    (nameof(q.PassengerName), !string.IsNullOrEmpty(q.PassengerName)),
    (nameof(q.SortBy), q.SortBy is "PassengerName" or "PassportNumber"),
  ];

  [Authorize, HttpGet]
  public async Task<ActionResult<IEnumerable<BookingPrincipalRes>>> Search(
    [FromQuery] SearchBookingQuery query
  )
  {
    var x = await this.GuardOrAnyAsync(
        query.UserId,
        AuthRoles.Field,
        AuthRoles.Admin,
        AuthRoles.Tin
      )
      .ThenAwait(_ => Task.FromResult(this.GuardHiddenFields(query.UserId, HiddenBookingFields(query))))
      .ThenAwait(_ =>
        bookingSearchQueryValidator.ValidateAsyncResult(query, "Invalid SearchBookingQuery")
      )
      .ThenAwait(q => service.Search(q.ToDomain()))
      .Then(x => x.Select(u => u.ToRes()), Errors.MapAll)
      .ThenAwait(x => enrich.Enrich(x))
      .ThenAwait(x => paymentEnrich.Enrich(x));

    return this.ReturnResult(x);
  }

  // total matches for the same filters — lets the UI show real page numbers
  // and jump to any page
  [Authorize, HttpGet("search/count")]
  public async Task<ActionResult<SearchCountRes>> SearchCount([FromQuery] SearchBookingQuery query)
  {
    var x = await this.GuardOrAnyAsync(
        query.UserId,
        AuthRoles.Field,
        AuthRoles.Admin,
        AuthRoles.Tin
      )
      .ThenAwait(_ => Task.FromResult(this.GuardHiddenFields(query.UserId, HiddenBookingFields(query))))
      .ThenAwait(_ =>
        bookingSearchQueryValidator.ValidateAsyncResult(query, "Invalid SearchBookingQuery")
      )
      .ThenAwait(q => service.SearchCount(q.ToDomain()))
      .Then(total => new SearchCountRes(total), Errors.MapNone);

    return this.ReturnResult(x);
  }

  // where this booking sits in its timeslot's purchase queue (1 = next to be
  // bought); users may only see their own bookings
  [Authorize, HttpGet("{id:guid}/queue")]
  public async Task<ActionResult<BookingQueuePositionRes>> QueuePosition(Guid id, string? userId)
  {
    var x = await this.GuardOrAnyAsync(userId, AuthRoles.Field, AuthRoles.Admin, AuthRoles.Tin)
      .ThenAwait(_ => service.QueuePosition(userId, id))
      .Then(p => p?.ToRes(), Errors.MapAll);
    return this.ReturnNullableResult(
      x,
      new EntityNotFound("Booking not found", typeof(Booking), id.ToString())
    );
  }

  // booking outcomes grouped by travel day-of-week, departure time, direction
  // and purchase-to-departure lead time — the success-rate dashboard source
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpGet("stats")]
  public async Task<ActionResult<IEnumerable<BookingStatRes>>> Stats(
    [FromQuery] BookingStatsQueryReq query,
    [FromServices] BookingStatsQueryReqValidator statsValidator
  )
  {
    var x = await statsValidator
      .ValidateAsyncResult(query, "Invalid BookingStatsQueryReq")
      .ThenAwait(q => service.Stats(q.ToDomain()))
      .Then(rows => rows.Select(r => r.ToRes()), Errors.MapAll);
    return this.ReturnResult(x);
  }

  // Sales/revenue analysis for the admin Analysis page: per SGT-day rows of
  // completed tickets, gross revenue and KTMB cost; a range summary
  // (deposits, internal fees, synced gateway fees, per-direction split); a
  // monthly rollup (net = gross − ktmbCost − gateway fees; internal fees are
  // revenue and excluded from the cost side); and revenue-by-component over
  // the persisted purchase price breakdowns.
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpGet("analysis")]
  public async Task<ActionResult<BookingAnalysisRes>> Analysis(
    [FromQuery] BookingAnalysisQueryReq query,
    [FromServices] BookingAnalysisQueryReqValidator analysisValidator,
    [FromServices] IDiscountService? discounts = null
  )
  {
    // non-owners only see history from RangeClamp.NonOwnerFloor onward — a
    // clamp, not an error (same gate on every analysis/P&L endpoint)
    var x = await analysisValidator
      .ValidateAsyncResult(query, "Invalid BookingAnalysisQueryReq")
      .ThenAwait(q =>
        analysisRepo.Analyze(q.ToDomain().ClampHistory(this.HasRoleIgnoreCase(AuthRoles.Owner)))
      )
      .Then(a => a.ToRes(), Errors.MapAll);
    if (x.IsSuccess())
    {
      // discount names in the component rows: only those of discounts not aimed at users
      x = x.SuccessOrDefault()!.WithPublicDiscountNames(await PublicDiscountNames(discounts)).ToResult();
    }
    return this.ReturnResult(x);
  }

  // The travel-date demand view for the admin Analysis page: how many
  // tickets are secured FOR each travel date (b.Date, not CompletedAt), per
  // direction, collapsed into quarter-day (6-hour) departure buckets — only
  // buckets with completed tickets are returned, ordered by date, direction,
  // bucket. After/Before are inclusive travel dates; null = unbounded.
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpGet("analysis/travel")]
  public async Task<ActionResult<IEnumerable<BookingTravelAnalysisRowRes>>> TravelAnalysis(
    [FromQuery] BookingTravelAnalysisQueryReq query,
    [FromServices] BookingTravelAnalysisQueryReqValidator travelValidator
  )
  {
    var x = await travelValidator
      .ValidateAsyncResult(query, "Invalid BookingTravelAnalysisQueryReq")
      .ThenAwait(q =>
        analysisRepo.TravelAnalysis(
          q.ToDomain().ClampHistory(this.HasRoleIgnoreCase(AuthRoles.Owner))
        )
      )
      .Then(rows => rows.Select(r => r.ToRes()), Errors.MapAll);
    return this.ReturnResult(x);
  }

  // The travel-day profit view for the admin Analysis page: revenue vs
  // ACTUAL KTMB cost (SGD; no estimate fallback) per travel date (b.Date,
  // not CompletedAt) and quarter-day (6-hour) departure bucket, BOTH
  // directions combined — withActualCost reports cost coverage and the
  // client computes profit = revenue − cost. Only blocks with completed
  // tickets are returned, ordered by date then bucket. After/Before are
  // inclusive travel dates; null = unbounded.
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpGet("analysis/profit")]
  public async Task<ActionResult<IEnumerable<BookingProfitAnalysisRowRes>>> ProfitAnalysis(
    [FromQuery] BookingProfitAnalysisQueryReq query,
    [FromServices] BookingProfitAnalysisQueryReqValidator profitValidator
  )
  {
    var x = await profitValidator
      .ValidateAsyncResult(query, "Invalid BookingProfitAnalysisQueryReq")
      .ThenAwait(q =>
        analysisRepo.ProfitAnalysis(
          q.ToDomain().ClampHistory(this.HasRoleIgnoreCase(AuthRoles.Owner))
        )
      )
      .Then(rows => rows.Select(r => r.ToRes()), Errors.MapAll);
    return this.ReturnResult(x);
  }

  // Monthly P&L for the admin Analysis page. Every source is bucketed on its
  // SGT calendar month; empty months are omitted and the client derives nets.
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpGet("analysis/pnl")]
  public async Task<ActionResult<IEnumerable<BookingPnlAnalysisRowRes>>> PnlAnalysis(
    [FromQuery] BookingPnlAnalysisQueryReq query,
    [FromServices] BookingPnlAnalysisQueryReqValidator pnlValidator
  )
  {
    var x = await pnlValidator
      .ValidateAsyncResult(query, "Invalid BookingPnlAnalysisQueryReq")
      .ThenAwait(q =>
        analysisRepo.PnlAnalysis(q.ToDomain().ClampHistory(this.HasRoleIgnoreCase(AuthRoles.Owner)))
      )
      .Then(rows => rows.Select(r => r.ToRes()), Errors.MapAll);
    return this.ReturnResult(x);
  }

  // Terminal-event P&L for the admin P&L page: profit is recognized when
  // money reaches a terminal state — a completed booking, a terminated
  // booking or a completed withdrawal. Each month reports its deposits and
  // payment gateway fees so every deposited dollar carries its gateway-fee
  // share to its terminal event via the month's blended rate (gwRate,
  // server-computed at 6dp); the client owns all profit formulas. Sources
  // bucket on their SGT calendar month (payment CreatedAt,
  // booking/withdrawal CompletedAt, gateway-fee TransactedAt); empty months
  // are omitted, rows sort month-ascending.
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpGet("pnl/terminal")]
  public async Task<ActionResult<IEnumerable<BookingPnlTerminalRowRes>>> PnlTerminal(
    [FromQuery] BookingPnlTerminalQueryReq query,
    [FromServices] BookingPnlTerminalQueryReqValidator pnlTerminalValidator
  )
  {
    var x = await pnlTerminalValidator
      .ValidateAsyncResult(query, "Invalid BookingPnlTerminalQueryReq")
      .ThenAwait(q =>
        analysisRepo.PnlTerminal(q.ToDomain().ClampHistory(this.HasRoleIgnoreCase(AuthRoles.Owner)))
      )
      .Then(rows => rows.Select(r => r.ToRes()), Errors.MapAll);
    return this.ReturnResult(x);
  }

  // The boost ledger: who prioritized which booking, when, for what fee (or
  // free). BoostedAt falls back to the booking's CreatedAt for boosts that
  // predate the PrioritizedAt stamp; GrantedBy identifies admin-granted
  // boosts from this release onward (null before, and for self-boosts).
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpGet("analysis/boosts")]
  public async Task<ActionResult<BookingBoostPageRes>> Boosts(
    [FromQuery] BookingBoostQueryReq query,
    [FromServices] BookingBoostQueryReqValidator boostValidator
  )
  {
    var x = await boostValidator
      .ValidateAsyncResult(query, "Invalid BookingBoostQueryReq")
      .ThenAwait(q =>
        analysisRepo.Boosts(q.ToDomain().ClampHistory(this.HasRoleIgnoreCase(AuthRoles.Owner)))
      )
      .Then(p => p.ToRes(), Errors.MapAll);
    return this.ReturnResult(x);
  }

  // the KTMB ticket cost in effect right now per direction + queued future
  // changes (analysis costing source; 0 = never configured)
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpGet("ktmb-cost/current")]
  public async Task<ActionResult<KtmbCostRes>> GetKtmbCost()
  {
    var x = await ktmbCostRepo
      .List()
      .Then(changes => KtmbCostSchedule.View(changes, DateTime.UtcNow).ToRes(), Errors.MapNone);
    return this.ReturnResult(x);
  }

  // every KTMB cost change ever entered, newest effective first — so the
  // owner can see which fare applied to which month (backdated rows included)
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpGet("ktmb-cost/history")]
  public async Task<ActionResult<IEnumerable<KtmbCostChangeRes>>> GetKtmbCostHistory()
  {
    var x = await ktmbCostRepo
      .List()
      .Then(changes => KtmbCostSchedule.History(changes).Select(c => c.ToRes()), Errors.MapNone);
    return this.ReturnResult(x);
  }

  // queue a per-direction KTMB cost change (immediate when EffectiveAt is
  // omitted) — insert-only, effective-dated like the withdrawal Fee queue
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("ktmb-cost")]
  public async Task<ActionResult<KtmbCostChangeRes>> SetKtmbCost(
    [FromBody] SetKtmbCostReq req,
    [FromServices] SetKtmbCostReqValidator ktmbCostValidator
  )
  {
    var x = await ktmbCostValidator
      .ValidateAsyncResult(req, "Invalid SetKtmbCostReq")
      .ThenAwait(r =>
        ktmbCostRepo.Add(r.Direction.DirectionToDomain(), r.Cost, r.EffectiveAt)
      )
      .Then(c => c.ToRes(), Errors.MapNone);
    return this.ReturnResult(x);
  }

  // the MYR -> SGD rate row in effect right now (null before any row) + the
  // entered rows most recent first — the actual-KTMB-cost conversion source
  // for the analysis
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpGet("ktmb-fx")]
  public async Task<ActionResult<KtmbFxRateRes>> GetKtmbFxRate()
  {
    var x = await ktmbFxRateRepo
      .List()
      .Then(
        changes => KtmbFxRateSchedule.View(changes, DateTime.UtcNow).ToRes(),
        Errors.MapNone
      );
    return this.ReturnResult(x);
  }

  // queue an MYR -> SGD rate change (immediate when EffectiveAt is omitted)
  // — insert-only, effective-dated like the KTMB cost queue
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("ktmb-fx")]
  public async Task<ActionResult<KtmbFxRateRowRes>> SetKtmbFxRate(
    [FromBody] SetKtmbFxRateReq req,
    [FromServices] SetKtmbFxRateReqValidator ktmbFxRateValidator
  )
  {
    var x = await ktmbFxRateValidator
      .ValidateAsyncResult(req, "Invalid SetKtmbFxRateReq")
      .ThenAwait(r => ktmbFxRateRepo.Add(r.Rate, r.EffectiveAt))
      .Then(c => c.ToRes(), Errors.MapNone);
    return this.ReturnResult(x);
  }

  [Authorize(Policy = AuthPolicies.OnlyAdmin)]
  [HttpGet("refund")]
  public async Task<ActionResult<IEnumerable<BookingPrincipalRes>>> ListRefunds()
  {
    var x = await service
      .ListRefunds(DateTime.UtcNow.Add(TimeSpan.FromMinutes(terminatorOptions.Value.MinBuffer)))
      .Then(x => x.Select(u => u.ToRes()), Errors.MapAll)
      .ThenAwait(enrich.Enrich);
    return this.ReturnResult(x);
  }

  // caller class: the helium refunder (machine). Same behaviour as ListRefunds.
  [Authorize(Policy = AuthPolicies.OnlyTin), HttpGet("machine/refund")]
  public Task<ActionResult<IEnumerable<BookingPrincipalRes>>> MachineListRefunds()
  {
    return this.ListRefunds();
  }

  // card bookings: attemptId (query) is required and must be the booking's current attempt, else 409 stale_attempt
  [Authorize(Policy = AuthPolicies.OnlyTin)]
  [HttpPost("recovering/{id:guid}")]
  public async Task<ActionResult<BookingPrincipalRes>> Recovering(Guid id, [FromQuery] Guid? attemptId = null)
  {
    var x = await service.Recovering(id, attemptId, true).Then(x => x?.ToRes(), Errors.MapAll);
    return this.ReturnNullableResult(
      x,
      new EntityNotFound("Booking not found", typeof(Booking), id.ToString())
    );
  }

  // Recycle a 'Recovering' booking back to 'Pending' for another purchase
  // attempt, incrementing its RecoveryRetries counter. Status-only, no money
  // moves. Refused with 409 recovery_retries_exhausted once the booking's
  // recovery budget is spent (Recovery:MaxRetries recycles,
  // Recovery:MaxWindowMinutes since its first duplicate-passport rejection, or
  // departure within Recovery:MinDepartureLeadMinutes) — the recoverer then
  // ends it via duplicate/.
  [Authorize(Policy = AuthPolicies.OnlyTin)]
  [HttpPost("recover-revert/{id:guid}")]
  public async Task<ActionResult<BookingPrincipalRes>> RecoverRevert(Guid id, [FromQuery] Guid? attemptId = null)
  {
    var x = await service
      .RecoverRevert(id, recoveryOptions.Value.ToPolicy(), attemptId, true)
      .Then(x => x?.ToRes(), Errors.MapAll);
    return this.ReturnNullableResult(
      x,
      new EntityNotFound("Booking not found", typeof(Booking), id.ToString())
    );
  }

  // End recycled bookings (back in 'Pending' after a recover-revert) whose
  // recovery window or departure lead ran out as Duplicate (full refund), so
  // none waits in Pending for the post-departure refund. tin's recoverer calls
  // this on every drain tick; idempotent, returns the bookings it ended.
  [Authorize(Policy = AuthPolicies.OnlyTin)]
  [HttpPost("recovery-expire")]
  public async Task<ActionResult<IEnumerable<BookingPrincipalRes>>> ExpireRecovery([FromQuery] string? exclude = null,
    [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] RecoveryExpireReq? request = null)
  {
    var hasBody = this.HttpContext.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody
      ?? (this.Request.ContentLength > 0 || this.Request.Headers.ContainsKey("Transfer-Encoding"));
    if (hasBody && (request == null || this.Request.Query.ContainsKey("exclude")))
      return this.BadRequest(new { reason = "invalid_exclude", message = "Send a JSON object or a legacy query, never null or both forms" });
    HashSet<Guid>? excluded = null;
    if (request?.Exclude != null)
    {
      if (this.Request.Query.ContainsKey("exclude") || request.Exclude.Count > 500)
        return this.BadRequest(new { reason = "invalid_exclude", message = "Send one JSON exclude array of at most 500 booking GUIDs" });
      excluded = [.. request.Exclude];
    }
    else if (this.Request.Query.ContainsKey("exclude"))
    {
      // Legacy query form stays below Kestrel's default 8 KB request-line cap.
      const int maxExcluded = 150;
      const string invalid = "The legacy exclude query accepts at most 150 comma-separated booking GUIDs; use a JSON body for more";
      if (this.Request.Query["exclude"].Count != 1 || string.IsNullOrEmpty(exclude)
        || exclude.Length > maxExcluded * 37)
        return this.BadRequest(new { reason = "invalid_exclude", message = invalid });
      var ids = exclude.Split(',');
      if (ids.Length > maxExcluded)
        return this.BadRequest(new { reason = "invalid_exclude", message = invalid });
      excluded = [];
      foreach (var value in ids)
      {
        if (!Guid.TryParseExact(value, "D", out var id))
          return this.BadRequest(new { reason = "invalid_exclude", message = invalid });
        excluded.Add(id);
      }
    }
    var x = await service
      .ExpireRecovery(recoveryOptions.Value.ToPolicy(), excluded)
      .Then(x => x.Select(b => b.ToRes()), Errors.MapAll);
    return this.ReturnResult(x);
  }

  // Admin "does OUR KTMB account hold a ticket for this booking?" — queues a
  // read-only scan for tin's recoverer (or returns the check already in
  // flight). Never changes the booking: no status, money or ticket write.
  [Authorize(Policy = AuthPolicies.OnlyAdmin)]
  [HttpPost("{id:guid}/ktmb-check")]
  public async Task<ActionResult<BookingKtmbCheckRes>> RequestKtmbCheck(Guid id)
  {
    var x = await ktmbCheckService.Request(id, this.Sub()).Then(x => x?.ToRes(), Errors.MapAll);
    return this.ReturnNullableResult(
      x,
      new EntityNotFound("Booking not found", typeof(Booking), id.ToString())
    );
  }

  // the latest KTMB check for the booking (argon polls this); 404 = never checked
  [Authorize(Policy = AuthPolicies.OnlyAdmin)]
  [HttpGet("{id:guid}/ktmb-check")]
  public async Task<ActionResult<BookingKtmbCheckRes>> GetKtmbCheck(Guid id)
  {
    var x = await ktmbCheckService.Latest(id).Then(x => x?.ToRes(), Errors.MapAll);
    return this.ReturnNullableResult(
      x,
      new EntityNotFound("KTMB check not found", typeof(BookingKtmbCheck), id.ToString())
    );
  }

  // tin's answer to a queued KTMB check; the first answer wins
  [Authorize(Policy = AuthPolicies.OnlyTin)]
  [HttpPost("ktmb-check/{checkId:guid}/result")]
  public async Task<ActionResult<BookingKtmbCheckRes>> RecordKtmbCheck(
    Guid checkId,
    [FromBody] BookingKtmbCheckResultReq req
  )
  {
    var x = await ktmbCheckResultValidator
      .ValidateAsyncResult(req, "Invalid BookingKtmbCheckResultReq")
      .ThenAwait(r => ktmbCheckService.Record(checkId, r.ToDomain()))
      .Then(x => x?.ToMachineRes(), Errors.MapAll);
    return this.ReturnNullableResult(
      x,
      new EntityNotFound("KTMB check not found", typeof(BookingKtmbCheck), checkId.ToString())
    );
  }

  [Authorize(Policy = AuthPolicies.OnlyTin)]
  [HttpPost("duplicate/{id:guid}")]
  public async Task<ActionResult<BookingPrincipalRes>> Duplicate(Guid id, [FromQuery] Guid? attemptId = null)
  {
    var x = await service.Duplicate(id, attemptId, true).Then(x => x?.ToRes(), Errors.MapAll);
    return this.ReturnNullableResult(
      x,
      new EntityNotFound("Booking not found", typeof(Booking), id.ToString())
    );
  }

  [Authorize(Policy = AuthPolicies.OnlyTin)]
  [HttpPost("manual-intervention/{id:guid}")]
  public async Task<ActionResult<BookingPrincipalRes>> ManualIntervention(
    Guid id,
    [FromQuery] Guid? attemptId = null,
    [FromQuery] BookStatus? expectedStatus = null
  )
  {
    var x = await service.ManualIntervention(id, attemptId, true, expectedStatus).Then(x => x?.ToRes(), Errors.MapAll);
    return this.ReturnNullableResult(
      x,
      new EntityNotFound("Booking not found", typeof(Booking), id.ToString())
    );
  }

  [Authorize(Policy = AuthPolicies.OnlyTin)]
  [HttpGet("reserve/{Direction}/{Date}/{Time}")]
  public async Task<ActionResult<BookingPrincipalRes>> Reserve(
    [FromRoute] ReserveBookingQuery query,
    // bookings already offered for this seat (declined / not sent): repeat ?exclude=<id> up to 20 times
    [FromQuery] Guid[]? exclude = null,
    // slot-aware tin: also offer multi-slot / party bookings that accept this time. Without it they are invisible, so an
    // old tin can never claim one
    [FromQuery] bool slotAware = false
  )
  {
    var book = await reserveBookingQueryValidator
      .ValidateAsyncResult(query, "Invalid ReserveBookingQuery")
      .ThenAwait(q =>
        service.Reserve(q.Direction.DirectionToDomain(), q.Date.ToDate(), q.Time.ToTime(), (exclude ?? []).Take(20).ToArray(), slotAware)
      )
      .Then(x => x?.ToRes(), Errors.MapAll)
      .ThenAwait(x => Utils.ToNullableTaskResultOr(x, r => enrich.Enrich(r)));
    return this.ReturnNullableResult(
      book,
      new EntityNotFound(
        "Booking not found",
        typeof(Booking),
        $"{query.Direction}-{query.Date}-{query.Time}"
      )
    );
  }

  [Authorize, HttpGet("{id:guid}")]
  public async Task<ActionResult<BookingRes>> Get(Guid id, string? userId)
  {
    var x = await this.GuardOrAnyAsync(userId, AuthRoles.Field, AuthRoles.Admin, AuthRoles.Tin)
      .ThenAwait(_ => service.Get(userId, id))
      .Then(x => x?.ToRes(), Errors.MapAll)
      .ThenAwait(x => Utils.ToNullableTaskResultOr(x, r => enrich.Enrich(r)))
      .ThenAwait(x => Utils.ToNullableTaskResultOr(x, r => paymentEnrich.Enrich(r)))
      .ThenAwait(x => Utils.ToNullableTaskResultOr(x, this.WithPartyMembers));
    return this.ReturnNullableResult(
      x,
      new EntityNotFound("Booking not found", typeof(Booking), id.ToString())
    );
  }

  // ktmbAmount/ktmbCurrency (optional, both or neither): what tin actually
  // paid KTMB for the ticket — stored on the completion so the analysis can
  // cost the booking at the real price instead of the admin estimate. They
  // are multipart form fields next to the ticket file (that is how tin sends
  // them): [ApiController] would otherwise infer [FromQuery] for these simple
  // types and silently bind both to null, dropping the amount on every
  // completion
  [Authorize(Policy = AuthPolicies.OnlyAdmin)]
  [HttpPost("complete/{id:guid}")]
  [Consumes(MediaTypeNames.Multipart.FormData)]
  public Task<ActionResult<BookingPrincipalRes>> Complete(
    Guid id,
    string bookingNo,
    string ticketNo,
    IFormFile file,
    [FromServices] CompleteKtmbCostReqValidator ktmbCostValidator,
    [FromForm] decimal? ktmbAmount,
    [FromForm] string? ktmbCurrency,
    [FromForm] Guid? attemptId = null,
    [FromForm] TimeOnly? time = null
  ) =>
    this.CompleteCore(id, bookingNo, ticketNo, file, ktmbCostValidator, ktmbAmount, ktmbCurrency, attemptId, false, time, null);

  private async Task<ActionResult<BookingPrincipalRes>> CompleteCore(
    Guid id,
    string bookingNo,
    string ticketNo,
    IFormFile file,
    CompleteKtmbCostReqValidator ktmbCostValidator,
    decimal? ktmbAmount,
    string? ktmbCurrency,
    Guid? attemptId,
    bool attemptRequired,
    TimeOnly? time = null,
    Guid? payToken = null
  )
  {
    using var stream = new MemoryStream();
    await file.CopyToAsync(stream);
    logger.LogInformation("Stream Size: {StreamSize}", stream.Length);
    var x = await ktmbCostValidator
      .ValidateAsyncResult(
        new CompleteKtmbCostReq(ktmbAmount, ktmbCurrency),
        "Invalid CompleteKtmbCostReq"
      )
      .ThenAwait(k => service.CompleteForAttempt(id, bookingNo, ticketNo, stream, k.ToDomain(), attemptId,
        attemptRequired, time, payToken))
      .Then(x => x?.ToRes(), Errors.MapAll)
      .ThenAwait(x => Utils.ToNullableTaskResultOr(x, r => enrich.Enrich(r)));
    return this.ReturnNullableResult(
      x,
      new EntityNotFound("Booking not found", typeof(Booking), id.ToString())
    );
  }

  // caller class: the tin worker (machine). The same behaviour as Complete; admins use the original route.
  [Authorize(Policy = AuthPolicies.OnlyTin), HttpPost("machine/complete/{id:guid}"), Consumes(MediaTypeNames.Multipart.FormData)]
  public Task<ActionResult<BookingPrincipalRes>> MachineComplete(Guid id, string bookingNo, string ticketNo, IFormFile file, [FromServices] CompleteKtmbCostReqValidator ktmbCostValidator, [FromForm] decimal? ktmbAmount, [FromForm] string? ktmbCurrency, [FromForm] Guid? attemptId = null, [FromForm] TimeOnly? time = null, [FromForm] Guid? payToken = null)
  {
    // the robot route must say which buy attempt the ticket belongs to (card bookings): CARD-V1 section 2.5
    return this.CompleteCore(id, bookingNo, ticketNo, file, ktmbCostValidator, ktmbAmount, ktmbCurrency, attemptId, true, time, payToken);
  }

  // The tin backfill worklist: bookings of the queried status (default
  // Completed; Terminated for terminated-then-refunded history) that
  // captured a KTMB reservation (BookingNo + TicketNo present) but have no
  // actual paid amount recorded yet, oldest CompletedAt first
  [Authorize(Policy = AuthPolicies.OnlyTin), HttpGet("ktmb-cost/missing")]
  public async Task<ActionResult<IEnumerable<KtmbCostMissingRes>>> MissingKtmbCost(
    [FromQuery] KtmbCostMissingQuery query,
    [FromServices] KtmbCostMissingQueryValidator missingValidator
  )
  {
    var x = await missingValidator
      .ValidateAsyncResult(query, "Invalid KtmbCostMissingQuery")
      .ThenAwait(q =>
        service.ListMissingKtmbActualCost(
          (BookStatus)(q.Status ?? (int)BookStatus.Completed),
          q.Limit ?? 100,
          q.Skip ?? 0
        )
      )
      .Then(rows => rows.Select(m => m.ToRes()), Errors.MapAll);
    return this.ReturnResult(x);
  }

  // The tin refund-backfill worklist: Terminated bookings with a recorded
  // actual KTMB cost but no captured KTMB termination refund yet, oldest
  // CompletedAt first (same row shape as ktmb-cost/missing)
  [Authorize(Policy = AuthPolicies.OnlyTin), HttpGet("ktmb-refund/missing")]
  public async Task<ActionResult<IEnumerable<KtmbCostMissingRes>>> MissingKtmbRefund(
    [FromQuery] KtmbRefundMissingQuery query,
    [FromServices] KtmbRefundMissingQueryValidator refundMissingValidator
  )
  {
    var x = await refundMissingValidator
      .ValidateAsyncResult(query, "Invalid KtmbRefundMissingQuery")
      .ThenAwait(q => service.ListMissingKtmbRefund(q.Limit ?? 100, q.Skip ?? 0))
      .Then(rows => rows.Select(m => m.ToRes()), Errors.MapAll);
    return this.ReturnResult(x);
  }

  // Record the actual KTMB-paid cost of an already-Completed booking after
  // the fact (the tin backfill). Idempotent: once recorded, the stored
  // values are returned as-is and never overwritten.
  [Authorize(Policy = AuthPolicies.OnlyTin), HttpPost("{id:guid}/ktmb-cost")]
  public async Task<ActionResult<BookingKtmbCostRes>> RecordKtmbCost(
    Guid id,
    [FromBody] SetBookingKtmbCostReq req,
    [FromServices] SetBookingKtmbCostReqValidator ktmbActualValidator
  )
  {
    var x = await ktmbActualValidator
      .ValidateAsyncResult(req, "Invalid SetBookingKtmbCostReq")
      .ThenAwait(r => service.RecordKtmbActualCost(id, r.ToDomain()))
      .Then(c => c?.ToRes(id), Errors.MapAll);
    return this.ReturnNullableResult(
      x,
      new EntityNotFound("Booking not found", typeof(Booking), id.ToString())
    );
  }

  // Capture the actual KTMB termination refund of a booking (tin's
  // terminator sends KTMB's GetRefundPolicy amount; the backfill records it
  // for historical terminations). Upsert: a repeat call overwrites.
  [Authorize(Policy = AuthPolicies.OnlyTin), HttpPost("{id:guid}/ktmb-refund")]
  public async Task<ActionResult<BookingKtmbRefundRes>> RecordKtmbRefund(
    Guid id,
    [FromBody] SetBookingKtmbRefundReq req,
    [FromServices] SetBookingKtmbRefundReqValidator ktmbRefundValidator
  )
  {
    var x = await ktmbRefundValidator
      .ValidateAsyncResult(req, "Invalid SetBookingKtmbRefundReq")
      .ThenAwait(r => service.RecordKtmbRefund(id, r.ToDomain()))
      .Then(r => r?.ToRes(id), Errors.MapAll);
    return this.ReturnNullableResult(
      x,
      new EntityNotFound("Booking not found", typeof(Booking), id.ToString())
    );
  }

  // tin's terminator reports that KTMB CONFIRMED the cancellation of a Terminated booking's ticket. This - and only
  // this, never the refund-policy quote above - makes a card booking's refund payable. Idempotent: tin persists the
  // report and repeats it until it gets a 2xx, and never re-cancels to do so. 404 unknown booking, 409 not Terminated.
  [Authorize(Policy = AuthPolicies.OnlyTin), HttpPost("{id:guid}/ktmb-cancellation-confirmed")]
  public async Task<ActionResult<KtmbCancellationConfirmedRes>> ConfirmKtmbCancellation(
    Guid id,
    [FromBody] KtmbCancellationConfirmedReq req,
    [FromServices] KtmbCancellationConfirmedReqValidator confirmValidator
  )
  {
    var x = await confirmValidator
      .ValidateAsyncResult(req, "Invalid KtmbCancellationConfirmedReq")
      .ThenAwait(r => service.ConfirmKtmbCancellation(id, r.AttemptId))
      .Then(c => c == null ? null : new KtmbCancellationConfirmedRes(id, c.RefundStatus), Errors.MapAll);
    return this.ReturnNullableResult(
      x,
      new EntityNotFound("Booking not found", typeof(Booking), id.ToString())
    );
  }

  // Complete a RequireManualIntervention booking with an admin-supplied ticket
  // but WITHOUT collecting the money — the held BookingReserve is left untouched
  // for manual settlement later.
  [Authorize(Policy = AuthPolicies.OnlyAdmin)]
  [HttpPost("complete-no-collect/{id:guid}")]
  [Consumes(MediaTypeNames.Multipart.FormData)]
  public async Task<ActionResult<BookingPrincipalRes>> CompleteNoCollect(
    Guid id,
    string bookingNo,
    string ticketNo,
    IFormFile file
  )
  {
    using var stream = new MemoryStream();
    await file.CopyToAsync(stream);
    logger.LogInformation("Stream Size: {StreamSize}", stream.Length);
    var x = await service
      .CompleteNoCollect(id, bookingNo, ticketNo, stream)
      .Then(x => x?.ToRes(), Errors.MapAll)
      .ThenAwait(x => Utils.ToNullableTaskResultOr(x, r => enrich.Enrich(r)));
    return this.ReturnNullableResult(
      x,
      new EntityNotFound("Booking not found", typeof(Booking), id.ToString())
    );
  }

  // Repair the ticket artefacts of an already-Completed booking: replace the
  // ticket file reference (dangling-ref repair) and backfill missing booking/
  // ticket numbers. No money moves and no status change; conflicting non-null
  // identifiers are rejected.
  [Authorize(Policy = AuthPolicies.OnlyTin)]
  [HttpPost("ticket/{id:guid}")]
  [Consumes(MediaTypeNames.Multipart.FormData)]
  public async Task<ActionResult<BookingPrincipalRes>> AttachTicket(
    Guid id,
    IFormFile file,
    string? bookingNo = null,
    string? ticketNo = null
  )
  {
    // tin's machine route: no shape check here, a paid ticket must always be recorded
    using var stream = new MemoryStream();
    await file.CopyToAsync(stream);
    logger.LogInformation("Stream Size: {StreamSize}", stream.Length);
    var x = await service
      .AttachTicket(id, bookingNo, ticketNo, stream)
      .Then(x => x?.ToRes(), Errors.MapAll)
      .ThenAwait(x => Utils.ToNullableTaskResultOr(x, r => enrich.Enrich(r)));
    return this.ReturnNullableResult(
      x,
      new EntityNotFound("Booking not found", typeof(Booking), id.ToString())
    );
  }

  // Cheap single-booking probe of the ticket reference: hasRef = the booking
  // carries a ticket key, refValid = that key resolves to a real object in
  // block storage. Surfaces dangling references without serving the object.
  [Authorize(Policy = AuthPolicies.OnlyAdmin)]
  [HttpGet("ticket-health/{id:guid}")]
  public async Task<ActionResult<BookingTicketHealthRes>> TicketHealth(Guid id)
  {
    var x = await service.TicketHealth(id).Then(h => h?.ToRes(), Errors.MapAll);
    return this.ReturnNullableResult(
      x,
      new EntityNotFound("Booking not found", typeof(Booking), id.ToString())
    );
  }

  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpGet("counts")]
  public async Task<ActionResult<IEnumerable<BookingCountRes>>> CountStatus()
  {
    var x = await service.Count().Then(x => x.Select(c => c.ToRes()), Errors.MapAll);
    return this.ReturnResult(x);
  }

  // caller class: the tin worker (machine). The same behaviour as CountStatus; admins use the original route.
  [Authorize(Policy = AuthPolicies.OnlyTin), HttpGet("machine/counts")]
  public Task<ActionResult<IEnumerable<BookingCountRes>>> MachineCountStatus()
  {
    return this.CountStatus();
  }

  // what this zinc build supports, for tin's slot-aware mode switch: tin turns it on only while BOTH are true
  [Authorize(Policy = AuthPolicies.OnlyTin), HttpGet("machine/capabilities")]
  public ActionResult<BookingCapabilitiesRes> MachineCapabilities() => new BookingCapabilitiesRes(true, true);

  [Authorize, HttpGet("counts/{Direction}/{Date}")]
  public async Task<ActionResult<IEnumerable<BookingCountRes>>> CountStatus(
    [FromRoute] BookingCountQuery query
  )
  {
    var x = await countQueryValidator
      .ValidateAsyncResult(query, "Invalid BookingCountQuery")
      .ThenAwait(q => service.Count(q.ToDomain()))
      .Then(x => x.Select(c => c.ToRes()), Errors.MapAll);
    return this.ReturnResult(x);
  }

  // robot-only: it can authorise a customer's saved card, so a human admin token must not reach it
  [Authorize(Policy = AuthPolicies.OnlyTin), HttpPost("buying/{id:guid}")]
  public async Task<ActionResult<BookingPrincipalRes>> Buying(Guid id, [FromQuery] TimeOnly? time = null)
  {
    var x = await service
      .Buying(id, time)
      .Then(x => x?.ToRes(), Errors.MapAll)
      .ThenAwait(x => Utils.ToNullableTaskResultOr(x, r => enrich.Enrich(r)));
    return this.ReturnNullableResult(
      x,
      new EntityNotFound("Booking not found", typeof(Booking), id.ToString())
    );
  }

  // Atomically revert a stuck Buying booking back to Pending (guarded Buying-only
  // + uncaptured in the service). Used to recycle bookings that failed for a
  // transient reason such as an insufficient KTMB wallet balance.
  // force=false (default, used by the reverter cron) additionally requires the
  // booking to have been in Buying for over 5 minutes; force=true (admin UI)
  // skips the age check and also accepts RequireManualIntervention.
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("revert/{id:guid}")]
  public Task<ActionResult<BookingPrincipalRes>> Revert(Guid id, [FromQuery] bool force = false, [FromQuery] Guid? attemptId = null) =>
    this.RevertCore(id, force, attemptId, false);

  private async Task<ActionResult<BookingPrincipalRes>> RevertCore(Guid id, bool force, Guid? attemptId, bool required)
  {
    var x = await service
      .Revert(id, force, attemptId, required)
      .Then(x => x?.ToRes(), Errors.MapAll)
      .ThenAwait(x => Utils.ToNullableTaskResultOr(x, r => enrich.Enrich(r)));
    return this.ReturnNullableResult(
      x,
      new EntityNotFound("Booking not found", typeof(Booking), id.ToString())
    );
  }

  // machine read for rebuilding a lost recovery item: the booking with its CURRENT paymentAttemptId (card) and
  // paymentAttemptUncertain (that attempt is still authorising / unknown)
  [Authorize(Policy = AuthPolicies.OnlyTin), HttpGet("machine/booking/{id:guid}")]
  public async Task<ActionResult<BookingPrincipalRes>> MachineBooking(Guid id)
  {
    var x = await service.MachineGet(id).Then(x => x?.ToRes(), Errors.MapAll);
    return this.ReturnNullableResult(
      x,
      new EntityNotFound("Booking not found", typeof(Booking), id.ToString())
    );
  }

  // caller class: the tin worker (machine). The same behaviour as Revert; admins use the original route.
  [Authorize(Policy = AuthPolicies.OnlyTin), HttpPost("machine/revert/{id:guid}")]
  public Task<ActionResult<BookingPrincipalRes>> MachineRevert(Guid id, [FromQuery] bool force = false, [FromQuery] Guid? attemptId = null)
  {
    // card bookings: attemptId is required and must be the current attempt, else 409 stale_attempt
    return this.RevertCore(id, force, attemptId, true);
  }

  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("refund/{id:guid}")]
  public async Task<ActionResult<BookingPrincipalRes>> Refund(Guid id, [FromQuery] bool acceptLoss = false)
  {
    var x = await service
      .Refund(id, acceptLoss)
      .Then(x => x?.ToRes(), Errors.MapAll)
      .ThenAwait(x => Utils.ToNullableTaskResultOr(x, r => enrich.Enrich(r)));
    return this.ReturnNullableResult(
      x,
      new EntityNotFound("Booking not found", typeof(Booking), id.ToString())
    );
  }

  // caller class: the helium refunder (machine). Same behaviour as Refund.
  [Authorize(Policy = AuthPolicies.OnlyTin), HttpPost("machine/refund/{id:guid}")]
  public async Task<ActionResult<BookingPrincipalRes>> MachineRefund(Guid id, [FromQuery] Guid? attemptId = null)
  {
    var x = await service.Refund(id, false, attemptId, true)
      .Then(x => x?.ToRes(), Errors.MapAll)
      .ThenAwait(x => Utils.ToNullableTaskResultOr(x, r => enrich.Enrich(r)));
    return this.ReturnNullableResult(x,
      new EntityNotFound("Booking not found", typeof(Booking), id.ToString()));
  }

  // names of the discounts that may be shown to anyone: existing and not aimed at users
  internal static async Task<IReadOnlySet<string>> PublicDiscountNames(IDiscountService? discounts)
  {
    var names = new HashSet<string>();
    if (discounts == null)
      return names;
    var all = await discounts.Search(new DiscountSearch());
    if (all.IsSuccess())
      foreach (var d in all.SuccessOrDefault()!.Where(d => !DiscountPrivacy.IsUserTargeted(d.Target)))
        names.Add(d.Record.Name);
    return names;
  }

  [Authorize, HttpPost("{userId}/quote-lines")]
  public async Task<ActionResult<BookingLinesQuote>> QuoteLines(
    string userId, [FromBody] BookingLinesReq req,
    [FromServices] IBookingSubmitService submit,
    [FromServices] IOptions<BookingOption> bookingOptions,
    [FromServices] IDiscountService? discounts = null,
    [FromServices] IMultiSlotGate? slotGate = null)
  {
    var payNow = req.IsPayNow;
    var result = await this.GuardOrAllAsync(userId, AuthRoles.Field, AuthRoles.Admin)
      .ThenAwait(_ => Task.FromResult(payNow
        ? App.Modules.PayNow.API.V1.PayNowOrderController.PayNowGate(paymentOptions.Value, bookingOptions.Value, req.Lines?.Count ?? 0)
        : this.MultiTripGate(bookingOptions.Value)))
      .ThenAwait(_ => Task.FromResult(SubmitService.ValidateCount(req.Lines?.Count ?? 0, bookingOptions.Value.MaxLinesPerSubmit)))
      .ThenAwait(_ => new BookingLinesReqValidator().ValidateAsyncResult(req, "Invalid separate bookings"))
      // the gate reads the database passport guard, so it runs only for a request that got this far
      .ThenAwait(async valid => await submit.Quote(userId, valid.Lines.Select(l => l.ToDomain()).ToArray(),
        this.Sub() == userId ? helper.FieldToScope(this.HttpContext.User, AuthRoles.Field).ToArray() : null,
        bookingOptions.Value.MaxLinesPerSubmit, payNow, payNow ? SlotAdmission.Off : await SlotAdmissionFor(slotGate)));
    // a quote made on behalf of someone else never shows that user's targeted discount names
    if (this.Sub() != userId)
    {
      var names = await PublicDiscountNames(discounts);
      result = result.IsSuccess()
        ? result.SuccessOrDefault()!.HideDiscountNames(names).ToResult()
        : result.FailureOrDefault() is BookingSubmitException bse
          ? (Result<BookingLinesQuote>)bse.HideDiscountNames(names)
          : result;
    }
    return this.ReturnResult(result);
  }

  [Authorize, HttpPost("{userId}/submit-lines")]
  public async Task<ActionResult<BookingSubmitResponse>> SubmitLines(
    string userId, [FromBody] SubmitBookingLinesReq req,
    [FromServices] IBookingSubmitService submit,
    [FromServices] IOptions<BookingOption> bookingOptions,
    [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
    [FromServices] IDiscountService? discounts = null,
    [FromServices] IMultiSlotGate? slotGate = null)
  {
    var result = await this.GuardOrAllAsync(userId, AuthRoles.Field, AuthRoles.Admin)
      .ThenAwait(_ => Task.FromResult(this.MultiTripGate(bookingOptions.Value)))
      .ThenAwait(async _ =>
      {
        var valid = await new SubmitBookingLinesReqValidator().ValidateAsyncResult(req, "Invalid separate bookings");
        if (valid.IsSuccess() || req == null)
          return valid;
        // a reused key with a changed body is the documented 409, even when the new body is also malformed
        var reused = await submit.KeyReusedWithDifferentRequest(userId, idempotencyKey ?? "", req.RequestHash());
        return reused.IsSuccess() && reused.SuccessOrDefault()
          ? new BookingSubmitException(409, "idempotency_conflict", "Idempotency-Key was used for a different request")
          : valid;
      })
      .ThenAwait(async valid => await submit.Submit(userId, idempotencyKey ?? "", valid.RequestHash(),
        new BookingSubmitRequest(valid.Lines.Select(l => l.ToDomain()).ToArray(), valid.ExpectedTotal),
        this.Sub() == userId ? helper.FieldToScope(this.HttpContext.User, AuthRoles.Field).ToArray() : null,
        bookingOptions.Value.MaxLinesPerSubmit, await SlotAdmissionFor(slotGate)));
    // the failure's price lines (price_changed ...) follow the same rule when quoting for someone else
    if (this.Sub() != userId && result.FailureOrDefault() is BookingSubmitException bse)
      result = (Result<BookingSubmitResponse>)bse.HideDiscountNames(await PublicDiscountNames(discounts));
    return this.ReturnResult(result);
  }

  // The shared multi-slot gate (the same function as Payment/features). No gate registered (a controller built without
  // it) = every flag off = today's behaviour. submit-lines is the saved-card checkout, so CardPayment stays true.
  private static async Task<SlotAdmission> SlotAdmissionFor(IMultiSlotGate? gate) =>
    gate == null ? SlotAdmission.Off : await gate.Current();

  private Result<Unit> MultiTripGate(BookingOption options)
  {
    if (!options.MultiTripSubmitEnabled)
      return PaymentFeatures.Require(false, "booking.multiTripSubmit");
    if (!paymentOptions.Value.Card.Enabled)
      return PaymentFeatures.Require(false, PaymentFeatures.Card);
    return PaymentFeatures.Require(paymentOptions.Value.Card.BookingsEnabled, PaymentFeatures.CardBookings);
  }

  // Purchase
  [Authorize, HttpPost("{userId}/purchase")]
  public async Task<ActionResult<BookingPrincipalRes>> Purchase(
    string userId,
    [FromBody] CreateBookingReq req,
    [FromServices] ICardService cardService,
    [FromServices] IBookingSubmitService submit,
    // Optional. With it, a retry of the same request replays the first result and the same key with a different
    // body is a 409 (the same rules as submit-lines); without it nothing changes.
    [FromHeader(Name = BookingIdempotency.Header)] string? idempotencyKey = null
  )
  {
    var keyed = this.Request.Headers.ContainsKey(BookingIdempotency.Header);
    var key = idempotencyKey ?? "";
    // an unknown method is a 400 from the validator below, before any side effect;
    // until then only an explicit "card" counts as a card request
    var isCard = PaymentMethods.Parse(req?.PaymentMethod) == PaymentMethod.Card;

    var p = await this.GuardOrAllAsync(userId, AuthRoles.Field, AuthRoles.Admin)
      // CARD-V1: with the wallet switched off, only admins may still pay from it;
      // a card booking needs the card flag and an ACTIVE saved card instead
      .ThenAwait(_ =>
        Task.FromResult(
          isCard
            ? PaymentFeatures
              .Require(paymentOptions.Value.Card.Enabled, PaymentFeatures.Card)
              .Then(_ => PaymentFeatures.Require(paymentOptions.Value.Card.BookingsEnabled, PaymentFeatures.CardBookings))
            : PaymentFeatures.RequireWalletPurchase(
              paymentOptions.Value,
              helper.HasAll(this.HttpContext.User, AuthRoles.Field, AuthRoles.Admin)
            )
        )
      )
      .ThenAwait(async Task<Result<CreateBookingReq>> (_) =>
      {
        var valid = await createBookingReqValidator.ValidateAsyncResult(
          req.Normalize(),
          "Failed to validate CreateBookingReq"
        );
        if (valid.IsSuccess() || !keyed || req == null)
          return valid;
        // a reused key with a changed body is the documented 409, even when the new body is also malformed
        var reused = await submit.KeyReusedWithDifferentRequest(userId, key, BookingIdempotency.PurchaseHash(req));
        return reused.IsSuccess() && reused.SuccessOrDefault()
          ? new BookingSubmitException(409, "idempotency_conflict", "Idempotency-Key was used for a different request")
          : valid;
      })
      // a replay is answered here, before the cutoff, card or price checks that a retry could no longer pass
      .ThenAwait(normalized => ReplayOrCreate(normalized))
      .Then(b => b.ToRes(), Errors.MapNone);

    return this.ReturnResult(p);

    async Task<Result<BookingPrincipal>> ReplayOrCreate(CreateBookingReq normalized)
    {
      if (!keyed)
        return await PurchaseNew(normalized, null);
      var hash = BookingIdempotency.PurchaseHash(req);
      var prior = await submit.FindPurchase(userId, key, hash);
      if (prior.IsFailure())
        return prior.FailureOrDefault()!;
      return prior.Get() is { } replayed ? replayed : await PurchaseNew(normalized, hash);
    }

    Task<Result<BookingPrincipal>> PurchaseNew(CreateBookingReq normalized, string? hash) =>
      Task.FromResult<Result<CreateBookingReq>>(normalized)
      .Then(r => r.ToRecord(), Errors.MapNone)
      // Reject an expired/cutoff slot before user lookup or pricing. The
      // domain Create boundary repeats this immediately before wallet work.
      .Then(r => BookingPurchaseTiming.Validate(r!, DateTimeOffset.UtcNow))
      // card booking: an Active saved card that outlives the trip (ONE domain rule)
      .ThenAwait(async r =>
      {
        if (!isCard)
          return (Result<BookingRecord>)r!;
        var eligible = await cardService.EligibleForPurchase(userId, r!.Date);
        return eligible.IsFailure() ? eligible.FailureOrDefault()! : r;
      })
      // Reject a train that does not run: the time must be in the direction's
      // timetable and not excluded by that day's schedule.
      .ThenAwait(r =>
        timingRepo
          .Get(r.Direction)
          .ThenAwait(t =>
            scheduleRepo
              .Get(r.Date)
              .Then(
                s => BookingTimeslot.Validate(r, t?.Principal.Record, s?.Principal.Record),
                Errors.MapNone
              )
          )
      )
      // PRICING roles = the TARGET user's roles ∪ their admin-granted
      // ExtraRoles — the SAME union the Cost summary endpoints compute for
      // that user, so the price previewed is the price charged (an
      // extra-role-targeted discount must not vanish at purchase, and an
      // admin purchasing for X must not price with the admin's own roles).
      // Self-purchase uses the caller's JWT roles exactly like Cost/summary;
      // admin-assisted falls back to X's persisted Logto-synced Roles.
      .ThenAwait(rec =>
        userService
          .GetById(userId)
          .Then(
            u =>
              PurchasePricingRoles.For(
                this.Sub() == userId,
                helper.FieldToScope(this.HttpContext.User, AuthRoles.Field),
                u?.Principal.Record
              ),
            Errors.MapNone
          )
          .ThenAwait(roles =>
            costCalculator
              .BookingCostDetail(userId, roles, rec!)
              .Then(cost =>
              {
                // Optional for one release: old (raichu) argon clients don't
                // send the quote yet — charge the server-computed price and
                // tighten to required after raichu argon ships the quote.
                if (req.ExpectedCost == null)
                  logger.LogWarning(
                    "Purchase without confirmed quote (legacy client): User '{UserId}'",
                    userId
                  );
                return BookingPriceQuote
                  .Validate(cost.Final, req.ExpectedCost)
                  .Then(_ => cost, Errors.MapNone);
              })
              .Then(cost => (c: cost, r: rec!), Errors.MapNone)
          )
      )
      // the charged price AND its composition — the breakdown is persisted
      // on the booking so component analytics can rank policies/discounts
      .ThenAwait(cr =>
        hash == null
          ? service.Create(
            userId,
            cr.c.Final,
            cr.r!,
            cr.c.ToBreakdown(),
            isCard ? PaymentMethod.Card : PaymentMethod.Wallet
          )
          : submit.Purchase(
            userId,
            key,
            hash,
            cr.c.Final,
            cr.r!,
            cr.c.ToBreakdown(),
            isCard ? PaymentMethod.Card : PaymentMethod.Wallet
          )
      );
  }

  // cancel
  [HttpPost("cancel/{id:guid}")]
  public async Task<ActionResult<BookingPrincipalRes>> Cancel(Guid id, string? userId,
    [FromQuery] bool acceptLoss = false)
  {
    var p = await this.GuardOrAllAsync(userId, AuthRoles.Field, AuthRoles.Admin)
      .ThenAwait(cr => acceptLoss
        ? this.GuardAsync(AuthRoles.Admin).ThenAwait(_ => service.Cancel(userId, id, true))
        : service.Cancel(userId, id))
      .Then(b => b?.ToRes(), Errors.MapNone);

    return this.ReturnNullableResult(
      p,
      new EntityNotFound(
        "Cannot find booking to be cancelled",
        typeof(BookingPrincipal),
        id.ToString()
      )
    );
  }

  // terminate
  [HttpPost("terminate/{id:guid}")]
  public async Task<ActionResult<BookingPrincipalRes>> Terminate(Guid id, string? userId)
  {
    var p = await this.GuardOrAllAsync(userId, AuthRoles.Field, AuthRoles.Admin)
      .ThenAwait(cr =>
        service.Terminate(
          userId,
          id,
          DateTime.UtcNow.Add(TimeSpan.FromMinutes(terminatorOptions.Value.MinBuffer))
        )
      )
      .Then(b => b?.ToRes(), Errors.MapNone);

    return this.ReturnNullableResult(
      p,
      new EntityNotFound(
        "Cannot find booking to be terminated",
        typeof(BookingPrincipal),
        id.ToString()
      )
    );
  }

  // may the CALLING user prioritize a booking right now, at what fee, and
  // free for them — powers the prioritize button on the booking page and the
  // boost opt-in on the purchase page. The purchase page sends the slot it
  // is buying (direction/date/time, Reserve-route formats, all or none) so
  // hour-bounded policies and the slot cap apply before any booking exists;
  // without one the answer only reflects rules that hold for every timeslot.
  // The caller IS the target, so their JWT roles are authoritative for the
  // free/access targeting (∪ ExtraRoles happens in the domain, exactly like
  // pricing)
  [Authorize, HttpGet("priority/eligibility")]
  public async Task<ActionResult<PriorityEligibilityRes>> PriorityEligibility(
    [FromQuery] PriorityEligibilityQuery query
  )
  {
    var sub = this.Sub()!;
    var tokenRoles = helper.FieldToScope(this.HttpContext.User, AuthRoles.Field).ToArray();
    var x = await priorityEligibilityQueryValidator
      .ValidateAsyncResult(query, "Invalid PriorityEligibilityQuery")
      .ThenAwait(q => service.PriorityEligibility(sub, tokenRoles, q.ToSlot()))
      .Then(e => e.ToRes(), Errors.MapNone);
    return this.ReturnResult(x);
  }

  // booking-scoped eligibility: hour-bounded policies (hours to the
  // timeslot's departure) and the per-timeslot slot cap apply — powers the
  // prioritize dialog with "N priority slots left". Users may only check
  // their own bookings (same guard as GET {id}/queue); the caller's JWT
  // roles are authoritative for targeting only when they query their own
  // scope (userId set), matching how pricing treats roles
  [Authorize, HttpGet("{id:guid}/priority/eligibility")]
  public async Task<ActionResult<PriorityEligibilityRes>> BookingPriorityEligibility(
    Guid id,
    string? userId
  )
  {
    var tokenRoles =
      userId != null && userId == this.Sub()
        ? helper.FieldToScope(this.HttpContext.User, AuthRoles.Field).ToArray()
        : null;
    var x = await this.GuardOrAnyAsync(userId, AuthRoles.Field, AuthRoles.Admin)
      .ThenAwait(_ => service.BookingPriorityEligibility(userId, id, tokenRoles))
      .Then(e => e?.ToRes(), Errors.MapAll);
    return this.ReturnNullableResult(
      x,
      new EntityNotFound("Booking not found", typeof(Booking), id.ToString())
    );
  }

  // the priority settings in effect right now (defaults when never configured)
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpGet("priority/settings")]
  public async Task<ActionResult<PrioritySettingsRes>> GetPrioritySettings()
  {
    var x = await prioritySettingsRepo.GetCurrent().Then(s => s.ToRes(), Errors.MapNone);
    return this.ReturnResult(x);
  }

  // replace the priority settings (insert-only latest, like Cost)
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("priority/settings")]
  public async Task<ActionResult<PrioritySettingsRes>> SetPrioritySettings(
    [FromBody] SetPrioritySettingsReq req
  )
  {
    var x = await setPrioritySettingsReqValidator
      .ValidateAsyncResult(req, "Invalid SetPrioritySettingsReq")
      .ThenAwait(r => prioritySettingsRepo.Create(r.ToDomain()))
      .Then(s => s.Record.ToRes(), Errors.MapNone);
    return this.ReturnResult(x);
  }

  // the per-user priority allowlist
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpGet("priority/access")]
  public async Task<ActionResult<IEnumerable<PriorityAccessRes>>> ListPriorityAccess()
  {
    var x = await priorityAccessRepo.List().Then(a => a.Select(u => u.ToRes()), Errors.MapNone);
    return this.ReturnResult(x);
  }

  // allowlist a user (idempotent)
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("priority/access/{userId}")]
  public async Task<ActionResult<PriorityAccessRes>> AddPriorityAccess(string userId)
  {
    var x = await priorityAccessRepo.Add(userId).Then(a => a.ToRes(), Errors.MapNone);
    return this.ReturnResult(x);
  }

  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpDelete("priority/access/{userId}")]
  public async Task<ActionResult> RemovePriorityAccess(string userId)
  {
    var x = await priorityAccessRepo.Remove(userId);
    return this.ReturnUnitNullableResult(
      x,
      new EntityNotFound("Priority access not found", typeof(PriorityAccess), userId)
    );
  }

  // a present-but-empty value binds to null: it is a malformed quote, not a missing one
  private static Result<Unit> ValidateExpectedFee(string? expected, bool present) =>
    !present || (expected != null && BookingPriceQuote.IsCanonical(expected))
      ? new Unit()
      : new ValidationError(
        "Invalid expectedPriorityFee",
        new Dictionary<string, string[]>
        {
          ["expectedPriorityFee"] = ["must be a canonical non-negative decimal such as 0 or 2.5"],
        }
      ).ToException();

  // prioritize: charge the priority fee and jump this booking to the front of
  // its timeslot's purchase queue (owner or admin, like cancel/terminate)
  [Authorize, HttpPost("{id:guid}/prioritize")]
  public async Task<ActionResult<BookingPrincipalRes>> Prioritize(
    Guid id,
    string? userId,
    // canonical fee the customer approved ("0" for a free boost). If the server fee differs: 409
    // booking_price_changed and nothing is charged. Missing: unchecked for wallet bookings (old clients), but REQUIRED
    // (same 409) for a paid boost of a card booking, whose fee is charged to the card later
    [FromQuery] string? expectedPriorityFee = null
  )
  {
    // the caller's sub is persisted as the granter when it is not the
    // booking's owner (admin-granted boost attribution in the boost ledger)
    var p = await this.GuardOrAnyAsync(userId, AuthRoles.Field, AuthRoles.Admin)
      .ThenAwait(_ => Task.FromResult(ValidateExpectedFee(
          expectedPriorityFee,
          this.Request.Query.ContainsKey(nameof(expectedPriorityFee))
        )
      ))
      // CARD-V1: with the wallet switched off, a PAID boost (a wallet debit) is
      // refused for non-admins; a free boost and admin boosts are unaffected
      .ThenAwait(_ =>
        service.Prioritize(
          userId,
          id,
          this.Sub(),
          allowWalletDebit: PaymentFeatures
            .RequireWalletPurchase(
              paymentOptions.Value,
              helper.HasAll(this.HttpContext.User, AuthRoles.Field, AuthRoles.Admin)
            )
            .IsSuccess(),
          expectedPriorityFee: expectedPriorityFee
        )
      )
      .Then(b => b?.ToRes(), Errors.MapNone);

    return this.ReturnNullableResult(
      p,
      new EntityNotFound(
        "Cannot find booking to be prioritized",
        typeof(BookingPrincipal),
        id.ToString()
      )
    );
  }
}
