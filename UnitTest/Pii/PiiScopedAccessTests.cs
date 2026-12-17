using CSharp_Result;
using Domain.Booking;
using Domain.Exceptions;
using Domain.Pii;
using Domain.User;
using Domain.Withdrawal;
using FluentAssertions;

namespace UnitTest.Pii;

// The two narrow doors staff use when they cannot ask a customer for a username.
public class PiiScopedAccessTests
{
  private readonly ManualClock clock = new(new DateTimeOffset(2026, 12, 17, 3, 0, 0, TimeSpan.Zero));
  private readonly FakePiiAuditRepository audit;
  private readonly PiiScopedAccessService service;
  private WithdrawStatus status = WithdrawStatus.Pending;
  private WithdrawalMethod method = WithdrawalMethod.PayNow;
  private BookStatus bookStatus = BookStatus.RequireManualIntervention;

  public PiiScopedAccessTests()
  {
    this.audit = new FakePiiAuditRepository(this.clock);
    var users = StubProxy.Of<IUserService>(s =>
      s.On(nameof(IUserService.GetById), a => Done.Of((User?)new User { Principal = PiiKit.UserOf((string)a[0]!), Wallet = null! }))
    );
    var withdrawals = StubProxy.Of<IWithdrawalService>(s =>
      s.On(nameof(IWithdrawalService.Get), _ => Done.Of((Domain.Withdrawal.Withdrawal?)this.Withdrawal()))
    );
    var bookings = StubProxy.Of<IBookingService>(s =>
      s.On(
        nameof(IBookingService.Get),
        _ =>
        {
          var b = PiiKit.BookingOf();
          return Done.Of(
            (Domain.Booking.Booking?)b with
            {
              Principal = b.Principal with { Status = new BookingStatus { Status = this.bookStatus, CompletedAt = null } },
            }
          );
        }
      )
    );
    this.service = new PiiScopedAccessService(users, withdrawals, bookings, this.audit, this.clock);
  }

  private Domain.Withdrawal.Withdrawal Withdrawal() =>
    new()
    {
      Principal = new WithdrawalPrincipal
      {
        Id = Guid.NewGuid(),
        CreatedAt = DateTime.UtcNow,
        Status = new WithdrawalStatus { Status = this.status },
        Record = new WithdrawalRecord
        {
          Amount = 20m,
          Method = this.method,
          PayNowNumber = this.method == WithdrawalMethod.PayNow ? "91234567" : null,
        },
        Complete = null,
        Payout = null,
      },
      Wallet = null!,
      User = PiiKit.UserOf(PiiKit.Victim),
      Completer = null,
    };

  [Theory]
  [InlineData(WithdrawStatus.Pending)]
  [InlineData(WithdrawStatus.RequireManualIntervention)]
  public async Task Payout_number_is_returned_while_a_manual_payout_is_needed_and_audited(WithdrawStatus s)
  {
    this.status = s;

    var result = await this.service.PayoutDetails(PiiKit.Staff, Guid.NewGuid(), "198.51.100.2");

    var d = result.SuccessOrDefault()!;
    d.PayNowNumber.Should().Be("91234567");
    d.UserId.Should().Be(PiiKit.Victim);
    d.ExpiresAt.Should().Be(d.RevealedAt + PiiRevealPolicy.RevealTtl);
    var row = this.audit.Rows.Should().ContainSingle().Subject.Record;
    row.Kind.Should().Be(PiiAccessKind.ManualPayout);
    row.Outcome.Should().Be(PiiRevealOutcome.Success);
    row.Reason.Should().Be("manual payout");
    row.ActorUserId.Should().Be(PiiKit.Staff);
    row.SubjectUserId.Should().Be(PiiKit.Victim);
    row.WithdrawalId.Should().NotBeNull();
  }

