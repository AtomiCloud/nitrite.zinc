using CSharp_Result;
using Domain;
using Domain.Booking;
using Domain.Passenger;
using Domain.PayNow;
using Domain.Timings;
using Domain.Transaction;
using Domain.User;
using Domain.Wallet;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using UnitTest.Cards;

namespace UnitTest.PayNow;

// A PayNow booking was paid UP FRONT: every end state that delivers no ticket owes it a PayNow refund (recorded in
// the same transaction), and no path ever moves wallet money for it (the wallet / ledger stubs throw on any call)
public class PayNowBookingTransitionTests
{
  private const decimal Ticket = 16m;
  private const decimal Boost = 2.5m;

  private readonly FakePayNowOrders ledger = new();
  private Stub<IWalletRepository>? walletStub;
  private Stub<IBookingCancellationOutbox>? outboxStub;
  private BookStatus? written;

  private BookingService Make(Booking b, decimal terminationFee = 8m)
  {
    var repo = Stub<IBookingRepository>.Make(out var rs);
    var current = b;
    rs.Handlers["Get"] = _ => Task.FromResult((Result<Booking?>)current);
    rs.Handlers["GetForTransition"] = rs.Handlers["Get"];
    rs.Handlers["CheckBuying"] = _ => Task.FromResult(new Unit().ToResult());
    rs.Handlers["StartBuying"] = a => repo.Update(null, (Guid)a[0]!,
      new BookingStatus { Status = BookStatus.Buying, CompletedAt = null }, null, null);
    rs.Handlers["LockUser"] = _ => Task.FromResult(new Unit().ToResult());
    rs.Handlers["Update"] = a =>
    {
      var status = (BookingStatus?)a[2];
      if (status != null)
      {
        this.written = status.Status;
        current = current with { Principal = current.Principal with { Status = status } };
      }
      return Task.FromResult((Result<BookingPrincipal?>)current.Principal);
    };
    var wallet = Stub<IWalletRepository>.Make(out var ws);
    this.walletStub = ws;
    var txn = Stub<ITransactionRepository>.Make(out _);
    var fees = Stub<IFeeCalculator>.Make(out var fs);
    fs.Handlers["Compute"] = _ => Task.FromResult((Result<decimal>)terminationFee);
    var terminator = Stub<IBookingTerminatorRepository>.Make(out var ts);
    ts.Handlers["Terminate"] = _ => Task.FromResult(new Unit().ToResult());
    var cdc = Stub<IBookingCdcRepository>.Make(out var cs);
    cs.Handlers["Add"] = _ => Task.FromResult(new Unit().ToResult());
    var notify = Stub<IBookingNotificationService>.Make(out var ns);
    foreach (var n in new[] { "NotifyBookingCancelled", "NotifyBookingRefunded", "NotifyBookingDuplicate", "NotifyBookingTerminated" })
      ns.Handlers[n] = _ => Task.FromResult(new Unit().ToResult());
    var outbox = Stub<IBookingCancellationOutbox>.Make(out var os);
    this.outboxStub = os;
    os.Handlers["Record"] = _ => Task.FromResult(new Unit().ToResult());
    os.Handlers["Published"] = _ => Task.FromResult(new Unit().ToResult());
    return new BookingService(repo, null!, wallet, txn, new PassThroughTx(), new TransactionGenerator(), fees,
      terminator, cdc, notify, null!, null!, null!, NullLogger<BookingService>.Instance,
      cancellations: outbox, payNowRefunds: this.ledger);
  }

