using App.Modules.Announcements.API.V1;
using App.Modules.Bookings.API.V1;
using App.Modules.Discounts.API.V1;
using App.Modules.Passengers.API.V1;
using App.Modules.Payments.API.V1;
using App.Modules.Transactions.API.V1;
using App.Modules.Users.API.V1;
using App.Modules.Wallets.API.V1;
using App.Modules.Withdrawals.API.V1;
using Domain.Booking;
using Domain.Discount;
using Domain.Payment;
using Domain.Pii;
using Domain.Withdrawal;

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
    b with
    {
      Passenger = b.Passenger.Mask(),
      TicketLink = null,
      // worker-supplied references: staff see them only in the real KTMB shape
      // (KST / TST + 12 digits); anything else is absent. Owner and tin keep theirs.
      TicketNo = ProviderRefs.TicketNo(b.TicketNo),
      BookingNo = ProviderRefs.BookingNo(b.BookingNo),
      // gateway-supplied text: a known brand word and exactly four ASCII digits for staff;
      // the owner and tin keep what was stored
      CardBrand = ProviderRefs.CardBrand(b.CardBrand),
      CardLast4 = ProviderRefs.Last4(b.CardLast4),
    };

  public static UserPrincipalRes Mask(this UserPrincipalRes u) =>
    u with { Email = u.Email == null ? null : PiiMask.Email(u.Email) };

  public static PassengerPrincipalRes Mask(this PassengerPrincipalRes p) =>
    p with { FullName = PiiMask.Name(p.FullName), PassportNumber = PiiMask.Passport(p.PassportNumber) };

  public static WithdrawalRecordRes Mask(this WithdrawalRecordRes r) =>
    r with { PayNowNumber = r.PayNowNumber == null ? null : PiiMask.Phone(r.PayNowNumber) };

  // The payout number, the signed proof link and the operator note can all carry
  // the recipient's details (a receipt shows who was paid; a note may quote
  // them). Only the owner and the machine caller see them.
  public static WithdrawalPrincipalRes Mask(this WithdrawalPrincipalRes w) =>
    w with
    {
      Record = w.Record.Mask(),
      Complete = w.Complete == null ? null : w.Complete with { Note = string.Empty, Receipt = null },
    };

  // Ledger text can quote the PayNow number or staff-typed notes
  public static TransactionPrincipalRes Mask(this TransactionPrincipalRes t) =>
    t with
    {
      Description = PiiText.SafeTransactionDescription(
        t.Description,
        t.TransactionType.ToTransactionType(),
        t.Name
      ),
    };

  public static TransactionPrincipalRes For(this TransactionPrincipalRes t, string? viewer) =>
    SeesRaw(viewer, t.OwnerUserId) ? t : t.Mask();

  public static TransactionRes For(this TransactionRes t, string? viewer) =>
    SeesRaw(viewer, t.Wallet.UserId) ? t : t with { Principal = t.Principal.Mask() };

  // Deposit status, its history keys and the currency are gateway free text. They
  // are projected to the fixed vocabulary for every reader of these (admin-only)
  // endpoints, historical rows included.
  public static PaymentPrincipalRes Safe(this PaymentPrincipalRes p) =>
    p with
    {
      Status = PaymentVocabulary.Status(p.Status),
      Currency = PaymentVocabulary.Currency(p.Currency),
      Statuses = PaymentVocabulary.History(p.Statuses),
    };

  public static CapturedPaymentRes Safe(this CapturedPaymentRes p) =>
    p with { Status = PaymentVocabulary.Status(p.Status), Currency = PaymentVocabulary.Currency(p.Currency) };

  // the wallet owner (or tin) keeps every original value; everyone else gets the safe
  // projection of the status text and the masked nested transaction
  public static PaymentRes For(this PaymentRes p, string? viewer) =>
    SeesRaw(viewer, p.Wallet.UserId)
      ? p
      : p with
      {
        Principal = p.Principal.Safe(),
        Transaction = p.Transaction?.Mask(),
      };

  // A discount aimed at specific users can carry staff-typed text about them (a name, a
  // passport, a reason). No pattern can find every such text, so the rule is structural:
  // for a user-targeted discount the free text is NOT returned to anyone but a targeted
  // user (or tin, which the filter never touches); staff get the discount's id instead.
  public static bool IsUserTargeted(DiscountPrincipalRes d) =>
    d.Target.Matches.Any(m => m.MatchType == "UserId");

  public const string TargetedDiscountText = DiscountPrivacy.HiddenDescription;

  public static DiscountPrincipalRes For(this DiscountPrincipalRes d, string? viewer) =>
    !IsUserTargeted(d)
      ? d with
      {
        // not aimed at anyone: older rows may still hold typed personal text (the old
        // validator only checked length), so it is masked on every read
        Record = d.Record with { Name = PiiText.SafeText(d.Record.Name), Description = PiiText.SafeText(d.Record.Description) },
        Target = d.Target with
        {
          Matches = d.Target.Matches.Select(m => m with { Value = PiiText.SafeText(m.Value) }).ToArray(),
        },
      }
      : d with
      {
        // typed text stays only when the viewer is the single user it is aimed at; a shared
        // target never shows its text, even to one of the users
        Record = d
          .Target.Matches.Where(m => m.MatchType == "UserId")
          .All(m => SeesRaw(viewer, m.Value))
          ? d.Record
          : d.Record with { Name = DiscountPrivacy.HiddenName(d.Id), Description = TargetedDiscountText },
        // row by row: the viewer keeps only their OWN user match; every other user value
        // (typed by staff, possibly malformed) is replaced by the discount id
        Target = d.Target with
        {
          Matches = d
            .Target.Matches.Select(m =>
              m.MatchType == "UserId"
                ? SeesRaw(viewer, m.Value) ? m : m with { Value = d.Id.ToString() }
                : m with { Value = PiiText.SafeText(m.Value) }
            )
            .ToArray(),
        },
      };

  public const string OtherDiscountsName = "Other discounts (details hidden)";

  // Revenue-by-component rows copy the discount's NAME at purchase time. Only names of
  // discounts that exist and are NOT aimed at specific users stay; every other discount
  // line (targeted, deleted, renamed) is merged into one row without a name.
  public const string HiddenDiscountLine = "Discount (details hidden)";

  // A quote made ON BEHALF of another user (an admin quoting for a customer) lists the
  // discount lines that user gets. Their names are copied from the discounts, so the same
  // structural rule applies: only the names of existing untargeted discounts are shown.
  // The amounts and the final price are untouched.
  public static BookingPriceBreakdown HideDiscountNames(this BookingPriceBreakdown p, IReadOnlySet<string> publicNames) =>
    p with
    {
      Lines = p
        .Lines.Select(l =>
          l.Kind != "discount" ? l
          : !publicNames.Contains(l.Name) ? l with { Name = HiddenDiscountLine }
          : l with { Name = PiiText.SafeText(l.Name) }
        )
        .ToArray(),
    };

  public static BookingLineQuote HideDiscountNames(this BookingLineQuote q, IReadOnlySet<string> publicNames) =>
    q with { Price = q.Price.HideDiscountNames(publicNames) };

  public static BookingLinesQuote HideDiscountNames(this BookingLinesQuote q, IReadOnlySet<string> publicNames) =>
    q with { Lines = q.Lines.Select(l => l.HideDiscountNames(publicNames)).ToArray() };

  public static BookingSubmitException HideDiscountNames(this BookingSubmitException e, IReadOnlySet<string> publicNames) =>
    e.Lines.Count == 0
      ? e
      : new BookingSubmitException(e.Status, e.Code, e.Message, e.Lines.Select(l => l.HideDiscountNames(publicNames)).ToArray());

  public static BookingAnalysisRes WithPublicDiscountNames(this BookingAnalysisRes a, IReadOnlySet<string> publicNames)
  {
    var rows = a.Components.ToArray();
    var hidden = rows.Where(c => c.Kind == "discount" && !publicNames.Contains(c.Name)).ToArray();
    // names kept are the public ones; text that older rows typed into them is still masked
    var kept = rows.Except(hidden).Select(c => c.Kind == "discount" ? c with { Name = PiiText.SafeText(c.Name) } : c);
    if (hidden.Length == 0)
      return a with { Components = kept.ToArray() };
    var merged = new PriceComponentRes("discount", OtherDiscountsName, hidden.Sum(c => c.TimesApplied), hidden.Sum(c => c.TotalDelta));
    return a with { Components = kept.Append(merged).ToArray() };
  }

  // the boost ledger names the booker by email when known, else username: an email is
  // masked for everyone but the booker themselves
  public static BookingBoostRes For(this BookingBoostRes b, string? viewer) =>
    SeesRaw(viewer, b.UserId) || !b.UserIdentity.Contains('@')
      ? b
      : b with { UserIdentity = PiiMask.Email(b.UserIdentity) };

  public static BookingBoostPageRes For(this BookingBoostPageRes p, string? viewer) =>
    p with { Items = p.Items.Select(x => x.For(viewer)).ToArray() };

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

  // The owner is the PERSISTED wallet owner carried by the server; a row whose
  // owner is unknown is masked. Nothing from the request is trusted.
  public static WithdrawalPrincipalRes For(this WithdrawalPrincipalRes w, string? viewer) =>
    SeesRaw(viewer, w.OwnerUserId) ? w : w.Mask();

  public static WithdrawalRes For(this WithdrawalRes w, string? viewer) =>
    w with
    {
      Principal = SeesRaw(viewer, w.User.Id) ? w.Principal : w.Principal.Mask(),
      User = w.User.For(viewer),
      Completer = w.Completer?.For(viewer),
      // the gateway's failure text is shown to the owner only as stored (which keeps
      // no provider message); everyone else gets status + a code of ours
      Refunds = SeesRaw(viewer, w.User.Id)
        ? w.Refunds
        : w.Refunds.Select(r => r with
          {
            LastError = RefundDiagnostic.Safe(r.LastError),
            GatewayStatus = RefundProgress.Safe(r.GatewayStatus),
          }).ToArray(),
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
        // proof and operator notes can name the recipient
        ReceiptUrl = string.Empty,
        ReceiptKey = string.Empty,
        CompletionNote = string.Empty,
      };

  // A PayNow order: the refund target (legal name + PayNow mobile) and the intent's client secret are the owner's;
  // staff placing or reviewing an order see the payee masked and never the secret
  public static App.Modules.PayNow.API.V1.PayNowOrderRes For(this App.Modules.PayNow.API.V1.PayNowOrderRes o, string? viewer) =>
    SeesRaw(viewer, o.UserId)
      ? o
      : o with
      {
        Payee = new App.Modules.PayNow.API.V1.PayNowPayeeRes(PiiMask.Name(o.Payee.LegalName), PiiMask.Phone(o.Payee.Phone)),
        ClientSecret = null,
      };

  // THE list of response shapes that carry (or contain) personal data, each with
  // its per-viewer masking. Apply dispatches on it and PiiInventoryTests walks
  // every controller action's return type against it, so a new endpoint that
  // returns one of these is masked, and a new PII-carrying shape that is not
  // listed here fails the build's tests.
  private static readonly Dictionary<Type, Func<object, string?, object>> Handlers = new()
  {
    [typeof(BookingPrincipalRes)] = (v, viewer) => ((BookingPrincipalRes)v).For(viewer),
    [typeof(BookingRes)] = (v, viewer) => ((BookingRes)v).For(viewer),
    [typeof(UserPrincipalRes)] = (v, viewer) => ((UserPrincipalRes)v).For(viewer),
    [typeof(UserRes)] = (v, viewer) => ((UserRes)v).For(viewer),
    [typeof(PassengerPrincipalRes)] = (v, viewer) => ((PassengerPrincipalRes)v).For(viewer),
    [typeof(PassengerRes)] = (v, viewer) => ((PassengerRes)v).For(viewer),
    [typeof(WalletRes)] = (v, viewer) => ((WalletRes)v).For(viewer),
    [typeof(WithdrawalPrincipalRes)] = (v, viewer) => ((WithdrawalPrincipalRes)v).For(viewer),
    [typeof(WithdrawalRes)] = (v, viewer) => ((WithdrawalRes)v).For(viewer),
    [typeof(TransactionPrincipalRes)] = (v, viewer) => ((TransactionPrincipalRes)v).For(viewer),
    [typeof(TransactionRes)] = (v, viewer) => ((TransactionRes)v).For(viewer),
    [typeof(PaymentRes)] = (v, viewer) => ((PaymentRes)v).For(viewer),
    [typeof(PaymentPrincipalRes)] = (v, _) => ((PaymentPrincipalRes)v).Safe(),
    [typeof(CapturedPaymentRes)] = (v, _) => ((CapturedPaymentRes)v).Safe(),
    [typeof(DiscountPrincipalRes)] = (v, viewer) => ((DiscountPrincipalRes)v).For(viewer),
    [typeof(BookingBoostPageRes)] = (v, viewer) => ((BookingBoostPageRes)v).For(viewer),
    [typeof(PartnerUserRes)] = (v, viewer) => ((PartnerUserRes)v).For(viewer),
    [typeof(AnnouncementSentRes)] = (v, viewer) => ((AnnouncementSentRes)v).For(viewer),
    [typeof(App.Modules.PayNow.API.V1.PayNowOrderRes)] = (v, viewer) =>
      ((App.Modules.PayNow.API.V1.PayNowOrderRes)v).For(viewer),
  };

  // the shapes above; a list of any of them is handled too
  public static IReadOnlyCollection<Type> HandledTypes => Handlers.Keys;

  // Dispatch on the response body's runtime type. Anything not listed passes
  // through untouched (it carries no personal data — see PiiInventoryTests).
  public static object Apply(object value, string? viewer)
  {
    if (Handlers.TryGetValue(value.GetType(), out var one))
      return one(value, viewer);

    var element = ElementTypeOf(value);
    if (element != null && Handlers.TryGetValue(element, out var each))
      return ((global::System.Collections.IEnumerable)value)
        .Cast<object>()
        .Select(x => each(x, viewer))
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
