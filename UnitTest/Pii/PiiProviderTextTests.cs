using System.Text.Json;
using App.Modules.Bookings.API.V1;
using App.Modules.Pii;
using App.Modules.Withdrawals.API.V1;
using CSharp_Result;
using Domain.Booking;
using Domain.Pii;
using Domain.Wallet;
using Domain.Withdrawal;
using FluentAssertions;

namespace UnitTest.Pii;

// Text that comes from OUTSIDE zinc (the card gateway, KTMB via tin) must not
// reach staff as written: it can quote card, name or ticket details.
public class PiiProviderTextTests : IAsyncLifetime
{
  private const string Secret = "4242424242424242 jane.doe@example.com LIM MEI LING";

  private PiiHost host = null!;
  private string? storedKtmbError;
  private string? storedRefundError;
  private string? storedGatewayStatus;

  public async Task InitializeAsync()
  {
    var withdrawals = StubProxy.Of<IWithdrawalService>(s =>
      s.On(nameof(IWithdrawalService.Get), _ => Done.Of((Domain.Withdrawal.Withdrawal?)WithdrawalOf(this.storedRefundError, this.storedGatewayStatus)))
    );
    var checks = StubProxy.Of<IBookingKtmbCheckService>(s =>
      s.On(nameof(IBookingKtmbCheckService.Latest), _ => Done.Of((BookingKtmbCheck?)Check(this.storedKtmbError)))
        .On(nameof(IBookingKtmbCheckService.Record), _ => Done.Of((BookingKtmbCheck?)Check(this.storedKtmbError)))
    );
    this.host = await PiiHost.Start(
      withdrawals,
      checks,
      new IdentityWithdrawalEnricher()
    );
  }

  public async Task DisposeAsync() => await this.host.DisposeAsync();

  private static BookingKtmbCheck Check(string? error) =>
    new()
    {
      Id = Guid.NewGuid(),
      BookingId = Guid.NewGuid(),
      Status = KtmbCheckStatus.Error,
      RequestedAt = DateTime.UtcNow,
      RequestedBy = PiiKit.Staff,
      CheckedAt = DateTime.UtcNow,
      KtmbBookingNo = null,
      KtmbTicketNo = null,
      ClaimedByBookingId = null,
      Error = error,
    };

  private static Domain.Withdrawal.Withdrawal WithdrawalOf(string? lastError, string? gatewayStatus = null) =>
    new()
    {
      Principal = new WithdrawalPrincipal
      {
        Id = Guid.NewGuid(),
        CreatedAt = DateTime.UtcNow,
        OwnerUserId = PiiKit.Victim,
        Status = new WithdrawalStatus { Status = WithdrawStatus.Processing },
        Record = new WithdrawalRecord { Amount = 50m, Method = WithdrawalMethod.CardRefund, PayNowNumber = null },
        Complete = null,
        Payout = null,
      },
      Wallet = new WalletPrincipal
      {
        Id = Guid.NewGuid(),
        UserId = PiiKit.Victim,
        Record = new WalletRecord { Usable = 1, WithdrawReserve = 0, BookingReserve = 0 },
      },
      User = PiiKit.UserOf(PiiKit.Victim),
      Completer = null,
      Refunds =
      [
        new WithdrawalRefundFragment
        {
          Id = Guid.NewGuid(),
          WithdrawalId = Guid.NewGuid(),
          PaymentId = Guid.NewGuid(),
          PaymentIntentId = "int_1",
          AirwallexRefundId = null,
          RequestId = "r-1",
          Amount = 50m,
          Status = RefundFragmentStatus.Created,
          CreatedAt = DateTime.UtcNow,
          SettledAt = null,
          LastError = lastError,
          GatewayStatus = gatewayStatus,
        },
      ],
    };

  // ---- N1: refund diagnostics ----

  private async Task<(string Staff, string Owner)> RefundErrorFor(string stored)
  {
    this.storedRefundError = stored;
    var path = $"/api/v1.0/Withdrawal/{Guid.NewGuid()}?userId={PiiKit.Victim}";
    var staff = await this.host.Get(path, PiiKit.Staff, "admin");
    var owner = await this.host.Get(path, PiiKit.Victim, "");
    staff.Status.Should().Be(200);
    staff.Raw.Should().NotContain("4242").And.NotContain("jane.doe").And.NotContain("LIM MEI LING");
    return (
      staff.Body.GetProperty("refunds")[0].GetProperty("lastError").GetString()!,
      owner.Body.GetProperty("refunds")[0].GetProperty("lastError").GetString()!
    );
  }

