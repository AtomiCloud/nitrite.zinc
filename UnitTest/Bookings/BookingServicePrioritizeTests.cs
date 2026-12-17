using CSharp_Result;
using Domain;
using Domain.Booking;
using Domain.Exceptions;
using Domain.Passenger;
using Domain.Timings;
using Domain.Transaction;
using Domain.User;
using Domain.Wallet;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace UnitTest.Bookings;

// Prioritize guards + money movement, and the priority-fee refund on the
// Refund/Cancel flows. Invariants: the fee is collected at most once and only
// from an eligible owner's Pending, not-yet-priority booking; the ledger row
// always matches the wallet movement; Refunded/Cancelled return the snapshot
// fee, Terminated/Completed keep it.
public class BookingServicePrioritizeTests
{
  private const decimal Fee = 10m;
  private const decimal Cost = 16m;

  private static (
    BookingService Service,
    FakeBookingRepository Repo,
    FakeWalletRepository Wallet,
    FakeTransactionRepository Txn
  ) Make(
    Booking? booking,
    PrioritySettingsRecord? settings = null,
    bool allowlisted = false,
    bool walletInsufficient = false,
    UserRecord? user = null,
    Domain.Card.ICardSettlement? settlement = null,
    Domain.Card.ICardRefunds? refunds = null,
    IBookingCancellationOutbox? outbox = null,
    IBookingTerminatorRepository? terminator = null
  )
  {
    var repo = new FakeBookingRepository(booking);
    var wallet = new FakeWalletRepository(walletInsufficient);
    var txn = new FakeTransactionRepository();
    var service = new BookingService(
      repo,
      new FakeStorage(),
      wallet,
      txn,
      new PassThroughTransactionManager(),
      new TransactionGenerator(),
      new HalfFeeCalculator(),
      terminator ?? new FakeTerminator(),
      new FakeCdc(),
      new FakeNotifier(),
      new FakePrioritySettingsRepository(settings),
      new FakePriorityAccessRepository(allowlisted),
      new FakeUserRepository(user),
      NullLogger<BookingService>.Instance,
      settlement: settlement,
      cardRefunds: refunds,
      cancellations: outbox
    );
    return (service, repo, wallet, txn);
  }

  private static Booking BookingWith(
    BookStatus status,
    bool priority = false,
    decimal? priorityFee = null
  )
  {
    var id = Guid.NewGuid();
    return new Booking
    {
      Principal = new BookingPrincipal
      {
        Id = id,
        UserId = "user-1",
        CreatedAt = DateTime.UtcNow,
        Record = new BookingRecord
        {
          Date = new DateOnly(2026, 7, 15),
          Time = new TimeOnly(8, 30),
          Direction = TrainDirection.JToW,
          Passenger = new PassengerRecord
          {
            FullName = "Test Passenger",
            Gender = PassengerGender.M,
            PassportExpiry = new DateOnly(2030, 1, 1),
            PassportNumber = "P1234567",
          },
        },
        Status = new BookingStatus { Status = status, CompletedAt = null },
        Complete = new BookingComplete
        {
          Ticket = null,
          BookingNumber = null,
          TicketNumber = null,
        },
        Priority = priority,
        PriorityFee = priorityFee,
      },
      User = new UserPrincipal
      {
        Id = "user-1",
        Record = new UserRecord { Username = "tester" },
      },
      Transaction = new TransactionPrincipal
      {
        Id = Guid.NewGuid(),
        CreatedAt = DateTime.UtcNow,
        Record = new TransactionRecord
        {
          Name = "Purchased Booking Service",
          Description = "test",
          Type = TransactionType.BookingRequest,
          Amount = Cost,
          From = Accounts.Usable.DisplayName,
          To = Accounts.BookingReserve.DisplayName,
        },
      },
      Wallet = new WalletPrincipal
      {
        Id = Guid.NewGuid(),
        UserId = "user-1",
        Record = new WalletRecord
        {
          Usable = 100m,
          WithdrawReserve = 0m,
          BookingReserve = Cost,
        },
      },
    };
  }

  // ---- policy helpers (the unified system: one ordered rule list) ----

  private static PriorityPolicyRecord Allow(
    decimal fee = Fee,
    PriorityFeeKind kind = PriorityFeeKind.Flat,
    Domain.Discount.DiscountTarget? target = null,
    int? slotCap = null,
    TimeOnly? winStart = null,
    TimeOnly? winEnd = null,
    decimal? minHours = null,
    decimal? maxHours = null,
    string name = "allow"
  ) =>
    new()
    {
      Name = name,
      Allow = true,
      Target = target,
      FeeKind = kind,
      FeeValue = fee,
      SlotCap = slotCap,
      WindowStartSgt = winStart,
      WindowEndSgt = winEnd,
      MinHoursToDeparture = minHours,
      MaxHoursToDeparture = maxHours,
    };

  private static PrioritySettingsRecord Rules(params PriorityPolicyRecord[] policies) =>
    new() { Policies = policies };

  // ---- Prioritize ----

  [Fact]
  public async Task Prioritize_pending_eligible_collects_fee_and_books_the_ledger()
  {
    var b = BookingWith(BookStatus.Pending);
    var (service, repo, wallet, txn) = Make(b, Rules(Allow()));

    var result = await service.Prioritize("user-1", b.Principal.Id);

    result.IsSuccess().Should().BeTrue();
    wallet.CollectCalls.Should().Be(1);
    wallet.LastCollectAmount.Should().Be(Fee);
    txn.Records.Should().ContainSingle();
    txn.Records[0].Type.Should().Be(TransactionType.PriorityFee);
    txn.Records[0].Amount.Should().Be(Fee);
    txn.Records[0].From.Should().Be(Accounts.Usable.DisplayName);
    txn.Records[0].To.Should().Be(Accounts.PriorityFee.DisplayName);
    repo.PrioritizeCalls.Should().Be(1);
    repo.LastPrioritizeFee.Should().Be(Fee, "the charged fee is snapshotted for the refund path");
    result.SuccessOrDefault()!.Priority.Should().BeTrue();
  }

  // ---- CARD-V1 WP7: refund to the card after KTMB confirms ----

  private sealed class FakeRefunds : Domain.Card.ICardRefunds
  {
    public readonly List<string> Calls = [];
    public decimal? DueAmount;
    public bool Captured = true;
    public Domain.Card.CardRefund? Row;

    // a database that refuses the per-user lock (40001) this many times before it lets the write through
    public int RefuseDueTimes;

    private Domain.Card.CardRefund Make(Guid bookingId, decimal amount, Domain.Card.CardRefundStatus st) =>
      new()
      {
        Id = Guid.NewGuid(), CardChargeId = Guid.NewGuid(), BookingId = bookingId, UserId = "user-1",
        Amount = amount, Status = st, IntentId = "int_1",
      };

    public Task<Result<Domain.Card.CardRefund?>> RecordDue(Guid bookingId, decimal amount)
    {
      this.Calls.Add("due");
      if (this.RefuseDueTimes-- > 0)
        return Task.FromResult((Result<Domain.Card.CardRefund?>)new SerializationRefused());
      this.DueAmount = amount;
      this.Row = this.Captured ? this.Make(bookingId, amount, Domain.Card.CardRefundStatus.Due) : null;
      return Task.FromResult(this.Row.ToResult());
    }

    public string? AttemptSeen;

    public Task<Result<Domain.Card.CardRefund?>> StartRequest(Guid bookingId, string attemptId)
    {
      this.Calls.Add("start");
      this.AttemptSeen = attemptId;
      if (this.Row is not { Status: Domain.Card.CardRefundStatus.Due })
        return Task.FromResult(((Domain.Card.CardRefund?)null).ToResult());
      this.Row = this.Row with { Status = Domain.Card.CardRefundStatus.Requested };
      return Task.FromResult(this.Row.ToResult());
    }

    public Task Send(Domain.Card.CardRefund refund)
    {
      this.Calls.Add("send");
      return Task.CompletedTask;
    }

    public Task<Domain.Card.RefundEventResult> OnEvent(string requestId, string? gatewayRefundId, string status) =>
      Task.FromResult(Domain.Card.RefundEventResult.Ignored);

    public Task<Result<Domain.Card.CardRefund?>> ForBooking(Guid bookingId) => Task.FromResult(this.Row.ToResult());

    public Task<int> RetryOpen(DateTime olderThan, int limit = 50) => Task.FromResult(0);

    public Task<Result<Domain.Card.CardRefundStatus?>> AdminRetry(Guid id) =>
      Task.FromResult(((Domain.Card.CardRefundStatus?)Domain.Card.CardRefundStatus.Requested).ToResult());

    public Task<Result<IReadOnlyList<Domain.Card.CardRefund>>> List(Domain.Card.CardRefundStatus status, int limit) =>
      throw new NotImplementedException();

    public Task NotifyTerminated(Booking booking, Domain.Card.CardRefund refund)
    {
      this.Calls.Add("notify");
      return Task.CompletedTask;
    }
  }

  [Fact]
  public async Task Terminating_a_card_booking_records_total_minus_fee_due_and_moves_no_wallet_money()
  {
    var b = AsCard(BookingWith(BookStatus.Completed));
    var fr = new FakeRefunds();
    var (service, repo, wallet, txn) = Make(b, refunds: fr);

    var r = await service.Terminate("user-1", b.Principal.Id, new DateTime(2020, 1, 1));

    r.IsSuccess().Should().BeTrue(r.FailureOrDefault()?.ToString());
    fr.Calls.Should().Equal("due", "notify");
    fr.DueAmount.Should().Be(b.Transaction.Record.Amount - b.Transaction.Record.Amount / 2m, "the test fee engine takes half");
    wallet.DepositCalls.Should().Be(0);
    txn.Records.Should().BeEmpty();
    repo.StatusWrites.Should().NotBeEmpty();
  }

