using Domain.Passenger;
using Domain.PayNow;

namespace Domain.Pii;

public enum PiiRevealOutcome
{
  Success = 0,
  Mismatch = 1,
  RateLimited = 2,

  // a scoped-access request that the status gate refused (still audited)
  NotApplicable = 3,

  // a staff operation that was authorised but did not complete (upload, storage or database failure)
  Failed = 4,
}

// Which door was used. UsernameReveal = the full customer bundle behind the
// typed username; the other two are narrow, status-gated doors for staff flows
// that cannot ask the customer for a username (nothing else is unmasked).
public enum PiiAccessKind
{
  UsernameReveal = 0,
  ManualPayout = 1,
  BookingAccess = 2,

  // the staff ticket repair as its own operation (a row per outcome, not a read grant)
  TicketRepair = 3,
}

// Reasons are a FIXED set of codes. No staff free text is stored at all: the
// table is immutable, so anything typed into it could never be removed.
public static class PiiScopes
{
  public const string ManualPayout = "manual_payout";
  public const string ManualIntervention = "manual_intervention";
  public const string TicketRepair = "ticket_repair";
  public const string TerminateRefund = "terminate_refund";

  // a rejected / malformed request, audited so probing leaves a trace
  public const string InvalidRequest = "invalid_request";

  // what staff may pick on the username door
  public static readonly string[] RevealReasons =
  [
    "support_request",
    "refund_or_payout",
    "ticket_issue",
    "fraud_review",
    "legal_request",
  ];
}

// How a subject id is stored in the audit table: only well-formed ids of users
// that exist are kept as-is; anything else (typos, pasted emails or phone
// numbers, unknown ids) becomes a one-way reference, so the table never holds
// text a person typed.
public static partial class PiiSubject
{
  [System.Text.RegularExpressions.GeneratedRegex(@"^[A-Za-z0-9_\-:|.]{1,128}$")]
  private static partial System.Text.RegularExpressions.Regex WellFormed();

  public static bool IsWellFormed(string? id) => id != null && WellFormed().IsMatch(id);

  // The key makes a reference unguessable: a plain hash of a short typed value
  // (a phone number, a username) could be brute-forced back. Set once at start-up
  // from configuration (Pii:ReferenceKey); without one each process uses its own
  // random key, so references stay one-way but are not comparable across restarts.
  private static byte[] key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);

  public static void UseKey(string secret) =>
    key = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(secret));

  public static string Reference(string? raw)
  {
    var bytes = System.Security.Cryptography.HMACSHA256.HashData(
      key,
      System.Text.Encoding.UTF8.GetBytes(raw ?? string.Empty)
    );
    return "ref:" + Convert.ToHexString(bytes)[..16].ToLowerInvariant();
  }

  public static string Stored(string? id, bool exists) =>
    exists && IsWellFormed(id) ? id! : Reference(id);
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
  // one of PiiScopes.RevealReasons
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
  // a reason CODE (PiiScopes), never free text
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

  // the payload, read in the audit transaction; set only on Success
  public PiiReveal? Reveal { get; init; }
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

  // the PayNow payout profile (legal name + phone), if the user saved one
  public PayNowProfile? PayNow { get; init; }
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