  [Fact]
  public async Task A_historical_refund_row_with_the_gateway_message_shows_staff_only_status_and_a_known_code()
  {
    var (staff, _) = await this.RefundErrorFor($"Airwallex rejected the refund (HTTP 400, validation_error): {Secret}");

    staff.Should().Be("Airwallex rejected the refund (HTTP 400, validation_error)");
  }

  [Fact]
  public async Task An_unknown_code_or_free_text_becomes_a_fixed_message_for_staff()
  {
    (await this.RefundErrorFor($"Airwallex rejected the refund (HTTP 400, weird_code): {Secret}")).Staff
      .Should().Be("Airwallex rejected the refund (HTTP 400)");
    (await this.RefundErrorFor($"something else entirely {Secret}")).Staff.Should().Be(RefundDiagnostic.Hidden);
  }

  [Fact]
  public async Task Our_own_fixed_refund_messages_pass_through_and_the_owner_still_sees_their_row()
  {
    var (staff, owner) = await this.RefundErrorFor("Airwallex could not be reached (network error or timeout)");

    staff.Should().Be("Airwallex could not be reached (network error or timeout)");
    owner.Should().Be(staff);
  }

  [Theory]
  [InlineData("ACCEPTED", "ACCEPTED")]
  [InlineData("RECEIVED", "RECEIVED")]
  [InlineData("SETTLED", "SETTLED")]
  [InlineData("ACCEPTED jane.doe.com", "UNRECOGNIZED")]
  [InlineData("4242424242424242", "UNRECOGNIZED")]
  [InlineData("pending_review_by_LIM_MEI_LING", "UNRECOGNIZED")]
  public async Task A_historical_gateway_progress_word_is_mapped_to_the_fixed_vocabulary_for_staff(string stored, string expected)
  {
    this.storedGatewayStatus = stored;
    var path = $"/api/v1.0/Withdrawal/{Guid.NewGuid()}?userId={PiiKit.Victim}";

    var staff = await this.host.Get(path, PiiKit.Staff, "admin");
    var owner = await this.host.Get(path, PiiKit.Victim, "");

    staff.Body.GetProperty("refunds")[0].GetProperty("gatewayStatus").GetString().Should().Be(expected);
    staff.Raw.Should().NotContain("jane.doe").And.NotContain("4242").And.NotContain("LIM_MEI");
    owner.Body.GetProperty("refunds")[0].GetProperty("gatewayStatus").GetString().Should().Be(stored, "the owner's own row is unchanged");
  }

  [Fact]
  public void Progress_words_are_normalised_at_ingestion_and_unknown_ones_are_one_marker()
  {
    RefundProgress.Normalize("accepted").Should().Be("ACCEPTED");
    RefundProgress.Normalize(" Received ").Should().Be("RECEIVED");
    RefundProgress.Normalize(new string('x', 500)).Should().Be(RefundProgress.Unrecognized);
    RefundProgress.Normalize(null).Should().Be(RefundProgress.Unrecognized);
    RefundProgress.Safe(null).Should().BeNull();
  }

  // ---- N2: KTMB check results ----

  [Theory]
  [InlineData("limmeiling")]
  [InlineData("e7612341b")]
  [InlineData("KTMB scan inconclusive: passenger LIM MEI LING not found")]
  [InlineData("booking not found in zinc")]
  public async Task Staff_get_a_generic_message_for_every_stored_ktmb_error_even_when_it_looks_like_a_code(string stored)
  {
    this.storedKtmbError = stored;

    var res = await this.host.Get($"/api/v1.0/Booking/{Guid.NewGuid()}/ktmb-check", PiiKit.Staff, "admin");

    res.Status.Should().Be(200);
    res.Body.GetProperty("error").GetString().Should().Be(BookingKtmbCheckApiMapper.CheckFailed);
    res.Raw.Should().NotContainEquivalentOf(stored);
  }

  [Fact]
  public async Task Staff_still_see_our_own_queue_failure_message_and_no_error_when_there_is_none()
  {
    this.storedKtmbError = "Could not queue the check for tin; try again";
    var ours = await this.host.Get($"/api/v1.0/Booking/{Guid.NewGuid()}/ktmb-check", PiiKit.Staff, "admin");
    this.storedKtmbError = null;
    var none = await this.host.Get($"/api/v1.0/Booking/{Guid.NewGuid()}/ktmb-check", PiiKit.Staff, "admin");

    ours.Body.GetProperty("error").GetString().Should().Be("Could not queue the check for tin; try again");
    none.Body.GetProperty("error").ValueKind.Should().Be(JsonValueKind.Null);
  }