  private sealed class SerializationRefused : System.Data.Common.DbException
  {
    public override string? SqlState => "40001";
  }

  [Fact]
  public async Task A_serialization_failure_while_terminating_a_card_booking_is_retried_not_surfaced()
  {
    var b = AsCard(BookingWith(BookStatus.Completed));
    var fr = new FakeRefunds { RefuseDueTimes = 2 };
    var (service, repo, _, _) = Make(b, refunds: fr);

    var r = await service.Terminate("user-1", b.Principal.Id, new DateTime(2020, 1, 1));

    r.IsSuccess().Should().BeTrue(r.FailureOrDefault()?.ToString());
    fr.Calls.Count(c => c == "due").Should().Be(3, "two refusals, then the fresh snapshot decides");
    repo.StatusWrites.Should().NotBeEmpty();
  }

  [Fact]
  public async Task A_termination_that_stays_refused_is_a_retryable_503_never_the_raw_database_error()
  {
    var b = AsCard(BookingWith(BookStatus.Completed));
    var fr = new FakeRefunds { RefuseDueTimes = 100 };
    var (service, repo, _, _) = Make(b, refunds: fr);

    var r = await service.Terminate("user-1", b.Principal.Id, new DateTime(2020, 1, 1));

    var e = r.FailureOrDefault().Should().BeOfType<Domain.Card.CardOperationException>().Subject;
    e.Kind.Should().Be(Domain.Card.CardFailureKind.Unavailable);
    repo.StatusWrites.Should().BeEmpty();
  }

  [Fact]
  public async Task Terminating_a_card_booking_whose_payment_is_not_captured_is_refused_and_changes_nothing()
  {
    var b = AsCard(BookingWith(BookStatus.Completed));
    var fr = new FakeRefunds { Captured = false };
    var (service, repo, wallet, txn) = Make(b, refunds: fr);

    var r = await service.Terminate("user-1", b.Principal.Id, new DateTime(2020, 1, 1));

    r.FailureOrDefault().Should().BeOfType<InvalidBookingOperationException>();
    repo.StatusWrites.Should().BeEmpty("the rollback keeps the booking Completed");
    wallet.DepositCalls.Should().Be(0);
    txn.Records.Should().BeEmpty();
  }

  [Fact]
  public async Task A_wallet_termination_never_touches_the_card_refunds()
  {
    var b = BookingWith(BookStatus.Completed);
    var fr = new FakeRefunds();
    var (service, _, wallet, _) = Make(b, refunds: fr);

    (await service.Terminate("user-1", b.Principal.Id, new DateTime(2020, 1, 1))).IsSuccess().Should().BeTrue();

    fr.Calls.Should().BeEmpty();
    wallet.DepositCalls.Should().Be(1);
  }

  [Fact]
  public async Task A_refund_policy_quote_never_makes_a_card_refund_payable()
  {
    var b = AsCard(BookingWith(BookStatus.Terminated));
    var fr = new FakeRefunds();
    await fr.RecordDue(b.Principal.Id, 18m);
    fr.Calls.Clear();
    var (service, _, _, _) = Make(b, refunds: fr);

    var r = await service.RecordKtmbRefund(b.Principal.Id, new BookingKtmbRefund { Amount = 20m, Currency = "SGD" });

    r.IsSuccess().Should().BeTrue(r.FailureOrDefault()?.ToString());
    fr.Calls.Should().BeEmpty("a quote / backfill is not proof that KTMB cancelled the ticket");
    fr.Row!.Status.Should().Be(Domain.Card.CardRefundStatus.Due);
  }

  [Fact]
  public async Task KTMB_confirming_the_cancellation_requests_the_card_refund_in_the_transaction_and_sends_it_after()
  {
    var b = AsCard(BookingWith(BookStatus.Terminated));
    var fr = new FakeRefunds();
    await fr.RecordDue(b.Principal.Id, 18m);
    fr.Calls.Clear();
    var (service, _, _, _) = Make(b, refunds: fr);

    var r = await service.ConfirmKtmbCancellation(b.Principal.Id, "run-1");

    r.IsSuccess().Should().BeTrue(r.FailureOrDefault()?.ToString());
    r.SuccessOrDefault()!.RefundStatus.Should().Be("Requested");
    fr.Calls.Should().Equal("start", "send");
    fr.AttemptSeen.Should().Be("run-1");
  }

  [Fact]
  public async Task Confirming_twice_changes_and_sends_nothing_the_second_time()
  {
    var b = AsCard(BookingWith(BookStatus.Terminated));
    var fr = new FakeRefunds();
    await fr.RecordDue(b.Principal.Id, 18m);
    var (service, _, _, _) = Make(b, refunds: fr);
    (await service.ConfirmKtmbCancellation(b.Principal.Id, "run-1")).IsSuccess().Should().BeTrue();
    fr.Calls.Clear();

    var again = await service.ConfirmKtmbCancellation(b.Principal.Id, "run-2");

    again.IsSuccess().Should().BeTrue();
    again.SuccessOrDefault()!.RefundStatus.Should().Be("Requested");
    fr.Calls.Should().Equal("start");
  }

  [Fact]
  public async Task Confirming_a_booking_that_is_not_terminated_is_refused_and_moves_nothing()
  {
    var b = AsCard(BookingWith(BookStatus.Completed));
    var fr = new FakeRefunds();
    var (service, _, _, _) = Make(b, refunds: fr);

    var r = await service.ConfirmKtmbCancellation(b.Principal.Id, "run-1");

    var e = r.FailureOrDefault().Should().BeOfType<Domain.Card.CardOperationException>().Subject;
    e.Kind.Should().Be(Domain.Card.CardFailureKind.Conflict, "a retryable 409 for tin, not a permanent 400");
    e.Code.Should().Be(Domain.Card.CardCodes.BookingNotTerminated);
    fr.Calls.Should().BeEmpty();
  }

  [Fact]
  public async Task Confirming_an_unknown_booking_is_a_404_problem_with_its_own_code()
  {
    var fr = new FakeRefunds();
    var (service, _, _, _) = Make(null, refunds: fr);

    var r = await service.ConfirmKtmbCancellation(Guid.NewGuid(), "run-1");

    var e = r.FailureOrDefault().Should().BeOfType<Domain.Card.CardOperationException>().Subject;
    e.Kind.Should().Be(Domain.Card.CardFailureKind.NotFound);
    e.Code.Should().Be(Domain.Card.CardCodes.BookingNotFound, "distinguishable from a missing route");
  }

  [Fact]
  public async Task KTMB_confirming_a_wallet_booking_sends_no_card_refund()
  {
    var b = BookingWith(BookStatus.Terminated);
    var fr = new FakeRefunds();
    var (service, _, _, _) = Make(b, refunds: fr);

    var r = await service.ConfirmKtmbCancellation(b.Principal.Id, "run-1");

    r.IsSuccess().Should().BeTrue();
    r.SuccessOrDefault()!.RefundStatus.Should().BeNull();
    fr.Calls.Should().BeEmpty();
  }

  // ---- server-side fee guard: the fee the customer approved must be the fee the server takes ----

  [Fact]
  public async Task Prioritize_with_the_approved_fee_succeeds()
  {
    var b = BookingWith(BookStatus.Pending);
    var (service, repo, wallet, _) = Make(b, Rules(Allow()));

    var result = await service.Prioritize("user-1", b.Principal.Id, expectedPriorityFee: "10");

    result.IsSuccess().Should().BeTrue();
    wallet.CollectCalls.Should().Be(1);
    repo.PrioritizeCalls.Should().Be(1);
  }

  [Fact]
  public async Task A_free_boost_the_customer_approved_for_0_stays_free()
  {
    var b = BookingWith(BookStatus.Pending);
    var (service, repo, wallet, txn) = Make(b, Rules(Allow(fee: 0m)));

    var result = await service.Prioritize("user-1", b.Principal.Id, expectedPriorityFee: "0");

    result.IsSuccess().Should().BeTrue();
    wallet.CollectCalls.Should().Be(0);
    txn.Records.Should().BeEmpty();
    repo.LastPrioritizeFee.Should().BeNull();
  }

  [Theory]
  [InlineData("0", "10")]
  [InlineData("5", "10")]
  [InlineData("12", "10")]
  public async Task A_fee_different_from_the_approved_one_is_refused_before_anything_is_charged(string approved, string actual)
  {
    var b = BookingWith(BookStatus.Pending);
    var (service, repo, wallet, txn) = Make(b, Rules(Allow()));

    var result = await service.Prioritize("user-1", b.Principal.Id, expectedPriorityFee: approved);

    var error = result.FailureOrDefault().Should().BeOfType<BookingPriceChangedException>().Subject;
    error.Expected.Should().Be(approved);
    error.Actual.Should().Be(actual);
    wallet.CollectCalls.Should().Be(0);
    txn.Records.Should().BeEmpty();
    repo.PrioritizeCalls.Should().Be(0, "the booking is not flagged and no fee is snapshotted");
  }

  [Fact]
  public async Task A_free_boost_that_turned_paid_is_refused_for_a_card_booking_too()
  {
    var b = BookingWith(BookStatus.Pending);
    b = b with { Principal = b.Principal with { PaymentMethod = PaymentMethod.Card } };
    var (service, repo, wallet, _) = Make(b, Rules(Allow(fee: 3m)));

    var result = await service.Prioritize("user-1", b.Principal.Id, expectedPriorityFee: "0");

    result.FailureOrDefault().Should().BeOfType<BookingPriceChangedException>();
    repo.PrioritizeCalls.Should().Be(0, "no fee is snapshotted, so the card charge cannot grow unseen");
    wallet.CollectCalls.Should().Be(0);
  }