  private Booking PayNowBooking(BookStatus status, bool priority = true, string? bookingNo = null)
  {
    var id = Guid.NewGuid();
    this.ledger.Bookings[id] = status;
    return new Booking
    {
      Principal = new BookingPrincipal
      {
        Id = id,
        UserId = "user-1",
        CreatedAt = DateTime.UtcNow,
        PaymentMethod = PaymentMethod.PayNow,
        Record = new BookingRecord
        {
          Date = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(10)),
          Time = new TimeOnly(8, 30),
          Direction = TrainDirection.JToW,
          Passenger = new PassengerRecord
          {
            FullName = "Test Passenger",
            Gender = PassengerGender.M,
            PassportExpiry = new DateOnly(2035, 1, 1),
            PassportNumber = "P1234567",
          },
        },
        Status = new BookingStatus { Status = status, CompletedAt = null },
        Complete = new BookingComplete { Ticket = null, BookingNumber = bookingNo, TicketNumber = bookingNo },
        Priority = priority,
        PriorityFee = priority ? Boost : null,
      },
      User = new UserPrincipal { Id = "user-1", Record = new UserRecord { Username = "tester" } },
      Transaction = new TransactionPrincipal
      {
        Id = Guid.NewGuid(),
        CreatedAt = DateTime.UtcNow,
        Record = new TransactionGenerator().CreatePayNowBooking(Ticket, new BookingRecord
        {
          Date = new DateOnly(2030, 1, 1),
          Time = new TimeOnly(8, 30),
          Direction = TrainDirection.JToW,
          Passenger = new PassengerRecord
          {
            FullName = "x",
            Gender = PassengerGender.M,
            PassportExpiry = new DateOnly(2035, 1, 1),
            PassportNumber = "x",
          },
        }),
      },
      Wallet = new WalletPrincipal
      {
        Id = Guid.NewGuid(),
        UserId = "user-1",
        Record = new WalletRecord { Usable = 0m, WithdrawReserve = 0m, BookingReserve = 0m },
      },
    };
  }

  [Fact]
  public async Task A_cancelled_PayNow_booking_is_owed_the_ticket_and_its_boost_and_moves_no_wallet_money()
  {
    var b = this.PayNowBooking(BookStatus.Pending);

    var r = await this.Make(b).Cancel("user-1", b.Principal.Id);

    r.IsSuccess().Should().BeTrue();
    this.written.Should().Be(BookStatus.Cancelled);
    this.ledger.Owed.Should().ContainSingle().Which.Should().Be((b.Principal.Id, (decimal?)null, PayNowRefundReason.Cancelled), "null = everything this booking paid (its share)");
    this.walletStub!.Calls.Should().BeEmpty();
  }

  [Fact]
  public async Task An_unfilled_PayNow_booking_refunded_at_the_cutoff_is_owed_everything()
  {
    var b = this.PayNowBooking(BookStatus.Pending, priority: false);

    var r = await this.Make(b).Refund(b.Principal.Id);

    r.IsSuccess().Should().BeTrue();
    this.ledger.Owed.Should().ContainSingle().Which.Should().Be((b.Principal.Id, (decimal?)null, PayNowRefundReason.Refunded), "null = everything this booking paid (its share)");
    this.walletStub!.Calls.Should().BeEmpty();
  }

  [Fact]
  public async Task A_terminated_PayNow_ticket_is_owed_the_ticket_less_the_termination_fee_and_tin_is_asked_through_the_outbox()
  {
    var b = this.PayNowBooking(BookStatus.Completed, bookingNo: "KST000000000001");

    var r = await this.Make(b, terminationFee: 8m).Terminate("user-1", b.Principal.Id, DateTime.UtcNow);

    r.IsSuccess().Should().BeTrue();
    this.ledger.Owed.Should().ContainSingle().Which.Should().Be((b.Principal.Id, (decimal?)(Ticket - 8m), PayNowRefundReason.Terminated));
    this.outboxStub!.Calls.Select(c => c.Name).Should().Contain("Record");
    this.walletStub!.Calls.Should().BeEmpty();
  }

  [Fact]
  public async Task An_unpaid_PayNow_booking_cannot_be_cancelled_one_by_one_its_order_is()
  {
    var b = this.PayNowBooking(BookStatus.AwaitingPayment);

    var r = await this.Make(b).Cancel("user-1", b.Principal.Id);

    r.IsFailure().Should().BeTrue();
    this.ledger.Owed.Should().BeEmpty();
  }

  [Fact]
  public async Task An_unpaid_PayNow_booking_cannot_be_parked_for_manual_intervention()
  {
    var b = this.PayNowBooking(BookStatus.AwaitingPayment);

    var r = await this.Make(b).ManualIntervention(b.Principal.Id);

    r.IsFailure().Should().BeTrue();
    this.written.Should().BeNull();
  }

  [Fact]
  public async Task An_unpaid_PayNow_booking_cannot_be_bought()
  {
    var b = this.PayNowBooking(BookStatus.AwaitingPayment);

    var r = await this.Make(b).Buying(b.Principal.Id);

    r.IsFailure().Should().BeTrue();
    this.written.Should().BeNull();
  }

  [Fact]
  public async Task A_paid_PayNow_booking_is_bought_like_a_wallet_one_without_any_money_move()
  {
    var b = this.PayNowBooking(BookStatus.Pending);

    var r = await this.Make(b).Buying(b.Principal.Id);

    r.IsSuccess().Should().BeTrue();
    this.written.Should().Be(BookStatus.Buying);
    this.walletStub!.Calls.Should().BeEmpty();
  }
}