  [Fact]
  public async Task The_machine_result_route_keeps_returning_tins_own_text_untouched()
  {
    this.storedKtmbError = "KTMB scan inconclusive: timeout talking to ktmb";

    var res = await this.host.Send(
      HttpMethod.Post,
      $"/api/v1.0/Booking/ktmb-check/{Guid.NewGuid()}/result",
      "tin-bot",
      "tin",
      new { status = "Error", error = this.storedKtmbError }
    );

    res.Status.Should().Be(200);
    res.Body.GetProperty("error").GetString().Should().Be(this.storedKtmbError);
  }

  private sealed class IdentityWithdrawalEnricher : IWithdrawalImageEnricher
  {
    public Task<Result<WithdrawalPrincipalRes>> Enrich(WithdrawalPrincipalRes booking) => Done.Of(booking);

    public Task<Result<IEnumerable<WithdrawalPrincipalRes>>> Enrich(IEnumerable<WithdrawalPrincipalRes> booking) =>
      Done.Of(booking);

    public Task<Result<WithdrawalRes>> Enrich(WithdrawalRes booking) => Done.Of(booking);
  }

  [Theory]
  [InlineData("do_not_honor", "do_not_honor")]
  [InlineData("Do_Not_Honor", "do_not_honor")]
  [InlineData("insufficient_funds", "insufficient_funds")]
  [InlineData("card of JANE DOE was declined 4242424242424242", "other")]
  [InlineData("  ", null)]
  [InlineData(null, null)]
  public void A_decline_code_is_always_from_the_fixed_set(string? stored, string? expected)
  {
    Domain.Card.DeclineCodes.Safe(stored).Should().Be(expected);
  }

  [Fact]
  public void The_card_charge_projection_hides_a_historical_free_text_decline_code()
  {
    var charge = new Domain.Card.CardCharge
    {
      Id = Guid.NewGuid(),
      BookingId = Guid.NewGuid(),
      SavedCardId = Guid.NewGuid(),
      UserId = "u",
      State = Domain.Card.CardChargeState.Declined,
      Amount = 10m,
      DeclineCode = "Declined for JANE DOE 4242424242424242",
      CreatedAt = DateTime.UtcNow,
      UpdatedAt = DateTime.UtcNow,
    };

    var res = App.Modules.Cards.API.V1.CardMapper.ToRes(charge);

    res.DeclineCode.Should().Be("other");
  }

  [Theory]
  [InlineData("Visa", "visa")]
  [InlineData("American Express", "amex")]
  [InlineData("jane.doe@example.com", "other")]
  [InlineData("MASTERCARD ", "mastercard")]
  [InlineData("", null)]
  [InlineData(null, null)]
  public void A_card_brand_is_a_known_word_or_other(string? stored, string? expected)
  {
    ProviderRefs.CardBrand(stored).Should().Be(expected);
  }

  [Theory]
  [InlineData("4242", "4242")]
  [InlineData("42424", null)]
  [InlineData("abcd", null)]
  [InlineData("٤٢٤٢", null)]
  [InlineData("jane", null)]
  public void The_last_four_are_four_ascii_digits(string stored, string? expected)
  {
    ProviderRefs.Last4(stored).Should().Be(expected);
  }

  [Theory]
  [InlineData("KST123456789012", true, false)]
  [InlineData("TST123456789012", false, true)]
  [InlineData("KST0001", false, false)]
  [InlineData("TST0001", false, false)]
  [InlineData("KTMB-K1", false, false)]
  [InlineData("B-1", false, false)]
  [InlineData("KST1234567890123", false, false)]
  [InlineData("kst123456789012", false, false)]
  [InlineData(" KST123456789012", false, false)]
  [InlineData("E7612341B", false, false)]
  [InlineData("91234567", false, false)]
  [InlineData("+6591234567", false, false)]
  [InlineData("jane.doe@example.com", false, false)]
  [InlineData("LIM MEI LING", false, false)]
  [InlineData("", false, false)]
  public void Booking_and_ticket_numbers_are_exactly_the_real_ktmb_shapes(string value, bool booking, bool ticket)
  {
    ProviderRefs.IsBookingNo(value).Should().Be(booking);
    ProviderRefs.IsTicketNo(value).Should().Be(ticket);
    ProviderRefs.BookingNo(value).Should().Be(booking ? value : null);
    ProviderRefs.TicketNo(value).Should().Be(ticket ? value : null);
  }