  [Fact]
  public async Task A_card_boost_with_the_approved_fee_snapshots_exactly_that_fee()
  {
    var b = BookingWith(BookStatus.Pending);
    b = b with { Principal = b.Principal with { PaymentMethod = PaymentMethod.Card } };
    var (service, repo, wallet, _) = Make(b, Rules(Allow(fee: 3m)));

    (await service.Prioritize("user-1", b.Principal.Id, expectedPriorityFee: "3")).IsSuccess().Should().BeTrue();

    repo.LastPrioritizeFee.Should().Be(3m);
    wallet.CollectCalls.Should().Be(0);
  }

  [Fact]
  public async Task Without_an_expected_fee_the_old_behaviour_is_unchanged()
  {
    var b = BookingWith(BookStatus.Pending);
    var (service, repo, _, _) = Make(b, Rules(Allow(fee: 3m)));

    (await service.Prioritize("user-1", b.Principal.Id)).IsSuccess().Should().BeTrue();
    repo.LastPrioritizeFee.Should().Be(3m);
  }

  // ---- CARD-V1 WP6: capture on complete, void on every exit without a ticket ----

  private sealed class FakeSettlement : Domain.Card.ICardSettlement
  {
    public readonly List<string> Calls = [];
    public bool HasCharge = true;

    public Guid? SeenAttempt;

    // a database that refuses the completion claim (40001) this many times
    public int RefuseBegin;

    public Task<Result<Domain.Card.CompletionClaim>> BeginCompletion(Guid bookingId, Guid? attemptId)
    {
      this.Calls.Add("begin");
      if (this.RefuseBegin-- > 0)
        return Task.FromResult((Result<Domain.Card.CompletionClaim>)new SerializationRefused());
      this.SeenAttempt = attemptId;
      Domain.Card.CardCharge? c = this.HasCharge
        ? new Domain.Card.CardCharge
        {
          Id = Guid.NewGuid(),
          BookingId = bookingId,
          SavedCardId = Guid.NewGuid(),
          UserId = "user-1",
          Amount = 1m,
          State = Domain.Card.CardChargeState.Capturing,
          CreatedAt = DateTime.UtcNow,
          UpdatedAt = DateTime.UtcNow,
        }
        : null;
      return Task.FromResult(new Domain.Card.CompletionClaim { Capture = c }.ToResult());
    }

    public Task Capture(Domain.Card.CardCharge charge)
    {
      this.Calls.Add("capture");
      return Task.CompletedTask;
    }

    public bool HasVoidable = true;

    public Task<Result<Domain.Card.CardCharge?>> BeginVoid(Guid bookingId)
    {
      this.Calls.Add("beginvoid");
      Domain.Card.CardCharge? c = this.HasVoidable
        ? new Domain.Card.CardCharge
        {
          Id = Guid.NewGuid(), BookingId = bookingId, SavedCardId = Guid.NewGuid(), UserId = "user-1", Amount = 1m,
          State = Domain.Card.CardChargeState.Voiding, IntentId = "int_1", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        }
        : null;
      return Task.FromResult(c.ToResult());
    }

    public Task Void(Domain.Card.CardCharge claimed)
    {
      this.Calls.Add("void");
      return Task.CompletedTask;
    }

    public Task<int> RetryVoids(DateTime olderThan, int limit = 50, CancellationToken ct = default) => Task.FromResult(0);
    public Task<Result<Domain.Card.CardCharge?>> CurrentAttempt(Guid bookingId) => Task.FromResult(((Domain.Card.CardCharge?)null).ToResult());


    public Task<int> RetryReleases(DateTime olderThan, int limit = 50, CancellationToken ct = default) => Task.FromResult(0);

    public Task<Result<bool>> AdminResolve(Guid chargeId) => Task.FromResult(true.ToResult());

    public Task OnChargeEvent(string requestId) => Task.CompletedTask;

    public Task<int> RetryCaptures(DateTime olderThan, int limit = 50, CancellationToken ct = default) => Task.FromResult(0);

    public Task<Result<bool>> AdminVoid(Guid chargeId) => Task.FromResult(true.ToResult());
  }

  [Fact]
  public async Task Completing_a_card_booking_starts_the_capture_in_the_transaction_and_captures_after_it_without_touching_the_wallet()
  {
    var b = AsCard(BookingWith(BookStatus.Buying));
    var st = new FakeSettlement();
    var (service, repo, wallet, txn) = Make(b, settlement: st);

    var r = await service.Complete(b.Principal.Id, "BN", "TN", new MemoryStream());

    r.IsSuccess().Should().BeTrue(r.FailureOrDefault()?.ToString());
    st.Calls.Should().Equal("begin", "capture");
    wallet.BookEndCalls.Should().Be(0);
    txn.Records.Should().BeEmpty("a card booking writes no wallet ledger row");
    repo.StatusWrites.Should().NotBeEmpty();
  }

  [Fact]
  public async Task A_card_booking_without_an_authorised_charge_still_completes_and_captures_nothing()
  {
    var b = AsCard(BookingWith(BookStatus.Buying));
    var st = new FakeSettlement { HasCharge = false };
    var (service, _, _, _) = Make(b, settlement: st);

    var r = await service.Complete(b.Principal.Id, "BN", "TN", new MemoryStream());

    r.IsSuccess().Should().BeTrue("the ticket is delivered either way");
    st.Calls.Should().Equal("begin");
  }

  [Fact]
  public async Task Completing_a_wallet_booking_never_touches_the_card_settlement()
  {
    var b = BookingWith(BookStatus.Buying);
    var st = new FakeSettlement();
    var (service, _, wallet, _) = Make(b, settlement: st);

    (await service.Complete(b.Principal.Id, "BN", "TN", new MemoryStream())).IsSuccess().Should().BeTrue();

    st.Calls.Should().BeEmpty();
    wallet.BookEndCalls.Should().Be(1);
  }

  [Fact]
  public async Task A_wallet_completion_that_hits_a_40001_is_retried_on_a_fresh_snapshot()
  {
    var b = BookingWith(BookStatus.Buying);
    var (service, _, wallet, _) = Make(b);
    wallet.RefuseBookEnd = 2;

    var r = await service.Complete(b.Principal.Id, "BN", "TN", new MemoryStream());

    r.IsSuccess().Should().BeTrue(r.FailureOrDefault()?.ToString());
    wallet.BookEndCalls.Should().Be(3, "two refusals, then the fresh snapshot completes it");
  }

  [Fact]
  public async Task A_card_completion_that_hits_a_40001_is_never_rerun_because_a_revert_may_have_won_the_authorisation()
  {
    var b = AsCard(BookingWith(BookStatus.Buying));
    var st = new FakeSettlement { RefuseBegin = 1 };
    var (service, _, _, _) = Make(b, settlement: st);

    var r = await service.Complete(b.Principal.Id, "BN", "TN", new MemoryStream());

    r.IsFailure().Should().BeTrue();
    st.Calls.Should().Equal("begin");
  }

  public static TheoryData<string, BookStatus> Exits =>
    new()
    {
      { "Revert", BookStatus.Buying },
      { "RecoverRevert", BookStatus.Recovering },
      { "Cancel", BookStatus.Pending },
      { "Duplicate", BookStatus.Recovering },
      { "Refund", BookStatus.Pending },
    };

  [Theory]
  [MemberData(nameof(Exits))]
  public async Task Every_exit_without_a_ticket_releases_the_card_hold_after_the_commit_and_moves_no_wallet_money(string op, BookStatus from)
  {
    var b = AsCard(BookingWith(from));
    var st = new FakeSettlement();
    var (service, repo, wallet, txn) = Make(b, settlement: st);
    var id = b.Principal.Id;

    var failure = op switch
    {
      "Revert" => (await service.Revert(id, true)).FailureOrDefault(),
      "RecoverRevert" => (await service.RecoverRevert(id, new RecoveryPolicy { MaxRetries = 5, MaxWindow = TimeSpan.FromDays(365), MinDepartureLead = TimeSpan.FromDays(-3650) })).FailureOrDefault(),
      "Cancel" => (await service.Cancel(null, id)).FailureOrDefault(),
      "Duplicate" => (await service.Duplicate(id)).FailureOrDefault(),
      _ => (await service.Refund(id)).FailureOrDefault(),
    };

    failure.Should().BeNull();
    st.Calls.Should().Equal("beginvoid", "void");
    wallet.BookEndCalls.Should().Be(0);
    wallet.DepositCalls.Should().Be(0);
    txn.Records.Should().BeEmpty();
    repo.StatusWrites.Should().NotBeEmpty();
  }

  [Fact]
  public async Task A_refused_exit_releases_nothing()
  {
    var b = AsCard(BookingWith(BookStatus.Completed));
    var st = new FakeSettlement();
    var (service, _, _, _) = Make(b, settlement: st);

    (await service.Revert(b.Principal.Id, true)).IsFailure().Should().BeTrue();

    st.Calls.Should().BeEmpty();
  }

  // ---- CARD-V1 WP5: a card booking never moves wallet money ----

  private static Booking AsCard(Booking b) =>
    b with { Principal = b.Principal with { PaymentMethod = PaymentMethod.Card } };

