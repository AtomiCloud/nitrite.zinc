using App.Modules.Announcements.API.V1;
using App.Modules.Bookings.API.V1;
using App.Modules.Passengers.API.V1;
using App.Modules.Users.API.V1;
using App.Modules.Wallets.API.V1;
using App.Modules.Withdrawals.API.V1;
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

  // THE list of response shapes that carry (or contain) personal data, each with
  // its per-viewer masking. Apply dispatches on it and PiiInventoryTests walks
  // every controller action's return type against it, so a new endpoint that
  // returns one of these is masked, and a new PII-carrying shape that is not
  // listed here fails the build's tests.
  private static readonly Dictionary<Type, Func<object, string?, string?, object>> Handlers = new()
  {
    [typeof(BookingPrincipalRes)] = (v, viewer, _) => ((BookingPrincipalRes)v).For(viewer),
    [typeof(BookingRes)] = (v, viewer, _) => ((BookingRes)v).For(viewer),
    [typeof(UserPrincipalRes)] = (v, viewer, _) => ((UserPrincipalRes)v).For(viewer),
    [typeof(UserRes)] = (v, viewer, _) => ((UserRes)v).For(viewer),
    [typeof(PassengerPrincipalRes)] = (v, viewer, _) => ((PassengerPrincipalRes)v).For(viewer),
    [typeof(PassengerRes)] = (v, viewer, _) => ((PassengerRes)v).For(viewer),
    [typeof(WalletRes)] = (v, viewer, _) => ((WalletRes)v).For(viewer),
    [typeof(WithdrawalPrincipalRes)] = (v, viewer, hint) => ((WithdrawalPrincipalRes)v).For(viewer, hint),
    [typeof(WithdrawalRes)] = (v, viewer, _) => ((WithdrawalRes)v).For(viewer),
    [typeof(PartnerUserRes)] = (v, viewer, _) => ((PartnerUserRes)v).For(viewer),
    [typeof(AnnouncementSentRes)] = (v, viewer, _) => ((AnnouncementSentRes)v).For(viewer),
  };

  // the shapes above; a list of any of them is handled too
  public static IReadOnlyCollection<Type> HandledTypes => Handlers.Keys;

  // Dispatch on the response body's runtime type. Anything not listed passes
  // through untouched (it carries no personal data — see PiiInventoryTests).
  public static object Apply(object value, string? viewer, string? subjectHint)
  {
    if (Handlers.TryGetValue(value.GetType(), out var one))
      return one(value, viewer, subjectHint);

    var element = ElementTypeOf(value);
    if (element != null && Handlers.TryGetValue(element, out var each))
      return ((global::System.Collections.IEnumerable)value)
        .Cast<object>()
        .Select(x => each(x, viewer, subjectHint))
        .ToArrayOf(element);

    return value;
  }

  // IEnumerable<T> element type of a collection response (never string)
  private static Type? ElementTypeOf(object value) =>
    value is string
      ? null
      : value
        .GetType()
        .GetInterfaces()
        .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))
        .Select(i => i.GetGenericArguments()[0])
        .FirstOrDefault();

  // a typed array so the JSON shape stays a plain list of T
  private static Array ToArrayOf(this IEnumerable<object> items, Type element)
  {
    var list = items.ToArray();
    var array = Array.CreateInstance(element, list.Length);
    for (var i = 0; i < list.Length; i++)
      array.SetValue(list[i], i);
    return array;
  }
}
