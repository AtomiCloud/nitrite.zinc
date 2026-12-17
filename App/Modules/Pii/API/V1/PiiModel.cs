namespace App.Modules.Pii.API.V1;

// REQ
public record RevealPiiReq(string Username, string Reason);

// from/to are ISO date-times (UTC when no offset is given); from inclusive,
// to exclusive; page is 1-based
public record PiiAuditQuery(
  string? SubjectUserId,
  string? ActorUserId,
  string? Kind,
  DateTime? From,
  DateTime? To,
  int? Page
);

// RESP
public record RevealedPassengerRes(
  Guid Id,
  string FullName,
  string PassportNumber,
  string PassportExpiry
);

public record RevealedBookingPassengerRes(
  string FullName,
  string PassportNumber,
  string PassportExpiry
);

public record RevealedBookingRes(
  Guid BookingId,
  IEnumerable<RevealedBookingPassengerRes> Passengers,
  string? TicketLink
);

// The unmasked bundle of ONE user. Stateless: nothing is cached server-side,
// every reveal is a fresh POST. The client keeps it in memory only and drops
// it at ExpiresAt. Bookings are the newest 200; BookingsTruncated says if
// older ones were left out.
public record PiiRevealRes(
  string SubjectUserId,
  DateTime RevealedAt,
  DateTime ExpiresAt,
  string? Email,
  IEnumerable<RevealedPassengerRes> Passengers,
  IEnumerable<RevealedBookingRes> Bookings,
  bool BookingsTruncated
);

// ids and usernames only; no customer personal data, no IP
public record PiiAuditRowRes(
  Guid Id,
  string ActorUserId,
  string ActorUsername,
  string SubjectUserId,
  string Reason,
  string Outcome,
  DateTime CreatedAt,
  string Kind,
  Guid? WithdrawalId,
  Guid? BookingId
);

public record PiiAuditPageRes(IEnumerable<PiiAuditRowRes> Items, int Page, int PageSize, int Total);

// ---- scoped doors (no username; status-gated; audited) ----

// purpose: manual_intervention | ticket_repair | terminate_refund
public record BookingPiiAccessReq(string Purpose);

public record PayoutDetailsRes(
  Guid WithdrawalId,
  string UserId,
  string PayNowNumber,
  string Status,
  DateTime RevealedAt,
  DateTime ExpiresAt
);

public record BookingPiiAccessRes(
  Guid BookingId,
  string UserId,
  string Status,
  string Purpose,
  RevealedBookingPassengerRes Passenger,
  string? TicketLink,
  DateTime RevealedAt,
  DateTime ExpiresAt
);