  [Fact]
  public async Task Prioritize_card_booking_never_debits_the_wallet_and_snapshots_the_fee()
  {
    var b = AsCard(BookingWith(BookStatus.Pending));
    var (service, repo, wallet, txn) = Make(b, Rules(Allow()));

    var result = await service.Prioritize("user-1", b.Principal.Id, expectedPriorityFee: "10");

    result.IsSuccess().Should().BeTrue();
    wallet.CollectCalls.Should().Be(0, "the priority fee is charged to the card with the seat");
    txn.Records.Should().BeEmpty();
    repo.PrioritizeCalls.Should().Be(1);
    repo.LastPrioritizeFee.Should().Be(Fee, "the fee is snapshotted so the seat charge includes it");
  }

  [Fact]
  public async Task A_paid_boost_of_a_card_booking_without_the_approved_fee_is_refused_before_anything_is_written()
  {
    var b = AsCard(BookingWith(BookStatus.Pending));
    var (service, repo, wallet, _) = Make(b, Rules(Allow()));

    var result = await service.Prioritize("user-1", b.Principal.Id);

    result.FailureOrDefault().Should().BeOfType<BookingPriceChangedException>().Which.Actual.Should().Be("10");
    repo.PrioritizeCalls.Should().Be(0);
    wallet.CollectCalls.Should().Be(0);
  }

  [Fact]
  public async Task A_free_boost_of_a_card_booking_still_needs_no_approved_fee()
  {
    var b = AsCard(BookingWith(BookStatus.Pending));
    var (service, repo, _, _) = Make(b, Rules(Allow(fee: 0m)));

    (await service.Prioritize("user-1", b.Principal.Id)).IsSuccess().Should().BeTrue();
    repo.PrioritizeCalls.Should().Be(1);
  }

  [Fact]
  public async Task Cancel_queued_card_booking_moves_no_money_and_refunds_nothing()
  {
    var b = AsCard(BookingWith(BookStatus.Pending, priority: true, priorityFee: 5m));
    var (service, repo, wallet, txn) = Make(b);

    var result = await service.Cancel("user-1", b.Principal.Id);

    result.IsSuccess().Should().BeTrue();
    repo.StatusWrites.Should().ContainSingle().Which.Status.Should().Be(BookStatus.Cancelled);
    wallet.BookEndCalls.Should().Be(0, "a queued card booking was never charged (D7)");
    wallet.DepositCalls.Should().Be(0, "no priority-fee refund either");
    txn.Records.Should().BeEmpty();
  }

  [Fact]
  public async Task Cancel_wallet_booking_still_releases_the_reserve()
  {
    var b = BookingWith(BookStatus.Pending);
    var (service, _, wallet, txn) = Make(b);

    (await service.Cancel("user-1", b.Principal.Id)).IsSuccess().Should().BeTrue();

    wallet.BookEndCalls.Should().Be(1);
    txn.Records.Should().ContainSingle();
  }

  public static TheoryData<string> Settling_transitions_refuse_a_card_booking_until_capture_and_refund_landData =>
    new()
    {
      { "Terminate" },
      { "CompleteNoCollect" },
    };

  [Theory]
  [MemberData(nameof(Settling_transitions_refuse_a_card_booking_until_capture_and_refund_landData))]
  public async Task Settling_transitions_refuse_a_card_booking_until_capture_and_refund_land(string op)
  {
    var b = AsCard(BookingWith(BookStatus.Recovering));
    var (service, repo, wallet, txn) = Make(b);
    var id = b.Principal.Id;

    Result<object?> r = op switch
    {
      "Terminate" => (await service.Terminate("user-1", id, DateTime.UtcNow)).Then(x => (object?)x, Errors.MapNone),
      _ => (await service.CompleteNoCollect(id, "BN", "TN", new MemoryStream())).Then(x => (object?)x, Errors.MapNone),
    };

    r.FailureOrDefault().Should().BeOfType<InvalidBookingOperationException>();
    repo.StatusWrites.Should().BeEmpty();
    wallet.BookEndCalls.Should().Be(0);
    wallet.DepositCalls.Should().Be(0);
    txn.Records.Should().BeEmpty();
  }

  // CARD-V1: with the wallet off, a PAID boost (a wallet debit) is refused for
  // non-admin callers; a free boost and the admin path are unaffected
  [Fact]
  public async Task Paid_boost_with_the_wallet_debit_disallowed_is_refused_and_moves_no_money()
  {
    var b = BookingWith(BookStatus.Pending);
    var (service, repo, wallet, txn) = Make(b, Rules(Allow()));

    var result = await service.Prioritize("user-1", b.Principal.Id, allowWalletDebit: false);

    result.IsFailure().Should().BeTrue();
    result.FailureOrDefault().Should().BeOfType<NotFoundException>().Which.Message.Should().Be("Feature disabled");
    wallet.CollectCalls.Should().Be(0);
    txn.Records.Should().BeEmpty();
    repo.PrioritizeCalls.Should().Be(0);
  }

  [Fact]
  public async Task Free_boost_still_works_with_the_wallet_debit_disallowed()
  {
    var b = BookingWith(BookStatus.Pending);
    var (service, repo, wallet, txn) = Make(b, Rules(Allow(fee: 0m)));

    var result = await service.Prioritize("user-1", b.Principal.Id, allowWalletDebit: false);

    result.IsSuccess().Should().BeTrue();
    wallet.CollectCalls.Should().Be(0);
    txn.Records.Should().BeEmpty();
    repo.PrioritizeCalls.Should().Be(1);
  }

  [Fact]
  public async Task Paid_boost_with_the_wallet_debit_allowed_still_collects()
  {
    var b = BookingWith(BookStatus.Pending);
    var (service, _, wallet, _) = Make(b, Rules(Allow()));

    var result = await service.Prioritize("user-1", b.Principal.Id, allowWalletDebit: true);

    result.IsSuccess().Should().BeTrue();
    wallet.CollectCalls.Should().Be(1);
  }

  [Fact]
  public async Task Self_boost_is_never_attributed_to_a_granter()
  {
    var b = BookingWith(BookStatus.Pending);
    var (service, repo, _, _) = Make(b, Rules(Allow()));

    // the caller IS the owner — no admin attribution
    var result = await service.Prioritize("user-1", b.Principal.Id, callerSub: "user-1");

    result.IsSuccess().Should().BeTrue();
    repo.LastGrantedBy.Should().BeNull();
  }

  [Fact]
  public async Task Admin_boosting_someone_elses_booking_is_attributed()
  {
    var b = BookingWith(BookStatus.Pending);
    var (service, repo, _, _) = Make(b, Rules(Allow()));

    // an admin (userId = null bypasses ownership) boosts user-1's booking
    var result = await service.Prioritize(null, b.Principal.Id, callerSub: "admin-9");

    result.IsSuccess().Should().BeTrue();
    repo.LastGrantedBy.Should().Be("admin-9");
  }

  [Fact]
  public async Task Legacy_callers_without_a_sub_stay_unattributed()
  {
    var b = BookingWith(BookStatus.Pending);
    var (service, repo, _, _) = Make(b, Rules(Allow()));

    var result = await service.Prioritize("user-1", b.Principal.Id);

    result.IsSuccess().Should().BeTrue();
    repo.LastGrantedBy.Should().BeNull();
  }

  public static TheoryData<BookStatus> Prioritize_non_pending_is_rejected_and_moves_no_moneyData =>
    new()
    {
      { BookStatus.Buying },
      { BookStatus.Completed },
      { BookStatus.Cancelled },
      { BookStatus.Refunded },
      { BookStatus.Terminated },
      { BookStatus.Recovering },
      { BookStatus.Duplicate },
      { BookStatus.RequireManualIntervention },
    };

  [Theory]
  [MemberData(nameof(Prioritize_non_pending_is_rejected_and_moves_no_moneyData))]
  public async Task Prioritize_non_pending_is_rejected_and_moves_no_money(BookStatus status)
  {
    var b = BookingWith(status);
    var (service, repo, wallet, txn) = Make(b, Rules(Allow()));

    var result = await service.Prioritize("user-1", b.Principal.Id);

    result.IsSuccess().Should().BeFalse($"a '{status}' booking must not be prioritized");
    result.FailureOrDefault().Should().BeOfType<InvalidBookingOperationException>();
    wallet.CollectCalls.Should().Be(0);
    txn.Records.Should().BeEmpty();
    repo.PrioritizeCalls.Should().Be(0);
  }

  [Fact]
  public async Task Prioritize_already_priority_is_rejected_and_never_double_charges()
  {
    var b = BookingWith(BookStatus.Pending, priority: true, priorityFee: Fee);
    var (service, repo, wallet, txn) = Make(b, Rules(Allow()));

    var result = await service.Prioritize("user-1", b.Principal.Id);

    result.IsSuccess().Should().BeFalse();
    result.FailureOrDefault().Should().BeOfType<InvalidBookingOperationException>();
    wallet.CollectCalls.Should().Be(0);
    txn.Records.Should().BeEmpty();
    repo.PrioritizeCalls.Should().Be(0);
  }

  [Fact]
  public async Task Prioritize_ineligible_owner_is_rejected_and_moves_no_money()
  {
    var b = BookingWith(BookStatus.Pending);
    var (service, repo, wallet, txn) = Make(b);

    var result = await service.Prioritize("user-1", b.Principal.Id);

    result.IsSuccess().Should().BeFalse("neither allowlisted nor allow-all");
    result.FailureOrDefault().Should().BeOfType<InvalidBookingOperationException>();
    wallet.CollectCalls.Should().Be(0);
    txn.Records.Should().BeEmpty();
    repo.PrioritizeCalls.Should().Be(0);
  }

