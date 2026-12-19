using System.Net.Mime;
using App.Modules.Common;
using App.StartUp.Registry;
using App.StartUp.Services.Auth;
using App.Utility;
using Asp.Versioning;
using CSharp_Result;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace App.Modules.Bookings.API.V1;

// Admin operations of the multi-slot safety foundation (runbook: docs/contributor/booking/features/multi-slot-runbook.mdx).
// Admin only. The guard is never changed by configuration, only here.
[ApiVersion(1.0)]
[ApiController]
[Consumes(MediaTypeNames.Application.Json)]
[Route("api/v{version:apiVersion}/Booking/admin")]
public class MultiSlotSafetyController(MultiSlotSafetyService service, TimeProvider time, IAuthHelper h)
  : AtomiControllerBase(h)
{
  // the guard and backfill stamps
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpGet("multi-slot-guard")]
  public async Task<ActionResult<MultiSlotSafetyState>> Guard() => this.Ok(await service.State());

  // feature rows that must end before a rollback (and before the guard may be turned off)
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpGet("multi-slot-drain")]
  public async Task<ActionResult<IEnumerable<MultiSlotDrainRow>>> Drain() =>
    this.Ok(await service.Drain(time.GetUtcNow()));

  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("multi-slot-guard/on")]
  public async Task<ActionResult<MultiSlotSafetyState>> GuardOn() =>
    this.ReturnResult(await service.GuardOn(this.Sub(), time.GetUtcNow()));

  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("multi-slot-guard/off")]
  public async Task<ActionResult<MultiSlotSafetyState>> GuardOff() =>
    this.ReturnResult(await service.GuardOff(this.Sub(), time.GetUtcNow()));

  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("multi-slot-backfill/passport-keys")]
  public async Task<ActionResult<PassportKeyBackfillResult>> BackfillPassportKeys() =>
    this.ReturnResult(await service.BackfillPassportKeys(time.GetUtcNow()));

  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("multi-slot-backfill/tickets")]
  public async Task<ActionResult<TicketBackfillResult>> BackfillTickets() =>
    this.ReturnResult(await service.BackfillTickets(time.GetUtcNow()));

  // runs one safety sweep now (the worker runs it every Booking:SafetySweepMinutes)
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("multi-slot-sweep")]
  public async Task<ActionResult<MultiSlotSweepResult>> Sweep() => this.Ok(await service.Sweep(time.GetUtcNow()));
}