  [Theory]
  [InlineData("12345678901234567890123", "12345678901234567890123")]
  [InlineData("1234567890123456789012", null)]
  [InlineData("ARN jane.doe@example.com", null)]
  [InlineData(" 12345678901234567890123", null)]
  public void A_refund_arn_is_exactly_23_digits(string stored, string? expected)
  {
    ProviderRefs.Arn(stored).Should().Be(expected);
  }

  [Theory]
  [InlineData("Goodwill for jane.doe@example.com", true)]
  [InlineData("call 91234567 about it", true)]
  [InlineData("Early bird 10% off", false)]
  public void Discount_text_with_an_email_or_a_long_number_is_personal(string text, bool personal)
  {
    PiiText.LooksPersonal(text).Should().Be(personal);
    if (personal)
      PiiText.SafeText(text).Should().NotContain("jane.doe").And.NotContain("91234567");
  }

  [Fact]
  public void Staff_see_a_booking_and_ticket_number_only_in_the_real_ktmb_shape()
  {
    var b = PiiKit.BookingPrincipalOf();
    var real = (b with { Complete = b.Complete with { BookingNumber = "KST123456789012", TicketNumber = "TST123456789012" } }).ToRes();
    var passport = (b with { Complete = b.Complete with { BookingNumber = "E7612341B", TicketNumber = "91234567" } }).ToRes();
    var bad = (b with { Complete = b.Complete with { BookingNumber = "jane.doe@example.com", TicketNumber = "LIM MEI LING" } }).ToRes();

    real.For(PiiKit.Staff).BookingNo.Should().Be("KST123456789012");
    real.For(PiiKit.Staff).TicketNo.Should().Be("TST123456789012");
    passport.For(PiiKit.Staff).BookingNo.Should().BeNull("a passport is not a booking number");
    passport.For(PiiKit.Staff).TicketNo.Should().BeNull("a phone number is not a ticket number");
    bad.For(PiiKit.Staff).BookingNo.Should().BeNull();
    bad.For(PiiKit.Staff).TicketNo.Should().BeNull();
    bad.For(PiiKit.Victim).BookingNo.Should().Be("jane.doe@example.com", "the owner keeps their own stored value");
  }

  [Fact]
  public void The_ktmb_check_references_follow_the_same_rule_for_staff_but_not_the_machine_route()
  {
    var check = new BookingKtmbCheck
    {
      Id = Guid.NewGuid(),
      BookingId = Guid.NewGuid(),
      Status = KtmbCheckStatus.Found,
      RequestedAt = DateTime.UtcNow,
      RequestedBy = "staff-1",
      KtmbBookingNo = "E7612341B",
      KtmbTicketNo = "TST123456789012",
      CheckedAt = null,
      ClaimedByBookingId = null,
      Error = null,
    };

    var staff = check.ToRes();
    var machine = check.ToMachineRes();

    staff.KtmbBookingNo.Should().BeNull("a passport-shaped value is not a booking number");
    staff.KtmbTicketNo.Should().Be("TST123456789012");
    machine.KtmbBookingNo.Should().Be("E7612341B", "tin's own result route is unchanged");
  }

  [Fact]
  public void Only_staff_routes_refuse_a_malformed_reference_and_tins_result_route_accepts_what_ktmb_gave()
  {
    var result = new App.Modules.Bookings.API.V1.BookingKtmbCheckResultReqValidator();
    var numbers = new App.Modules.Bookings.API.V1.TicketNumbersReqValidator();

    // tin's route is never stricter than before: a purchase result is always recorded
    result
      .Validate(new App.Modules.Bookings.API.V1.BookingKtmbCheckResultReq("Found", "anything KTMB sent", "T-1", null, null))
      .IsValid.Should().BeTrue();
    // the staff-typed repair numbers are checked
    numbers.Validate(new App.Modules.Bookings.API.V1.TicketNumbersReq("LIM MEI LING", null)).IsValid.Should().BeFalse();
    numbers.Validate(new App.Modules.Bookings.API.V1.TicketNumbersReq("E7612341B", "91234567")).IsValid.Should().BeFalse();
    numbers.Validate(new App.Modules.Bookings.API.V1.TicketNumbersReq("KST0001", "TST0001")).IsValid.Should().BeFalse("short fixtures are not production values");
    numbers.Validate(new App.Modules.Bookings.API.V1.TicketNumbersReq("KST123456789012", "TST123456789012")).IsValid.Should().BeTrue();
    numbers.Validate(new App.Modules.Bookings.API.V1.TicketNumbersReq(null, "")).IsValid.Should().BeTrue();
  }