  [Theory]
  [InlineData(WithdrawStatus.Completed)]
  [InlineData(WithdrawStatus.Rejected)]
  [InlineData(WithdrawStatus.Cancel)]
  [InlineData(WithdrawStatus.Processing)]
  public async Task Payout_number_is_refused_in_any_other_status_and_the_attempt_is_audited(WithdrawStatus s)
  {
    this.status = s;

    var result = await this.service.PayoutDetails(PiiKit.Staff, Guid.NewGuid(), null);

    var refusal = result.FailureOrDefault().Should().BeOfType<PiiScopeNotApplicableException>().Subject;
    refusal.Scope.Should().Be("manual_payout");
    refusal.Status.Should().Be(s.ToString());
    this.audit.Rows.Should().ContainSingle().Which.Record.Outcome.Should().Be(PiiRevealOutcome.NotApplicable);
  }

  [Fact]
  public async Task A_card_refund_withdrawal_has_no_payout_number_to_give()
  {
    this.method = WithdrawalMethod.CardRefund;

    var result = await this.service.PayoutDetails(PiiKit.Staff, Guid.NewGuid(), null);

    result.FailureOrDefault().Should().BeOfType<PiiScopeNotApplicableException>();
  }

  [Theory]
  [InlineData(PiiBookingPurpose.ManualIntervention, BookStatus.RequireManualIntervention, "manual intervention")]
  [InlineData(PiiBookingPurpose.TicketRepair, BookStatus.Completed, "ticket repair")]
  [InlineData(PiiBookingPurpose.TerminateRefund, BookStatus.Terminated, "terminate/refund")]
  [InlineData(PiiBookingPurpose.TerminateRefund, BookStatus.Refunded, "terminate/refund")]
  public async Task Booking_access_is_granted_only_in_the_status_its_purpose_names(
    PiiBookingPurpose purpose,
    BookStatus s,
    string reason
  )
  {
    this.bookStatus = s;

    var result = await this.service.BookingAccess(PiiKit.Staff, Guid.NewGuid(), purpose, null);

    var a = result.SuccessOrDefault()!;
    a.Passenger.FullName.Should().Be(PiiKit.VictimName);
    a.Passenger.PassportNumber.Should().Be(PiiKit.VictimPassport);
    a.TicketKey.Should().Be("tickets/a.pdf");
    var row = this.audit.Rows.Should().ContainSingle().Subject.Record;
    row.Kind.Should().Be(PiiAccessKind.BookingAccess);
    row.Reason.Should().Be(reason);
    row.Outcome.Should().Be(PiiRevealOutcome.Success);
    row.BookingId.Should().NotBeNull();
  }

  [Theory]
  [InlineData(PiiBookingPurpose.ManualIntervention, BookStatus.Completed)]
  [InlineData(PiiBookingPurpose.ManualIntervention, BookStatus.Pending)]
  [InlineData(PiiBookingPurpose.TicketRepair, BookStatus.RequireManualIntervention)]
  [InlineData(PiiBookingPurpose.TicketRepair, BookStatus.Cancelled)]
  [InlineData(PiiBookingPurpose.TerminateRefund, BookStatus.Completed)]
  [InlineData(PiiBookingPurpose.TerminateRefund, BookStatus.Buying)]
  public async Task Booking_access_is_refused_in_other_statuses_and_audited(PiiBookingPurpose purpose, BookStatus s)
  {
    this.bookStatus = s;

    var result = await this.service.BookingAccess(PiiKit.Staff, Guid.NewGuid(), purpose, null);

    result.FailureOrDefault().Should().BeOfType<PiiScopeNotApplicableException>();
    this.audit.Rows.Should().ContainSingle().Which.Record.Outcome.Should().Be(PiiRevealOutcome.NotApplicable);
  }

  [Fact]
  public async Task A_failed_audit_write_means_nothing_is_returned()
  {
    this.audit.FailWrites = true;

    var payout = await this.service.PayoutDetails(PiiKit.Staff, Guid.NewGuid(), null);
    var booking = await this.service.BookingAccess(PiiKit.Staff, Guid.NewGuid(), PiiBookingPurpose.ManualIntervention, null);

    payout.IsFailure().Should().BeTrue();
    booking.IsFailure().Should().BeTrue();
  }

}
