using CSharp_Result;
using Domain.Booking;

namespace Domain.Pii;

public interface IPiiRevealService
{
  // Fails with PiiRevealMismatchException (wrong username OR unknown user) or
  // PiiRevealRateLimitedException. Every call, including one naming your own
  // id, is rate limited, compared exactly and audited.
  Task<Result<PiiReveal>> Reveal(PiiRevealRequest request);

  // audits a request that failed validation (counts toward the limit too)
  Task<Result<Unit>> RecordRejected(string actorUserId, string subjectUserId, string? requesterIp);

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

  // a request to a scoped door that failed validation (bad body / purpose)
  Task<Result<Unit>> RecordRejected(
    string actorUserId,
    Guid? bookingId,
    string? requesterIp,
    PiiAccessKind kind = PiiAccessKind.BookingAccess
  );

  // Ticket repair is its own operation. Success is recorded INSIDE the repair
  // transaction (pass this as AttachTicket's inTransaction hook), so the row exists
  // only for a repair that committed.
  Task<Result<Unit>> RecordTicketRepaired(string actorUserId, BookingPrincipal repaired, string? requesterIp);

  // a refused or failed repair (outside any transaction; best effort by the caller)
  Task<Result<Unit>> RecordTicketRepairRefused(
    string actorUserId,
    Guid bookingId,
    bool notApplicable,
    string? requesterIp
  );
}