  [Fact]
  public void The_tin_only_cost_missing_worklist_keeps_the_raw_payload()
  {
    var row = new BookingKtmbCostMissing { Id = Guid.NewGuid(), BookingNo = "91234567", TicketNo = "E7612341B", CompletedAt = DateTimeOffset.UtcNow };

    var res = row.ToRes();

    res.BookingNo.Should().Be("91234567");
    res.TicketNo.Should().Be("E7612341B");
  }

  [Fact]
  public void The_card_brand_and_last4_are_cleaned_for_staff_only()
  {
    var b = PiiKit.BookingPrincipalOf().ToRes() with { CardBrand = "jane.doe@example.com", CardLast4 = "abcd" };
    var casing = PiiKit.BookingPrincipalOf().ToRes() with { CardBrand = "Visa", CardLast4 = "4242" };

    var staff = b.For(PiiKit.Staff);
    var owner = b.For(PiiKit.Victim);
    var staffCasing = casing.For(PiiKit.Staff);

    staff.CardBrand.Should().Be("other");
    staff.CardLast4.Should().BeNull();
    owner.CardBrand.Should().Be("jane.doe@example.com", "the owner keeps what was stored");
    owner.CardLast4.Should().Be("abcd");
    staffCasing.CardBrand.Should().Be("visa");
    casing.For(PiiKit.Victim).CardBrand.Should().Be("Visa", "owner / tin keep the original casing");
  }

  [Theory]
  [InlineData("Goodwill for E7612341B", true)]
  [InlineData("Paid to 91234567", true)]
  [InlineData("Paid to +65 9123 4567", true)]
  [InlineData("Early bird", false)]
  public void The_text_detector_also_finds_passports_and_phones(string text, bool personal)
  {
    PiiText.LooksPersonal(text).Should().Be(personal);
    if (personal)
      PiiText.SafeText(text).Should().NotContain("E7612341B").And.NotContain("91234567").And.NotContain("9123 4567");
  }

  [Fact]
  public void Analysis_discount_components_keep_only_the_names_of_untargeted_discounts()
  {
    var analysis = new BookingAnalysisRes(
      [],
      null!,
      [],
      [
        new PriceComponentRes("policy", "Peak surcharge", 3, 6m),
        new PriceComponentRes("discount", "Early bird", 2, -2m),
        new PriceComponentRes("discount", "Alice Tan goodwill", 1, -5m),
        new PriceComponentRes("discount", "A deleted promo", 4, -4m),
      ],
      new ComponentsCoverageRes(1, 1)
    );

    var shown = analysis.WithPublicDiscountNames(new HashSet<string> { "Early bird" }).Components.ToArray();

    shown.Select(c => c.Name).Should().BeEquivalentTo("Peak surcharge", "Early bird", PiiMasking.OtherDiscountsName);
    shown.Single(c => c.Name == PiiMasking.OtherDiscountsName).TotalDelta.Should().Be(-9m);
    shown.Single(c => c.Name == PiiMasking.OtherDiscountsName).TimesApplied.Should().Be(5);
  }

  [Fact]
  public void A_discount_name_or_description_with_an_email_or_long_number_is_refused_at_write()
  {
    var v = new App.Modules.Discounts.API.V1.DiscountRecordReqValidator();
    static App.Modules.Discounts.API.V1.DiscountRecordReq Req(string name, string desc) =>
      new(name, desc, 5m, "Flat", null, null, null, null, null, null, null, null);

    v.Validate(Req("Goodwill jane.doe@example.com", "ok")).Errors.Should().Contain(e => e.PropertyName == "Name");
    v.Validate(Req("Goodwill", "call 91234567")).Errors.Should().Contain(e => e.PropertyName == "Description");
    v.Validate(Req("Early bird", "10 off weekday trains")).Errors.Should().NotContain(e => e.PropertyName == "Name" || e.PropertyName == "Description");
  }

  [Fact]
  public void Public_discount_names_in_analysis_still_have_older_typed_personal_text_masked()
  {
    var analysis = new BookingAnalysisRes(
      [],
      null!,
      [],
      [new PriceComponentRes("discount", "Promo for jane.doe@example.com E7612341B", 1, -1m)],
      new ComponentsCoverageRes(1, 1)
    );

    var shown = analysis.WithPublicDiscountNames(new HashSet<string> { "Promo for jane.doe@example.com E7612341B" }).Components.Single();

    shown.Name.Should().NotContain("jane.doe").And.NotContain("E7612341B");
    shown.TotalDelta.Should().Be(-1m);
  }
}
