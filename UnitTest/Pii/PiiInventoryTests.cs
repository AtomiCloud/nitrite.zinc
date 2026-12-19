using System.Reflection;
using App.Modules.Announcements.API.V1;
using App.Modules.Bookings.API.V1;
using App.Modules.Common;
using App.Modules.Passengers.API.V1;
using App.Modules.Pii;
using App.Modules.Pii.API.V1;
using App.Modules.Transactions.API.V1;
using App.Modules.Users.API.V1;
using App.Modules.Withdrawals.API.V1;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;

namespace UnitTest.Pii;

// The safety net behind "every endpoint": it walks the real API surface, so a
// future field or endpoint that carries personal data cannot slip past masking
// unnoticed.
public class PiiInventoryTests
{
  // property names that hold a customer's personal data on the wire
  private static readonly string[] PiiProperties =
    ["FullName", "PassportNumber", "PassengerName", "Email", "PayNowNumber", "TicketLink", "Phone", "Mobile", "Contact", "Receipt", "Note", "ReceiptUrl", "ReceiptKey", "CompletionNote", "UserIdentity", "Identity"];

  // ledger text: free text that quotes the payout destination or staff notes
  private static readonly string[] LedgerText = ["Description"];

  // response records that carry such a property and are masked by PiiMasking
  private static readonly Type[] Masked =
  [
    typeof(BookingPassengerRes),
    typeof(BookingPrincipalRes),
    typeof(UserPrincipalRes),
    typeof(PassengerPrincipalRes),
    typeof(WithdrawalRecordRes),
    typeof(PartnerUserRes),
    typeof(AnnouncementSentRes),
    typeof(WithdrawalCompleteRes),
    typeof(TransactionPrincipalRes),
    typeof(BookingBoostRes),
    typeof(App.Modules.PayNow.API.V1.PayNowPayeeRes),
  ];

  // carry real values ON PURPOSE: they only ever leave through an audited door
  private static readonly Type[] DeliberatelyRaw =
  [
    typeof(RevealedPassengerRes),
    typeof(RevealedBookingPassengerRes),
    typeof(RevealedBookingRes),
    typeof(PiiRevealRes),
    typeof(PayoutDetailsRes),
    typeof(BookingPiiAccessRes),
    // the PayNow payout profile: the controller itself returns the real values to the owner and a masked
    // view (masked=true, see PiiMask.PayNowName / PayNowPhone) to staff - PayNowProfileEndpointTests
    typeof(PayNowProfileRes),
    // the real legal name + phone, only inside the audited reveal bundle
    typeof(RevealedPayNowRes),
  ];

  // not a customer's personal data: staff-written / system strings, a search
  // filter echo, request bodies are not responses
  private static readonly string[] NotCustomerData =
  [
    // withdrawal CSV row: user_email + paynow_number are masked by the export's RowFilter
    nameof(WithdrawalExportRow),
  ];

  private static IEnumerable<Type> ApiTypes() =>
    typeof(BookingController)
      .Assembly.GetTypes()
      .Where(t => t.Namespace is { } ns && ns.StartsWith("App.Modules.") && ns.Contains(".API.V1"));

  private static bool HasPiiProperty(Type t) =>
    t.GetProperties().Any(p => PiiProperties.Contains(p.Name, StringComparer.OrdinalIgnoreCase))
    || (t.Name.StartsWith("Transaction") && t.GetProperties().Any(p => LedgerText.Contains(p.Name)));

  [Fact]
  public void Every_api_record_with_a_personal_data_property_is_masked_or_deliberately_raw()
  {
    var carriers = ApiTypes()
      .Where(t => t.IsClass && t.GetProperties().Length > 0 && !t.Name.EndsWith("Req") && !t.Name.EndsWith("Query"))
      .Where(HasPiiProperty)
      .Where(t => !t.Name.EndsWith("Validator") && !t.Name.EndsWith("Controller") && !t.Name.EndsWith("Mapper"))
      .Where(t => !NotCustomerData.Contains(t.Name))
      .ToArray();

    carriers.Should().Contain(Masked, "the scan must actually find the known carriers");
    var unhandled = carriers.Except(Masked).Except(DeliberatelyRaw).Select(t => t.FullName).ToArray();

    unhandled.Should().BeEmpty(
      "a response type with a personal-data property must be added to PiiMasking (and this list) or be an audited-door DTO"
    );
  }

  [Fact]
  public void Every_masked_carrier_is_covered_by_the_response_filter_through_a_handled_container()
  {
    var handled = PiiMasking.HandledTypes.ToHashSet();

    foreach (var carrier in Masked)
      Reaches(handled, carrier).Should().BeTrue($"{carrier.Name} must be reachable from a handled response type");
  }

  [Fact]
  public void Every_controller_action_that_returns_personal_data_returns_a_shape_the_filter_handles()
  {
    var handled = PiiMasking.HandledTypes.ToHashSet();
    var offenders = new List<string>();

    var actions = typeof(BookingController)
      .Assembly.GetTypes()
      .Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract)
      .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
      .Where(m => !m.IsSpecialName);

    foreach (var m in actions)
    {
      var body = ResponseBody(m.ReturnType);
      if (body == null)
        continue;
      var shape = ElementOrSelf(body);
      var carriesPii = Masked.Concat(DeliberatelyRaw).Any(c => Contains(shape, c));
      if (!carriesPii)
        continue;
      if (DeliberatelyRaw.Contains(shape))
        continue;
      if (!handled.Contains(shape))
        offenders.Add($"{m.DeclaringType!.Name}.{m.Name} -> {body.Name}");
    }