  [Fact]
  public async Task Prioritize_allowed_via_allow_all()
  {
    var b = BookingWith(BookStatus.Pending);
    var settings = Rules(Allow());
    var (service, repo, wallet, _) = Make(b, settings);

    var result = await service.Prioritize("user-1", b.Principal.Id);

    result.IsSuccess().Should().BeTrue();
    wallet.CollectCalls.Should().Be(1);
    repo.PrioritizeCalls.Should().Be(1);
  }

  [Fact]
  public async Task Prioritize_full_slot_cap_is_rejected_and_moves_no_money()
  {
    var b = BookingWith(BookStatus.Pending);
    var settings = Rules(Allow(slotCap: 2));
    var (service, repo, wallet, txn) = Make(b, settings);
    repo.SlotPriorityCount = 2;

    var result = await service.Prioritize("user-1", b.Principal.Id);

    result.IsSuccess().Should().BeFalse("the timeslot's priority queue is full");
    wallet.CollectCalls.Should().Be(0);
    txn.Records.Should().BeEmpty();
    repo.PrioritizeCalls.Should().Be(0);
  }

  [Fact]
  public async Task Prioritize_under_the_slot_cap_succeeds()
  {
    var b = BookingWith(BookStatus.Pending);
    var settings = Rules(Allow(slotCap: 2));
    var (service, repo, wallet, _) = Make(b, settings);
    repo.SlotPriorityCount = 1;

    var result = await service.Prioritize("user-1", b.Principal.Id);

    result.IsSuccess().Should().BeTrue();
    wallet.CollectCalls.Should().Be(1);
    repo.PrioritizeCalls.Should().Be(1);
  }

  [Fact]
  public async Task Prioritize_uncapped_ignores_the_slot_count()
  {
    var b = BookingWith(BookStatus.Pending);
    var settings = Rules(Allow(slotCap: null));
    var (service, repo, _, _) = Make(b, settings);
    repo.SlotPriorityCount = 500;

    var result = await service.Prioritize("user-1", b.Principal.Id);

    result.IsSuccess().Should().BeTrue();
    repo.PrioritizeCalls.Should().Be(1);
  }

  [Fact]
  public async Task Prioritize_outside_the_window_is_rejected()
  {
    // pin a 1-hour window that deterministically excludes "now" regardless of
    // when the test runs: [now+1h, now+2h) in SGT (wrap-around is handled by
    // the rules, so crossing midnight is fine)
    var nowSgt = TimeOnly.FromDateTime(DateTime.UtcNow.AddHours(8));
    var b = BookingWith(BookStatus.Pending);
    var settings = Rules(Allow(winStart: nowSgt.AddHours(1), winEnd: nowSgt.AddHours(2)));
    var (service, _, wallet, txn) = Make(b, settings);

    var result = await service.Prioritize("user-1", b.Principal.Id);

    result.IsSuccess().Should().BeFalse("now is outside the configured window");
    wallet.CollectCalls.Should().Be(0);
    txn.Records.Should().BeEmpty();
  }

  [Fact]
  public void Equal_window_bounds_mean_all_day_not_never()
  {
    // an admin writing 00:00 -> 00:00 means "all day"; the strict half-open
    // reading would silently brick prioritization
    PriorityRules
      .WindowOpen(new TimeOnly(12, 0), new TimeOnly(12, 0), new TimeOnly(3, 33))
      .Should()
      .BeTrue();
    PriorityRules
      .WindowOpen(new TimeOnly(0, 0), new TimeOnly(0, 0), new TimeOnly(12, 0))
      .Should()
      .BeTrue();
  }

  [Fact]
  public async Task Prioritize_with_insufficient_balance_fails_and_never_flags_the_booking()
  {
    var b = BookingWith(BookStatus.Pending);
    var (service, repo, wallet, txn) = Make(b, Rules(Allow()), walletInsufficient: true);

    var result = await service.Prioritize("user-1", b.Principal.Id);

    result.IsSuccess().Should().BeFalse("the collect failed");
    wallet.CollectCalls.Should().Be(1);
    txn.Records.Should().BeEmpty("no ledger row without a successful collect");
    repo.PrioritizeCalls.Should().Be(0, "the booking must not be flagged priority unpaid");
  }

  [Fact]
  public async Task Prioritize_with_zero_fee_flags_without_wallet_or_ledger()
  {
    var b = BookingWith(BookStatus.Pending);
    var settings = Rules(Allow(fee: 0m));
    var (service, repo, wallet, txn) = Make(b, settings);

    var result = await service.Prioritize("user-1", b.Principal.Id);

    result.IsSuccess().Should().BeTrue();
    wallet.CollectCalls.Should().Be(0, "a zero fee moves no money");
    txn.Records.Should().BeEmpty("a 'SGD 0.00 charged' ledger row would be noise");
    repo.PrioritizeCalls.Should().Be(1);
    repo.LastPrioritizeFee.Should().BeNull("a zero fee IS free — nothing charged, nothing to refund");
  }

  [Fact]
  public async Task Prioritize_percent_fee_charges_share_of_the_ticket()
  {
    var b = BookingWith(BookStatus.Pending);
    // 25% of the SGD 16 ticket = SGD 4
    var settings = Rules(Allow(fee: 25m, kind: PriorityFeeKind.Percent));
    var (service, repo, wallet, txn) = Make(b, settings);

    var result = await service.Prioritize("user-1", b.Principal.Id);

    result.IsSuccess().Should().BeTrue();
    wallet.CollectCalls.Should().Be(1);
    wallet.LastCollectAmount.Should().Be(4m);
    txn.Records.Should().ContainSingle(r => r.Type == TransactionType.PriorityFee);
    txn.Records[0].Amount.Should().Be(4m);
    repo.LastPrioritizeFee.Should().Be(4m, "the concrete charged amount is snapshotted");
  }

  [Fact]
  public async Task Prioritize_with_no_policies_denies_everyone()
  {
    var b = BookingWith(BookStatus.Pending);
    var (service, repo, wallet, _) = Make(b, Rules());

    var result = await service.Prioritize("user-1", b.Principal.Id);

    result.IsSuccess().Should().BeFalse("an empty chain means nobody may prioritize");
    wallet.CollectCalls.Should().Be(0);
    repo.PrioritizeCalls.Should().Be(0);
  }

  [Fact]
  public async Task PriorityEligibility_reports_fee_and_defaults()
  {
    var (service, _, _, _) = Make(null, Rules(Allow()));

    var result = await service.PriorityEligibility("user-1");

    result.IsSuccess().Should().BeTrue();
    result.SuccessOrDefault().Eligible.Should().BeTrue();
    result.SuccessOrDefault().Fee.Should().Be(Fee, "the default fee is 10");
  }

  // ---- free boost (FreeTarget) ----

  private static Domain.Discount.DiscountTarget RoleTarget(string role) =>
    new()
    {
      MatchMode = Domain.Discount.DiscountMatchMode.Any,
      Matches = [new Domain.Discount.DiscountMatch
      {
        Type = Domain.Discount.DiscountMatchType.Role,
        Value = role,
      }],
    };

  [Fact]
  public async Task Prioritize_free_target_match_charges_nothing_and_snapshots_null()
  {
    var b = BookingWith(BookStatus.Pending);
    var settings = Rules(Allow(fee: 0m, target: RoleTarget("admin"), name: "free"), Allow());
    // owner's persisted roles carry admin — matched via the Roles mirror
    var (service, repo, wallet, txn) = Make(
      b,
      settings,
      user: new UserRecord { Username = "tester", Roles = ["admin"] }
    );

    var result = await service.Prioritize("user-1", b.Principal.Id);

    result.IsSuccess().Should().BeTrue();
    wallet.CollectCalls.Should().Be(0, "a free boost moves no money");
    txn.Records.Should().BeEmpty("no ledger row for a free boost — cleaner ledger");
    repo.PrioritizeCalls.Should().Be(1);
    repo.LastPrioritizeFee.Should().BeNull("nothing charged, so nothing to ever refund");
  }

  [Fact]
  public async Task Prioritize_free_via_extra_roles_union()
  {
    var b = BookingWith(BookStatus.Pending);
    var settings = Rules(Allow(fee: 0m, target: RoleTarget("vip"), name: "free"), Allow());
    // the role lives in admin-granted ExtraRoles, not the JWT mirror — the
    // union must still match, exactly like pricing
    var (service, repo, wallet, _) = Make(
      b,
      settings,
      user: new UserRecord { Username = "tester", ExtraRoles = ["vip"] }
    );

    var result = await service.Prioritize("user-1", b.Principal.Id);

    result.IsSuccess().Should().BeTrue();
    wallet.CollectCalls.Should().Be(0);
    repo.LastPrioritizeFee.Should().BeNull();
  }

  [Fact]
  public async Task Prioritize_free_target_miss_charges_the_fee()
  {
    var b = BookingWith(BookStatus.Pending);
    var settings = Rules(Allow(fee: 0m, target: RoleTarget("admin"), name: "free"), Allow());
    var (service, repo, wallet, txn) = Make(
      b,
      settings,
      user: new UserRecord { Username = "tester", Roles = ["field"] }
    );

    var result = await service.Prioritize("user-1", b.Principal.Id);

    result.IsSuccess().Should().BeTrue();
    wallet.CollectCalls.Should().Be(1, "not free for this user");
    wallet.LastCollectAmount.Should().Be(Fee);
    txn.Records.Should().ContainSingle(r => r.Type == TransactionType.PriorityFee);
    repo.LastPrioritizeFee.Should().Be(Fee);
  }

