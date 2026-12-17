using CSharp_Result;

namespace Domain.Pii;

public interface IPiiRevealService
{
  // Fails with PiiRevealMismatchException (wrong username OR unknown user) or
  // PiiRevealRateLimitedException. Revealing your own id is a no-op: no audit
  // row, no username check.
  Task<Result<PiiReveal>> Reveal(PiiRevealRequest request);

  Task<Result<PiiAuditPage>> SearchAudit(PiiAuditSearch search);
}

// Narrow, status-gated, audited access for staff flows that cannot ask the
// customer for a username. Each call writes an audit row (Success, or
// NotApplicable when the status gate refuses); a failed audit write fails the call.
public interface IPiiScopedAccessService
{
  // PayNow withdrawals in Pending / RequireManualIntervention only
  Task<Result<PiiPayoutDetails>> PayoutDetails(string actorUserId, Guid withdrawalId, string? requesterIp);

  // manual_intervention: RequireManualIntervention; ticket_repair: Completed;
  // terminate_refund: Terminated / Refunded
  Task<Result<PiiBookingAccess>> BookingAccess(
    string actorUserId,
    Guid bookingId,
    PiiBookingPurpose purpose,
    string? requesterIp
  );
}