    actions.Count().Should().BeGreaterThan(100, "the scan must actually see the API surface");
    offenders.Should().BeEmpty("these actions return personal data in a shape PiiMaskingFilter does not mask");
  }

  // identity-shaped members a number-crunching endpoint must never carry unmasked
  private static readonly string[] IdentityMembers = ["Email", "UserIdentity", "Identity", "FullName", "PassengerName", "PassportNumber", "Phone", "Mobile"];

  [Fact]
  public void No_analytics_or_pnl_response_carries_an_identity_member_that_is_not_masked()
  {
    var handled = PiiMasking.HandledTypes.ToHashSet();
    var offenders = new List<string>();
    var seenAnalytics = 0;

    var actions = typeof(BookingController)
      .Assembly.GetTypes()
      .Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract)
      .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
      .Where(m => !m.IsSpecialName);

    foreach (var m in actions)
    {
      var route = m.GetCustomAttributes<HttpMethodAttribute>().Select(a => a.Template ?? string.Empty).FirstOrDefault() ?? string.Empty;
      var area = m.DeclaringType!.Name + "/" + route;
      if (!new[] { "analysis", "pnl", "profit", "travel", "stats", "economics", "partner", "analytics" }.Any(k => area.Contains(k, StringComparison.OrdinalIgnoreCase)))
        continue;
      var body = ResponseBody(m.ReturnType);
      if (body == null)
        continue;
      seenAnalytics++;
      foreach (var type in Graph(ElementOrSelf(body)))
      {
        var carries = type.GetProperties().Any(p => IdentityMembers.Contains(p.Name, StringComparer.OrdinalIgnoreCase));
        if (carries && !Masked.Contains(type) && !DeliberatelyRaw.Contains(type))
          offenders.Add($"{m.DeclaringType.Name}.{m.Name} -> {type.Name}");
        if (carries && Masked.Contains(type) && !handled.Any(h => Contains(h, type)))
          offenders.Add($"{m.DeclaringType.Name}.{m.Name} -> {type.Name} (no handler)");
      }
    }

    seenAnalytics.Should().BeGreaterThan(5, "the scan must actually see the analytics endpoints");
    offenders.Should().BeEmpty("an analytics/pnl response with an identity member must be masked by PiiMaskingFilter");
  }

  private static IEnumerable<Type> Graph(Type root)
  {
    var seen = new HashSet<Type>();
    var stack = new Stack<Type>([root]);
    while (stack.Count > 0)
    {
      var t = stack.Pop();
      if (!seen.Add(t) || t.Namespace?.StartsWith("System") == true || t.IsPrimitive)
        continue;
      yield return t;
      foreach (var p in t.GetProperties())
      {
        stack.Push(ElementOrSelf(p.PropertyType));
        foreach (var a in p.PropertyType.IsGenericType ? p.PropertyType.GetGenericArguments() : [])
          stack.Push(ElementOrSelf(a));
      }
    }
  }

  [Fact]
  public void Withdrawal_csv_rows_are_masked_by_the_exports_row_filter_for_other_users()
  {
    var row = new WithdrawalExportRow
    {
      WithdrawalId = "w", CreatedAt = "", CompletedAt = "", Status = "", Method = "PayNow", UserId = PiiKit.Victim,
      UserEmail = PiiKit.VictimEmail, GrossAmount = "", Fee = "", NetAmount = "", PayNowNumber = "91234567",
      AirwallexConfirmation = "", PayoutAttempt = "", ReconcileAttempts = "", CompleterId = "", CompletionNote = "paid to LIM MEI LING",
      ReceiptUrl = "https://files.test/r.png", RefundPaymentIntentIds = "", RefundAirwallexIds = "", RefundAmounts = "", RefundStatuses = "",
      RefundSettledAts = "", ReceiptKey = "receipts/r.png", RefundArns = "",
    };

    var forStaff = row.For(PiiKit.Staff);
    var forOwner = row.For(PiiKit.Victim);

    forStaff.UserEmail.Should().Be("m***@e***.com");
    forStaff.PayNowNumber.Should().Be("******67");
    forStaff.UserId.Should().Be(PiiKit.Victim);
    forStaff.ReceiptUrl.Should().BeEmpty();
    forStaff.ReceiptKey.Should().BeEmpty();
    forStaff.CompletionNote.Should().BeEmpty();
    forOwner.Should().Be(row);
  }

  // ---- reflection helpers ----

  private static Type? ResponseBody(Type returnType)
  {
    var t = returnType;
    if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Task<>))
      t = t.GetGenericArguments()[0];
    if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(ActionResult<>))
      return t.GetGenericArguments()[0];
    return null;
  }

  private static Type ElementOrSelf(Type t)
  {
    if (t == typeof(string))
      return t;
    var e = t.GetInterfaces()
      .Concat([t])
      .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>));
    return e?.GetGenericArguments()[0] ?? t;
  }

  // does `container` (a response shape) contain `carrier` anywhere in its property graph
  private static bool Contains(Type container, Type carrier, HashSet<Type>? seen = null)
  {
    seen ??= [];
    if (container == carrier)
      return true;
    if (!seen.Add(container) || container.Namespace?.StartsWith("System") == true)
      return false;
    return container.GetProperties().Any(p => Contains(ElementOrSelf(p.PropertyType), carrier, seen));
  }

  private static bool Reaches(HashSet<Type> handled, Type carrier) => handled.Any(h => Contains(h, carrier));
}
