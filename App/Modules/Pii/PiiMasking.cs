using App.Modules.Bookings.API.V1;
using App.Modules.Passengers.API.V1;
using App.Modules.Users.API.V1;
using App.Modules.Wallets.API.V1;
using App.Modules.Withdrawals.API.V1;
using App.Modules.Announcements.API.V1;
using Domain.Pii;

namespace App.Modules.Pii;

// Maps every API response shape that carries a customer's personal data to its
// masked twin. Same shape, same fields; only the values change. This is the
// single list of "PII-carrying response types" — PiiInventoryTests fails when
// a response type gains a personal-data field that is not handled here.
public static class PiiMasking
{
  // The viewer sees real values only for their OWN data. `viewer` is the JWT
  // subject; a null/blank subject (should not happen on an authorised route)
  // is treated as "someone else", i.e. masked: the rule fails closed.
  public static bool SeesRaw(string? viewer, string? subject) =>
    !string.IsNullOrEmpty(viewer) && !string.IsNullOrEmpty(subject) && viewer == subject;

  public static BookingPassengerRes Mask(this BookingPassengerRes p) =>
    p with { FullName = PiiMask.Name(p.FullName), PassportNumber = PiiMask.Passport(p.PassportNumber) };

  // A ticket PDF carries the full name and passport and cannot be masked, so
  // the link is withheld; it comes back only through the audited reveal.
  public static BookingPrincipalRes Mask(this BookingPrincipalRes b) =>
    b with { Passenger = b.Passenger.Mask(), TicketLink = null };

  public static UserPrincipalRes Mask(this UserPrincipalRes u) =>
    u with { Email = u.Email == null ? null : PiiMask.Email(u.Email) };

  public static PassengerPrincipalRes Mask(this PassengerPrincipalRes p) =>
    p with { FullName = PiiMask.Name(p.FullName), PassportNumber = PiiMask.Passport(p.PassportNumber) };

  public static WithdrawalRecordRes Mask(this WithdrawalRecordRes r) =>
    r with { PayNowNumber = r.PayNowNumber == null ? null : PiiMask.Phone(r.PayNowNumber) };

  public static WithdrawalPrincipalRes Mask(this WithdrawalPrincipalRes w) =>
    w with { Record = w.Record.Mask() };

  public static PartnerUserRes Mask(this PartnerUserRes p) =>
    p with { Email = PiiMask.Email(p.Email) };

  public static AnnouncementSentRes Mask(this AnnouncementSentRes a) =>
    a with { Email = PiiMask.Email(a.Email) };

  // The per-viewer decision, per response shape. Returns the same instance when
  // nothing needs hiding.
  public static BookingPrincipalRes For(this BookingPrincipalRes b, string? viewer) =>
    SeesRaw(viewer, b.UserId) ? b : b.Mask();

  public static BookingRes For(this BookingRes b, string? viewer) =>
    new(b.Principal.For(viewer), b.User.For(viewer));

  public static UserPrincipalRes For(this UserPrincipalRes u, string? viewer) =>
    SeesRaw(viewer, u.Id) ? u : u.Mask();

  public static UserRes For(this UserRes u, string? viewer) =>
    u with { Principal = u.Principal.For(viewer) };

  public static PassengerPrincipalRes For(this PassengerPrincipalRes p, string? viewer) =>
    SeesRaw(viewer, p.UserId) ? p : p.Mask();

  public static PassengerRes For(this PassengerRes p, string? viewer) =>
    new(p.Principal.For(viewer), p.User.For(viewer));

  public static WalletRes For(this WalletRes w, string? viewer) =>
    w with { User = w.User.For(viewer) };

  // A withdrawal row has no user id of its own; `subject` is the user the
  // request was scoped to (route/query userId), when there is one.
  public static WithdrawalPrincipalRes For(
    this WithdrawalPrincipalRes w,
    string? viewer,
    string? subject
  ) => SeesRaw(viewer, subject) ? w : w.Mask();

  public static WithdrawalRes For(this WithdrawalRes w, string? viewer) =>
    w with
    {
      Principal = SeesRaw(viewer, w.User.Id) ? w.Principal : w.Principal.Mask(),
      User = w.User.For(viewer),
      Completer = w.Completer?.For(viewer),
    };

  public static PartnerUserRes For(this PartnerUserRes p, string? viewer) =>
    SeesRaw(viewer, p.Id) ? p : p.Mask();

  public static AnnouncementSentRes For(this AnnouncementSentRes a, string? viewer) =>
    SeesRaw(viewer, a.UserId) ? a : a.Mask();

  // The tax-evidence CSV row: user_email and paynow_number are masked unless the
  // row is the viewer's own. user_id stays (it is the reference).
  public static WithdrawalExportRow For(this WithdrawalExportRow r, string? viewer) =>
    SeesRaw(viewer, r.UserId)
      ? r
      : r with
      {
        UserEmail = PiiMask.Email(r.UserEmail),
        PayNowNumber = PiiMask.Phone(r.PayNowNumber),
      };

  // Dispatch on the response body's runtime type. Unknown types pass through
  // untouched (they carry no personal data — see PiiInventoryTests).
  public static object Apply(object value, string? viewer, string? subjectHint) =>
    value switch
    {
      BookingPrincipalRes v => v.For(viewer),
      BookingRes v => v.For(viewer),
      UserPrincipalRes v => v.For(viewer),
      UserRes v => v.For(viewer),
      PassengerPrincipalRes v => v.For(viewer),
      PassengerRes v => v.For(viewer),
      WalletRes v => v.For(viewer),
      WithdrawalPrincipalRes v => v.For(viewer, subjectHint),
      WithdrawalRes v => v.For(viewer),
      PartnerUserRes v => v.For(viewer),
      AnnouncementSentRes v => v.For(viewer),
      IEnumerable<BookingPrincipalRes> v => v.Select(x => x.For(viewer)).ToArray(),
      IEnumerable<UserPrincipalRes> v => v.Select(x => x.For(viewer)).ToArray(),
      IEnumerable<PassengerPrincipalRes> v => v.Select(x => x.For(viewer)).ToArray(),
      IEnumerable<WithdrawalPrincipalRes> v => v.Select(x => x.For(viewer, subjectHint)).ToArray(),
      IEnumerable<PartnerUserRes> v => v.Select(x => x.For(viewer)).ToArray(),
      _ => value,
    };
}
