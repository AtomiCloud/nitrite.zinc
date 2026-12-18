using System.Text.Json;
using App.Modules.Bookings.API.V1;
using App.Modules.Pii;
using App.Modules.Withdrawals.API.V1;
using CSharp_Result;
using Domain.Booking;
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
}