  [Fact]
  public async Task Refund_of_free_boosted_booking_refunds_no_priority_fee()
  {
    // a free boost snapshots PriorityFee = null: the refund path must stay
    // silent (nothing was charged)
    var b = BookingWith(BookStatus.Pending, priority: true, priorityFee: null);
    var (service, _, wallet, txn) = Make(b);

    var result = await service.Refund(b.Principal.Id);

    result.IsSuccess().Should().BeTrue();
    wallet.DepositCalls.Should().Be(0, "no priority fee to return");
    txn.Records.Should().NotContain(r => r.Type == TransactionType.PriorityFee);
  }

  [Fact]
  public async Task PriorityEligibility_reports_free_and_zero_fee_for_free_target_match()
  {
    var settings = Rules(Allow(fee: 0m, target: RoleTarget("admin"), name: "free"), Allow());
    var (service, _, _, _) = Make(
      null,
      settings,
      user: new UserRecord { Username = "tester", Roles = ["admin"] }
    );

    var result = await service.PriorityEligibility("user-1");

    result.IsSuccess().Should().BeTrue();
    result.SuccessOrDefault().Eligible.Should().BeTrue();
    result.SuccessOrDefault().Free.Should().BeTrue();
    result.SuccessOrDefault().Fee.Should().Be(0m, "the shown fee is 0 when free");
  }

  [Fact]
  public async Task PriorityEligibility_caller_jwt_roles_are_authoritative_for_self()
  {
    var settings = Rules(Allow(fee: 0m, target: RoleTarget("admin"), name: "free"), Allow());
    // persisted mirror has NO admin role, but the caller's own JWT does —
    // JWT wins for self-eligibility (∪ ExtraRoles still applies)
    var (service, _, _, _) = Make(
      null,
      settings,
      user: new UserRecord { Username = "tester", Roles = [] }
    );

    var result = await service.PriorityEligibility("user-1", ["admin"]);

    result.IsSuccess().Should().BeTrue();
    result.SuccessOrDefault().Free.Should().BeTrue();
  }

  // ---- slot-aware generic eligibility (the purchase page: a timeslot is
  // in scope before any booking exists) ----

  // the slot the purchase page is buying, departing `hours` from now (SGT
  // wall clock, same math the service uses)
  private static (TrainDirection Direction, DateOnly Date, TimeOnly Time) SlotIn(double hours)
  {
    var sgt = DateTime.UtcNow.AddHours(8).AddHours(hours);
    return (TrainDirection.JToW, DateOnly.FromDateTime(sgt), TimeOnly.FromDateTime(sgt));
  }

  [Fact]
  public async Task PriorityEligibility_with_slot_applies_hour_bounded_rules()
  {
    var settings = Rules(Allow(minHours: 48m));
    var (service, _, _, _) = Make(null, settings);

    var result = await service.PriorityEligibility("user-1", null, SlotIn(60));

    result.IsSuccess().Should().BeTrue();
    result.SuccessOrDefault().Eligible.Should().BeTrue("60h out satisfies MinHoursToDeparture=48");
    result.SuccessOrDefault().Fee.Should().Be(Fee);
  }

  [Fact]
  public async Task PriorityEligibility_with_slot_below_the_min_hours_floor_is_refused()
  {
    var settings = Rules(Allow(minHours: 48m));
    var (service, _, _, _) = Make(null, settings);

    var result = await service.PriorityEligibility("user-1", null, SlotIn(18));

    result.IsSuccess().Should().BeTrue();
    result.SuccessOrDefault().Eligible.Should().BeFalse("18h out is below the 48h floor");
  }

  [Fact]
  public async Task PriorityEligibility_without_slot_still_skips_hour_bounded_rules()
  {
    var settings = Rules(Allow(minHours: 48m));
    var (service, _, _, _) = Make(null, settings);

    var result = await service.PriorityEligibility("user-1");

    result.IsSuccess().Should().BeTrue();
    result
      .SuccessOrDefault()
      .Eligible.Should()
      .BeFalse("no slot in scope — hour-bounded rules are skipped, preserving the old semantics");
  }

  [Fact]
  public async Task PriorityEligibility_with_slot_counts_the_slot_cap()
  {
    var settings = Rules(Allow(slotCap: 5));
    var (service, repo, _, _) = Make(null, settings);
    repo.SlotPriorityCount = 3;

    var result = await service.PriorityEligibility("user-1", null, SlotIn(60));

    result.IsSuccess().Should().BeTrue();
    var e = result.SuccessOrDefault();
    e.Eligible.Should().BeTrue();
    e.SlotCap.Should().Be(5);
    e.SlotsLeft.Should().Be(2);
  }

  [Fact]
  public async Task PriorityEligibility_with_slot_full_cap_is_refused_with_zero_slots_left()
  {
    var settings = Rules(Allow(slotCap: 2));
    var (service, repo, _, _) = Make(null, settings);
    repo.SlotPriorityCount = 2;

    var result = await service.PriorityEligibility("user-1", null, SlotIn(60));

    result.IsSuccess().Should().BeTrue();
    var e = result.SuccessOrDefault();
    e.Eligible.Should().BeFalse("the timeslot's priority queue is full");
    e.SlotsLeft.Should().Be(0);
  }

  [Fact]
  public async Task PriorityEligibility_with_slot_percent_fee_stays_unpriced()
  {
    var settings = Rules(Allow(fee: 25m, kind: PriorityFeeKind.Percent));
    var (service, _, _, _) = Make(null, settings);

    var result = await service.PriorityEligibility("user-1", null, SlotIn(60));

    result.IsSuccess().Should().BeTrue();
    var e = result.SuccessOrDefault();
    e.Eligible.Should().BeTrue();
    e.Fee.Should().BeNull("no charged ticket amount exists before the purchase");
  }

  // ---- access target (service flow) ----

  [Fact]
  public async Task Prioritize_targeted_rule_refuses_non_matching_user()
  {
    var b = BookingWith(BookStatus.Pending);
    var settings = Rules(Allow(target: RoleTarget("vip")));
    // the only rule targets vip and this user is not one: refused (the
    // legacy allowlist is no longer consulted)
    var (service, repo, wallet, _) = Make(
      b,
      settings,
      user: new UserRecord { Username = "tester", Roles = [] }
    );

    var result = await service.Prioritize("user-1", b.Principal.Id);

    result.IsSuccess().Should().BeFalse("no rule admits this user");
    wallet.CollectCalls.Should().Be(0);
    repo.PrioritizeCalls.Should().Be(0);
  }

  [Fact]
  public async Task Prioritize_targeted_rule_admits_matching_user()
  {
    var b = BookingWith(BookStatus.Pending);
    var settings = Rules(Allow(target: RoleTarget("vip")));
    var (service, repo, wallet, _) = Make(
      b,
      settings,
      user: new UserRecord { Username = "tester", Roles = ["vip"] }
    );

    var result = await service.Prioritize("user-1", b.Principal.Id);

    result.IsSuccess().Should().BeTrue();
    wallet.CollectCalls.Should().Be(1, "in the access target but not free — normal fee");
    repo.PrioritizeCalls.Should().Be(1);
  }

  // ---- priority fee refunds ----

  [Fact]
  public async Task Refund_of_priority_booking_returns_fee_with_its_own_ledger_row()
  {
    var b = BookingWith(BookStatus.Pending, priority: true, priorityFee: Fee);
    var (service, _, wallet, txn) = Make(b);

    var result = await service.Refund(b.Principal.Id);

    result.IsSuccess().Should().BeTrue();
    wallet.BookEndCalls.Should().Be(1, "the booking amount refund is untouched");
    wallet.LastBookEndRevert.Should().Be(Cost);
    wallet.DepositCalls.Should().Be(1, "the priority fee goes back to Usable");
    wallet.LastDepositAmount.Should().Be(Fee);
    txn.Records.Should().HaveCount(2);
    txn.Records[0].Type.Should().Be(TransactionType.BookingRefund);
    txn.Records[1].Type.Should().Be(TransactionType.PriorityFee);
    txn.Records[1].Amount.Should().Be(Fee);
    txn.Records[1].From.Should().Be(Accounts.PriorityFee.DisplayName);
    txn.Records[1].To.Should().Be(Accounts.Usable.DisplayName);
  }

  [Fact]
  public async Task Cancel_of_priority_booking_returns_fee_with_its_own_ledger_row()
  {
    var b = BookingWith(BookStatus.Pending, priority: true, priorityFee: Fee);
    var (service, _, wallet, txn) = Make(b);

    var result = await service.Cancel("user-1", b.Principal.Id);

    result.IsSuccess().Should().BeTrue();
    wallet.DepositCalls.Should().Be(1);
    wallet.LastDepositAmount.Should().Be(Fee);
    txn.Records.Should().HaveCount(2);
    txn.Records[0].Type.Should().Be(TransactionType.BookingCancel);
    txn.Records[1].Type.Should().Be(TransactionType.PriorityFee);
    txn.Records[1].To.Should().Be(Accounts.Usable.DisplayName);
  }

  [Fact]
  public async Task Refund_of_non_priority_booking_refunds_no_fee()
  {
    var b = BookingWith(BookStatus.Pending);
    var (service, _, wallet, txn) = Make(b);

    var result = await service.Refund(b.Principal.Id);

    result.IsSuccess().Should().BeTrue();
    wallet.DepositCalls.Should().Be(0);
    txn.Records.Should().ContainSingle(r => r.Type == TransactionType.BookingRefund);
    txn.Records.Should().NotContain(r => r.Type == TransactionType.PriorityFee);
  }

  [Fact]
  public async Task Terminate_keeps_the_priority_fee()
  {
    var b = BookingWith(BookStatus.Completed, priority: true, priorityFee: Fee);
    var (service, _, wallet, txn) = Make(b);

    var result = await service.Terminate(
      "user-1",
      b.Principal.Id,
      // fixed, not UtcNow: this must stay before the fixture's 2026-07-15
      // departure, and UtcNow silently stopped being so once that date passed
      new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc)
    );

