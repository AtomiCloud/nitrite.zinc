using Domain.Passenger;

namespace Domain.Pii;

public enum PiiRevealOutcome
{
  Success = 0,
  Mismatch = 1,
  RateLimited = 2,

  // a scoped-access request that the status gate refused (still audited)
  NotApplicable = 3,
}

// Which door was used. UsernameReveal = the full customer bundle behind the
// typed username; the other two are narrow, status-gated doors for staff flows
// that cannot ask the customer for a username (nothing else is unmasked).
public enum PiiAccessKind
{
  UsernameReveal = 0,
  ManualPayout = 1,
  BookingAccess = 2,
}

// the audited reason text of each scoped door
public static class PiiScopes
{
  public const string ManualPayout = "manual payout";
  public const string ManualIntervention = "manual intervention";
  public const string TicketRepair = "ticket repair";
  public const string TerminateRefund = "terminate/refund";
}

// the knobs of the reveal flow, in one place so tests and docs agree
public static class PiiRevealPolicy
{
  // attempts (success or mismatch) one staff member may make per window
  public const int AttemptLimit = 5;

  public static readonly TimeSpan AttemptWindow = TimeSpan.FromMinutes(10);

  // how long a client may keep revealed values on screen before re-masking
  public static readonly TimeSpan RevealTtl = TimeSpan.FromMinutes(5);

  // most bookings one reveal returns (newest first)
  public const int MaxBookings = 200;

  public const int MaxPassengers = 200;

  public const int PageSize = 50;
}

// What the staff member asked for. SubjectUserId is the path id; Username is
// what they typed (as the customer gave it in their support request).
public record PiiRevealRequest
{
  public required string ActorUserId { get; init; }
  public required string SubjectUserId { get; init; }
  public required string Username { get; init; }
  public required string Reason { get; init; }
  public string? RequesterIp { get; init; }
}

// One audit row, never edited or deleted. Holds ids and the staff username
// only — never any customer personal data.
public record PiiRevealAuditRecord
{
  public required string ActorUserId { get; init; }
  public required string ActorUsername { get; init; }
  public required string SubjectUserId { get; init; }
  public required string Reason { get; init; }
  public required PiiRevealOutcome Outcome { get; init; }
  public string? RequesterIp { get; init; }
  public PiiAccessKind Kind { get; init; } = PiiAccessKind.UsernameReveal;

  // set by the scoped doors: the withdrawal / booking the access was for
  public Guid? WithdrawalId { get; init; }
  public Guid? BookingId { get; init; }
}

public record PiiRevealAudit
{
  public required Guid Id { get; init; }
  public required DateTime CreatedAt { get; init; }
  public required PiiRevealAuditRecord Record { get; init; }
}

// what RecordAttempt decided; RetryAfter is set only when rate limited
public record PiiRevealAttempt
{
  public required PiiRevealAudit Audit { get; init; }
  public TimeSpan? RetryAfter { get; init; }
}

public record PiiAuditSearch
{
  public string? SubjectUserId { get; init; }
  public string? ActorUserId { get; init; }
  public PiiAccessKind? Kind { get; init; }
  public DateTime? From { get; init; }
  public DateTime? To { get; init; }
  public int Page { get; init; } = 1;
  public int PageSize { get; init; } = PiiRevealPolicy.PageSize;
}

public record PiiAuditPage
{
  public required IReadOnlyList<PiiRevealAudit> Items { get; init; }
  public required int Total { get; init; }
}

public record PiiRevealBooking
{
  public required Guid BookingId { get; init; }
  public required PassengerRecord Passenger { get; init; }

  // storage key of the ticket file; the API layer turns it into a link
  public string? TicketKey { get; init; }
}

// The minimal unmasked bundle of ONE user: stateless, never cached.
public record PiiReveal
{
  public required string SubjectUserId { get; init; }
  public required DateTime RevealedAt { get; init; }
  public required DateTime ExpiresAt { get; init; }
  public string? Email { get; init; }
  public required IReadOnlyList<PassengerPrincipal> Passengers { get; init; }
  public required IReadOnlyList<PiiRevealBooking> Bookings { get; init; }
  public required bool BookingsTruncated { get; init; }
}

// ---- scoped doors ----

public enum PiiBookingPurpose
{
  ManualIntervention,
  TicketRepair,
  TerminateRefund,
}

// the unmasked payout number of ONE withdrawal that needs a manual payout
public record PiiPayoutDetails
{
  public required Guid WithdrawalId { get; init; }
  public required string UserId { get; init; }
  public required string PayNowNumber { get; init; }
  public required string Status { get; init; }
  public required DateTime RevealedAt { get; init; }
  public required DateTime ExpiresAt { get; init; }
}

// the unmasked passenger + ticket of ONE booking in a status staff must handle
public record PiiBookingAccess
{
  public required Guid BookingId { get; init; }
  public required string UserId { get; init; }
  public required string Status { get; init; }
  public required PiiBookingPurpose Purpose { get; init; }
  public required PassengerRecord Passenger { get; init; }
  public string? TicketKey { get; init; }
  public required DateTime RevealedAt { get; init; }
  public required DateTime ExpiresAt { get; init; }
}