    result.IsSuccess().Should().BeTrue();
    txn.Records.Should().NotContain(
      r => r.Type == TransactionType.PriorityFee,
      "the queue jump was consumed — a secured ticket keeps the fee"
    );
    wallet.LastDepositAmount.Should().Be(
      Cost * 0.5m,
      "only the termination refund is deposited, never the priority fee"
    );
  }

  // ---- fakes ----

  private sealed class PassThroughTransactionManager : ITransactionManager
  {
    public Task<Result<T>> Start<T>(Func<Task<Result<T>>> func) => func();
  }

  // 50% termination fee — mirrors the live-parity seed (Percentage = 50)
  private sealed class HalfFeeCalculator : IFeeCalculator
  {
    public Task<Result<FeeSpec>> Current(FeeType type) =>
      Task.FromResult<Result<FeeSpec>>(new FeeSpec { Percentage = 50m, FlatAmount = 0m });

    public Task<Result<decimal>> Compute(FeeType type, decimal amount) =>
      Task.FromResult<Result<decimal>>(Math.Round(amount * 0.5m, 2, MidpointRounding.ToEven));
  }

  private sealed class FakeCdc : IBookingCdcRepository
  {
    public Task<Result<Unit>> Add(string action) => Task.FromResult((Result<Unit>)new Unit());
  }

  private sealed class FakeTerminator : IBookingTerminatorRepository
  {
    public Task<Result<Unit>> Terminate(BookingTermination termination) =>
      Task.FromResult((Result<Unit>)new Unit());
  }

  private sealed class SpyTerminator(bool fails = false) : IBookingTerminatorRepository
  {
    public readonly List<Guid> Sent = [];

    public Task<Result<Unit>> Terminate(BookingTermination termination)
    {
      if (fails)
        throw new InvalidOperationException("redis is down");
      this.Sent.Add(termination.Id);
      return Task.FromResult((Result<Unit>)new Unit());
    }
  }

  private sealed class FakeOutbox : IBookingCancellationOutbox
  {
    public readonly List<string> Calls = [];
    public bool RecordFails;
    public IReadOnlyList<Guid> Due = [];

    public Task<Result<Unit>> Record(Guid bookingId)
    {
      this.Calls.Add("record");
      Result<Unit> r = this.RecordFails ? new InvalidOperationException("db") : new Unit();
      return Task.FromResult(r);
    }

    public Task<Result<Unit>> Confirm(Guid bookingId)
    {
      this.Calls.Add("confirm");
      return Task.FromResult((Result<Unit>)new Unit());
    }

    public Task<Result<Unit>> Published(Guid bookingId)
    {
      this.Calls.Add("published");
      return Task.FromResult((Result<Unit>)new Unit());
    }

    public Task<Result<IReadOnlyList<Guid>>> ListDue(DateTime olderThan, int limit) => Task.FromResult(this.Due.ToResult());
  }

  private static Booking WithTicket(Booking b) =>
    b with { Principal = b.Principal with { Complete = b.Principal.Complete with { BookingNumber = "BN1", TicketNumber = "TN1" } } };

  [Fact]
  public async Task Terminating_a_card_booking_commits_the_cancellation_request_with_it_and_counts_the_first_publish()
  {
    var b = WithTicket(AsCard(BookingWith(BookStatus.Completed)));
    var outbox = new FakeOutbox();
    var tin = new SpyTerminator();
    var (service, _, _, _) = Make(b, refunds: new FakeRefunds(), outbox: outbox, terminator: tin);

    var r = await service.Terminate("user-1", b.Principal.Id, new DateTime(2020, 1, 1));

    r.IsSuccess().Should().BeTrue(r.FailureOrDefault()?.ToString());
    outbox.Calls.Should().Equal("record", "published");
    tin.Sent.Should().Equal(b.Principal.Id);
  }

  [Fact]
  public async Task A_termination_whose_cancellation_request_cannot_be_recorded_changes_nothing()
  {
    var b = WithTicket(AsCard(BookingWith(BookStatus.Completed)));
    var outbox = new FakeOutbox { RecordFails = true };
    var tin = new SpyTerminator();
    var (service, repo, _, _) = Make(b, refunds: new FakeRefunds(), outbox: outbox, terminator: tin);

    var r = await service.Terminate("user-1", b.Principal.Id, new DateTime(2020, 1, 1));

    r.IsFailure().Should().BeTrue();
    repo.StatusWrites.Should().BeEmpty("no Terminated booking can exist without its durable cancellation request");
    tin.Sent.Should().BeEmpty();
  }

  [Fact]
  public async Task A_lost_queue_does_not_lose_a_card_cancellation_the_worker_publishes_it_again()
  {
    var b = WithTicket(AsCard(BookingWith(BookStatus.Completed)));
    var outbox = new FakeOutbox();
    var (service, _, _, _) = Make(b, refunds: new FakeRefunds(), outbox: outbox, terminator: new SpyTerminator(fails: true));

    var r = await service.Terminate("user-1", b.Principal.Id, new DateTime(2020, 1, 1));

    r.IsSuccess().Should().BeTrue("the request is durable: the customer's termination stands");
    outbox.Calls.Should().Equal("record");
    // the booking is Terminated now; the worker finds it due and publishes it
    var terminated = b with { Principal = b.Principal with { Status = new BookingStatus { Status = BookStatus.Terminated, CompletedAt = null } } };
    var tin = new SpyTerminator();
    outbox.Due = [b.Principal.Id];
    outbox.Calls.Clear();
    var (worker, _, _, _) = Make(terminated, refunds: new FakeRefunds(), outbox: outbox, terminator: tin);

    (await worker.RepublishCancellations(DateTime.UtcNow)).Should().Be(1);

    tin.Sent.Should().Equal(b.Principal.Id);
    outbox.Calls.Should().Equal("published");
  }

  [Fact]
  public async Task The_worker_never_publishes_a_booking_that_is_not_Terminated()
  {
    var b = WithTicket(AsCard(BookingWith(BookStatus.Completed)));
    var outbox = new FakeOutbox { Due = [b.Principal.Id] };
    var tin = new SpyTerminator();
    var (worker, _, _, _) = Make(b, refunds: new FakeRefunds(), outbox: outbox, terminator: tin);

    (await worker.RepublishCancellations(DateTime.UtcNow)).Should().Be(0);

    tin.Sent.Should().BeEmpty();
    outbox.Calls.Should().Equal("published");
  }

  [Fact]
  public async Task Tins_confirmation_stops_the_publishing()
  {
    var b = AsCard(BookingWith(BookStatus.Terminated));
    var fr = new FakeRefunds();
    await fr.RecordDue(b.Principal.Id, 18m);
    var outbox = new FakeOutbox();
    var (service, _, _, _) = Make(b, refunds: fr, outbox: outbox);

    (await service.ConfirmKtmbCancellation(b.Principal.Id, "run-1")).IsSuccess().Should().BeTrue();

    outbox.Calls.Should().Equal("confirm");
  }

  private sealed class FakeNotifier : IBookingNotificationService
  {
    public Task<Result<Unit>> NotifyBookingCompleted(Booking booking) =>
      Task.FromResult((Result<Unit>)new Unit());

    public Task<Result<Unit>> NotifyBookingCancelled(Booking booking) =>
      Task.FromResult((Result<Unit>)new Unit());

    public Task<Result<Unit>> NotifyBookingTerminated(Booking booking) =>
      Task.FromResult((Result<Unit>)new Unit());

    public Task<Result<Unit>> NotifyBookingRefunded(Booking booking) =>
      Task.FromResult((Result<Unit>)new Unit());

    public Task<Result<Unit>> NotifyBookingDuplicate(Booking booking) =>
      Task.FromResult((Result<Unit>)new Unit());

    public Task<Result<Unit>> NotifyBookingManualIntervention(Booking booking) =>
      Task.FromResult((Result<Unit>)new Unit());
  }

  private sealed class FakeUserRepository(UserRecord? user) : IUserRepository
  {
    public Task<Result<UserPrincipal?>> Wipe(string id, string wipedById) =>
      throw new NotImplementedException();

    public Task<Result<User?>> GetById(string id) =>
      Task.FromResult(
        (Result<User?>)(
          user == null
            ? null
            : new User
            {
              Principal = new UserPrincipal { Id = id, Record = user },
              Wallet = new WalletPrincipal
              {
                Id = Guid.NewGuid(),
                UserId = id,
                Record = new WalletRecord
                {
                  Usable = 0m,
                  WithdrawReserve = 0m,
                  BookingReserve = 0m,
                },
              },
            }
        )
      );

    public Task<Result<IEnumerable<UserPrincipal>>> Search(UserSearch search) =>
      throw new NotImplementedException();

    public Task<Result<User?>> GetByUsername(string username) =>
      throw new NotImplementedException();

    public Task<Result<bool>> Exists(string username) => throw new NotImplementedException();

    public Task<Result<UserPrincipal>> Create(string id, UserRecord record) =>
      throw new NotImplementedException();

    public Task<Result<UserPrincipal?>> Update(string id, UserRecord record) =>
      throw new NotImplementedException();

    public Task<Result<UserPrincipal?>> AddExtraRole(string id, string role) =>
      throw new NotImplementedException();

    public Task<Result<UserPrincipal?>> RemoveExtraRole(string id, string role) =>
      throw new NotImplementedException();

    public Task<Result<UserPrincipal?>> SetEmailNotifications(string id, bool enabled) =>
      throw new NotImplementedException();

    public Task<Result<UserPrincipal?>> SetMarketingConsent(string id, bool enabled) =>
      throw new NotImplementedException();

    public Task<Result<Unit?>> Delete(string id) => throw new NotImplementedException();
  }

  private sealed class FakePrioritySettingsRepository(PrioritySettingsRecord? settings)
    : IPrioritySettingsRepository
  {
    public Task<Result<PrioritySettingsRecord>> GetCurrent() =>
      Task.FromResult((Result<PrioritySettingsRecord>)(settings ?? PrioritySettingsRecord.Default));

    public Task<Result<PrioritySettingsPrincipal>> Create(PrioritySettingsRecord record) =>
      throw new NotImplementedException();
  }

  private sealed class FakePriorityAccessRepository(bool allowlisted)
    : IPriorityAccessRepository
  {
    public Task<Result<bool>> Contains(string userId) =>
      Task.FromResult((Result<bool>)allowlisted);

    public Task<Result<IEnumerable<PriorityAccess>>> List() =>
      throw new NotImplementedException();

    public Task<Result<PriorityAccess>> Add(string userId) =>
      throw new NotImplementedException();

    public Task<Result<Unit?>> Remove(string userId) => throw new NotImplementedException();
  }

  private sealed class FakeStorage : IBookingStorage
  {
    public Task<Result<string>> Save(Stream stream) => Task.FromResult("file-key".ToResult());

    public Task<Result<string>> Get(string key) => throw new NotImplementedException();

    public Task<Result<bool>> Exists(string key) => throw new NotImplementedException();
    public readonly List<string> Removed = [];

    public Task<Result<Unit>> Remove(string key)
    {
      this.Removed.Add(key);
      return Task.FromResult(new Unit().ToResult());
    }
  }

  private sealed class FakeBookingRepository(Booking? booking) : IBookingRepository
  {
    public Task<Result<string[]>> ListTicketKeys(string userId) =>
      throw new NotImplementedException();

    public Task<Result<int>> WipePersonalData(string userId) =>
      throw new NotImplementedException();

    private BookStatus? statusOverride;
    private bool priorityOverride;
    private decimal? feeOverride;

    public int PrioritizeCalls { get; private set; }
    public decimal? LastPrioritizeFee { get; private set; }
    public string? LastGrantedBy { get; private set; }
    public List<BookingStatus> StatusWrites { get; } = [];

    private Booking? Current()
    {
      if (booking == null)
        return null;
      var p = booking.Principal with
      {
        Status =
          statusOverride == null
            ? booking.Principal.Status
            : booking.Principal.Status with
            {
              Status = statusOverride.Value,
            },
        Priority = priorityOverride || booking.Principal.Priority,
        PriorityFee = feeOverride ?? booking.Principal.PriorityFee,
      };
      return booking with { Principal = p };
    }

    public Task<Result<Booking?>> Get(string? userId, Guid id) =>
      Task.FromResult((Result<Booking?>)Current());

    public Task<Result<BookingPrincipal?>> Update(
      string? userId,
      Guid id,
      BookingStatus? status,
      BookingRecord? record,
      BookingComplete? complete
    )
    {
      if (status != null)
      {
        StatusWrites.Add(status);
        statusOverride = status.Status;
      }
      return Task.FromResult((Result<BookingPrincipal?>)Current()!.Principal);
    }

    public Task<Result<BookingPrincipal?>> Prioritize(string? userId, Guid id, decimal? fee, string? grantedBy = null)
    {
      PrioritizeCalls++;
      LastPrioritizeFee = fee;
      LastGrantedBy = grantedBy;
      priorityOverride = true;
      feeOverride = fee;
      return Task.FromResult((Result<BookingPrincipal?>)Current()!.Principal);
    }

    public Task<Result<IEnumerable<BookingKtmbCostMissing>>> ListMissingKtmbCost(
      BookStatus status,
      int limit,
      int skip
    ) => throw new NotImplementedException();

    public Task<Result<IEnumerable<BookingKtmbCostMissing>>> ListMissingKtmbRefund(
      int limit,
      int skip
    ) => throw new NotImplementedException();

    public Task<Result<BookingPrincipal?>> IncrementRecoveryRetries(Guid id) =>
      Task.FromResult(((BookingPrincipal?)booking?.Principal).ToResult());

    public Task<Result<IEnumerable<BookingPrincipal>>> Search(BookingSearch search) =>
      throw new NotImplementedException();

    public Task<Result<int>> SearchCount(BookingSearch search) =>
      throw new NotImplementedException();

    public Task<Result<BookingQueuePosition?>> QueuePosition(string? userId, Guid id) =>
      throw new NotImplementedException();

    public Task<Result<IEnumerable<BookingStatRow>>> Stats(BookingStatsQuery query) =>
      throw new NotImplementedException();

    public Task<Result<IEnumerable<BookingPrincipal>>> RefundList(DateOnly date, TimeOnly time) =>
      throw new NotImplementedException();

    public Task<Result<BookingPrincipal>> Create(
      string userId,
      Guid transactionId,
      BookingRecord record,
      BookingPriceBreakdown? breakdown = null, PaymentMethod paymentMethod = PaymentMethod.Wallet
    ) => throw new NotImplementedException();

    public Task<Result<BookingPrincipal?>> Reserve(
      TrainDirection direction,
      DateOnly date,
      TimeOnly time
    ) => throw new NotImplementedException();

    // how many priority boosts already occupy the timeslot — the SlotCap
    // guard's input, settable per test
    public int SlotPriorityCount { get; set; }

    public Task<Result<int>> CountSlotPriority(
      TrainDirection direction,
      DateOnly date,
      TimeOnly time
    ) => Task.FromResult((Result<int>)this.SlotPriorityCount);

    public Task<Result<Unit?>> Delete(string? userId, Guid id) =>
      throw new NotImplementedException();

    public Task<Result<IEnumerable<BookingCount>>> Count(
      DateOnly date,
      TimeOnly time,
      DateOnly? filterDate,
      TrainDirection? filterDirection
    ) => throw new NotImplementedException();
  }

  private sealed class FakeWalletRepository(bool insufficient) : IWalletRepository
  {
    public int CollectCalls { get; private set; }
    public int DepositCalls { get; private set; }
    public int BookEndCalls { get; private set; }

    // a database that refuses the wallet write (40001) this many times
    public int RefuseBookEnd;
    public decimal? LastCollectAmount { get; private set; }
    public decimal? LastDepositAmount { get; private set; }
    public decimal? LastBookEndRevert { get; private set; }

    private static WalletPrincipal Wallet(Guid id) =>
      new()
      {
        Id = id,
        UserId = "user-1",
        Record = new WalletRecord
        {
          Usable = 100m,
          WithdrawReserve = 0m,
          BookingReserve = 0m,
        },
      };

    public Task<Result<WalletPrincipal?>> Collect(Guid id, decimal amount)
    {
      CollectCalls++;
      LastCollectAmount = amount;
      if (insufficient)
        return Task.FromResult(
          (Result<WalletPrincipal?>)new InvalidOperationException("insufficient balance")
        );
      return Task.FromResult((Result<WalletPrincipal?>)Wallet(id));
    }

    public Task<Result<WalletPrincipal?>> Deposit(Guid id, decimal amount)
    {
      DepositCalls++;
      LastDepositAmount = amount;
      return Task.FromResult((Result<WalletPrincipal?>)Wallet(id));
    }

    public Task<Result<WalletPrincipal?>> BookEnd(Guid id, decimal revert, decimal collect)
    {
      BookEndCalls++;
      LastBookEndRevert = revert;
      if (this.RefuseBookEnd-- > 0)
        return Task.FromResult((Result<WalletPrincipal?>)new SerializationRefused());
      return Task.FromResult((Result<WalletPrincipal?>)Wallet(id));
    }

    public Task<Result<IEnumerable<WalletPrincipal>>> Search(WalletSearch search) =>
      throw new NotImplementedException();

    public Task<Result<Wallet?>> Get(Guid id, string? userId) =>
      throw new NotImplementedException();

    public Task<Result<Wallet?>> GetByUserId(string userId) =>
      throw new NotImplementedException();

    public Task<Result<WalletPrincipal?>> PrepareWithdraw(Guid id, decimal amount) =>
      throw new NotImplementedException();

    public Task<Result<WalletPrincipal?>> Withdraw(Guid id, decimal amount) =>
      throw new NotImplementedException();

    public Task<Result<WalletPrincipal?>> CancelWithdraw(Guid id, decimal amount) =>
      throw new NotImplementedException();

    public Task<Result<WalletPrincipal?>> BookStart(Guid id, decimal amount) =>
      throw new NotImplementedException();
  }

  private sealed class FakeTransactionRepository : ITransactionRepository
  {
    public List<TransactionRecord> Records { get; } = [];

    public Task<Result<TransactionPrincipal>> Create(
      Guid walletId,
      TransactionRecord record,
      Guid? paymentId = null
    )
    {
      Records.Add(record);
      return Task.FromResult(
        (Result<TransactionPrincipal>)
          new TransactionPrincipal
          {
            Id = Guid.NewGuid(),
            CreatedAt = DateTime.UtcNow,
            Record = record,
          }
      );
    }

    public Task<Result<IEnumerable<TransactionPrincipal>>> Search(TransactionSearch search) =>
      throw new NotImplementedException();

    public Task<Result<Transaction?>> Get(Guid id, string? userId) =>
      throw new NotImplementedException();

    public Task<Result<Unit?>> Delete(Guid id) => throw new NotImplementedException();
  }
}
