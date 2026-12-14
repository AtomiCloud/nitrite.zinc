using Domain.Exceptions;
using Domain.Transaction;
using Domain.User;
using Domain.Wallet;
using Domain.Withdrawal;
using WalletAggregate = Domain.Wallet.Wallet;

namespace UnitTest.Withdrawals;

// ZINC-16 / ZINC-20: the refundable pool, the method policy, the card-refund
// approval and the reserve accounting are focused contracts. Each is
// exercised here directly, without WithdrawalService around it.
public class WithdrawalBehaviourTests
{
  private const decimal Amount = 100m;
  private const decimal Fee = 4m;
  private static readonly Guid WalletId = Guid.NewGuid();

  // ---- IRefundablePoolReader ----

  [Fact]
  public async Task The_pool_subtracts_refunds_issued_directly_at_the_gateway()
  {
    var refunds = new WithdrawalCardRefundTests.FakeRefundRepository();
    var gateway = new WithdrawalCardRefundTests.FakeRefundGateway();
    var payment = Payment(100m, 10, "int_A");
    refunds.FundingPayments = [payment];
    gateway.Refunds.Add(GatewayRefund("int_A", 30m));
    var subject = new RefundablePoolReader(refunds, gateway);

    var actual = await subject.Compute(WalletId, 180);

    actual.IsSuccess().Should().BeTrue();
    actual.SuccessOrDefault().Sum(x => x.Refundable).Should().Be(70m);
    gateway.ListedIntents.Should().Equal("int_A");
  }

  [Fact]
  public async Task The_pool_fails_rather_than_guessing_when_the_gateway_cannot_answer()
  {
    var refunds = new WithdrawalCardRefundTests.FakeRefundRepository
    {
      FundingPayments = [Payment(100m, 10, "int_A")],
    };
    var gateway = new WithdrawalCardRefundTests.FakeRefundGateway { ListFailing = true };
    var subject = new RefundablePoolReader(refunds, gateway);

    var actual = await subject.Compute(WalletId, 180);

    actual.IsFailure().Should().BeTrue();
    actual.FailureOrDefault().Should().BeOfType<RefundGatewayUnavailableException>();
  }

  // ---- IWithdrawalMethodPolicy ----

  public sealed class PolicyCases : TheoryData<WithdrawalMethod, WithdrawalSettingsRecord, bool>
  {
    public PolicyCases()
    {
      this.Add(WithdrawalMethod.CardRefund, Settings(true, PayNowMode.Enabled), true);
      this.Add(WithdrawalMethod.CardRefund, Settings(false, PayNowMode.Enabled), false);
      this.Add(WithdrawalMethod.PayNow, Settings(true, PayNowMode.Enabled), true);
      this.Add(WithdrawalMethod.PayNow, Settings(true, PayNowMode.Disabled), false);
    }
  }

  [Theory]
  [ClassData(typeof(PolicyCases))]
  public async Task The_policy_accepts_or_rejects_a_rail_from_the_admin_settings(
    WithdrawalMethod method,
    WithdrawalSettingsRecord settings,
    bool accepted
  )
  {
    var settingsRepo = new FakeWithdrawalSettingsRepository(settings);
    var pool = new RefundablePoolReader(
      new WithdrawalCardRefundTests.FakeRefundRepository(),
      new WithdrawalCardRefundTests.FakeRefundGateway()
    );
    var subject = new WithdrawalMethodPolicy(settingsRepo, pool);

    var actual = await subject.Guard(Wallet(), Record(method), 180);

    actual.IsSuccess().Should().Be(accepted);
    if (!accepted)
      actual.FailureOrDefault().Should().BeOfType<InvalidWithdrawalOperationException>();
  }

  [Fact]
  public async Task Fallback_only_paynow_is_rejected_while_the_card_pool_can_cover_it()
  {
    var refunds = new WithdrawalCardRefundTests.FakeRefundRepository
    {
      FundingPayments = [Payment(500m, 10, "int_A")],
    };
    var settingsRepo = new FakeWithdrawalSettingsRepository(
      Settings(true, PayNowMode.FallbackOnly)
    );
    var pool = new RefundablePoolReader(refunds, new WithdrawalCardRefundTests.FakeRefundGateway());
    var subject = new WithdrawalMethodPolicy(settingsRepo, pool);

    var covered = await subject.Guard(Wallet(), Record(WithdrawalMethod.PayNow), 180);
    refunds.FundingPayments = [Payment(20m, 10, "int_B")];
    var uncovered = await subject.Guard(Wallet(), Record(WithdrawalMethod.PayNow), 180);

    covered.IsFailure().Should().BeTrue();
    uncovered.IsSuccess().Should().BeTrue();
  }

  // ---- ICardRefundApprover ----

  [Fact]
  public async Task Approve_creates_one_gateway_refund_per_planned_fragment_oldest_first()
  {
    var w = Withdrawal();
    var refunds = new WithdrawalCardRefundTests.FakeRefundRepository
    {
      FundingPayments = [Payment(100m, 5, "int_B"), Payment(50m, 90, "int_A")],
    };
    var gateway = new WithdrawalCardRefundTests.FakeRefundGateway();
    var repo = new WithdrawalCardRefundTests.FakeWithdrawalRepository(w);
    var subject = Approver(repo, refunds, gateway);

    var actual = await subject.Approve(w.Principal.Id, w, Claimed(), 180);

    actual.IsSuccess().Should().BeTrue();
    gateway.Requests.Select(r => r.PaymentIntentId).Should().Equal("int_A", "int_B");
    gateway.Requests.Select(r => r.Amount).Should().Equal(50m, Amount - Fee - 50m);
    gateway.Requests.Select(r => r.RequestId)
      .Should()
      .Equal($"{w.Principal.Id}-1-0", $"{w.Principal.Id}-1-1");
    refunds.Fragments.Should().OnlyContain(f => f.AirwallexRefundId != null);
  }

  [Fact]
  public async Task Approve_releases_the_claim_back_to_pending_when_the_pool_no_longer_covers_it()
  {
    var w = Withdrawal();
    var refunds = new WithdrawalCardRefundTests.FakeRefundRepository
    {
      FundingPayments = [Payment(10m, 10, "int_A")],
    };
    var gateway = new WithdrawalCardRefundTests.FakeRefundGateway();
    var repo = new WithdrawalCardRefundTests.FakeWithdrawalRepository(w);
    var subject = Approver(repo, refunds, gateway);

    var actual = await subject.Approve(w.Principal.Id, w, Claimed(), 180);

    actual.IsFailure().Should().BeTrue();
    actual.FailureOrDefault().Should().BeOfType<InsufficientRefundablePoolException>();
    repo.StatusWrites.Select(s => s.Status).Should().Equal(WithdrawStatus.Pending);
    gateway.Requests.Should().BeEmpty("no refund may exist when the plan fails");
    refunds.Fragments.Should().BeEmpty();
  }

  [Fact]
  public async Task Approve_redrive_reuses_the_existing_fragments_and_their_request_ids()
  {
    var w = Withdrawal();
    var refunds = new WithdrawalCardRefundTests.FakeRefundRepository
    {
      FundingPayments = [Payment(200m, 5, "int_A")],
    };
    var gateway = new WithdrawalCardRefundTests.FakeRefundGateway();
    var repo = new WithdrawalCardRefundTests.FakeWithdrawalRepository(w);
    var subject = Approver(repo, refunds, gateway);

    await subject.Approve(w.Principal.Id, w, Claimed(), 180);
    var again = await subject.Approve(w.Principal.Id, w, Claimed(), 180);

    again.IsSuccess().Should().BeTrue();
    refunds.Fragments.Should().ContainSingle("a re-drive must not plan a second fragment");
    gateway.Requests.Should().ContainSingle("the created refund is skipped by its stored id");
  }

  // ---- IWithdrawalReserve ----

  [Fact]
  public async Task Collect_books_the_payout_and_a_separate_fee_row()
  {
    var wallet = new WithdrawalCardRefundTests.FakeWalletRepository(null);
    var txn = new WithdrawalCardRefundTests.FakeTransactionRepository();
    var subject = new WithdrawalReserve(wallet, txn, new TransactionGenerator());
    var w = Withdrawal();

    var actual = await subject.Collect(w, Fee);

    actual.IsSuccess().Should().BeTrue();
    actual.SuccessOrDefault().Should().BeSameAs(w);
    wallet.WithdrawCalls.Should().Be(1);
    wallet.LastWithdrawAmount.Should().Be(Amount);
    txn.Records.Select(r => r.Type)
      .Should()
      .Equal(TransactionType.WithdrawComplete, TransactionType.WithdrawFee);
  }

  [Fact]
  public async Task Collect_with_a_disabled_fee_books_only_the_payout()
  {
    var wallet = new WithdrawalCardRefundTests.FakeWalletRepository(null);
    var txn = new WithdrawalCardRefundTests.FakeTransactionRepository();
    var subject = new WithdrawalReserve(wallet, txn, new TransactionGenerator());

    var actual = await subject.Collect(Withdrawal(), 0m);

    actual.IsSuccess().Should().BeTrue();
    txn.Records.Should().ContainSingle().Which.Type.Should().Be(TransactionType.WithdrawComplete);
  }

  // ---- fixtures ----

  private static CardRefundApprover Approver(
    WithdrawalCardRefundTests.FakeWithdrawalRepository repo,
    WithdrawalCardRefundTests.FakeRefundRepository refunds,
    WithdrawalCardRefundTests.FakeRefundGateway gateway
  ) =>
    new(
      repo,
      refunds,
      gateway,
      new RefundablePoolReader(refunds, gateway),
      new WithdrawalCardRefundTests.PassThroughTransactionManager()
    );

  private static WithdrawalSettingsRecord Settings(bool cardEnabled, PayNowMode mode) =>
    new()
    {
      CardRefundEnabled = cardEnabled,
      PayNowMode = mode,
      SweepEnabled = false,
    };

  private static WithdrawalRecord Record(WithdrawalMethod method) =>
    new()
    {
      Amount = Amount,
      Method = method,
      PayNowNumber = method == WithdrawalMethod.PayNow ? "91234567" : null,
    };

  private static WithdrawalPayout Claimed() =>
    new()
    {
      ConfirmationNumber = null,
      Fee = Fee,
      Attempt = 1,
    };

  private static FundingPayment Payment(decimal captured, int ageDays, string intent) =>
    new()
    {
      PaymentId = Guid.NewGuid(),
      PaymentIntentId = intent,
      CreatedAt = DateTime.UtcNow.AddDays(-ageDays),
      CapturedAmount = captured,
    };

  private static GatewayRefund GatewayRefund(string intent, decimal amount) =>
    new()
    {
      Id = $"rfd_{Guid.NewGuid():N}",
      PaymentIntentId = intent,
      Amount = amount,
      Outcome = PayoutOutcome.Settled,
      AcquirerReferenceNumber = null,
      CreatedAt = DateTime.UtcNow.AddDays(-30),
      UpdatedAt = DateTime.UtcNow.AddDays(-30),
      RequestId = Guid.NewGuid().ToString(),
    };

  private static WalletPrincipal WalletPrincipalOf() =>
    new()
    {
      Id = WalletId,
      UserId = "user-1",
      Record = new WalletRecord
      {
        Usable = 0m,
        WithdrawReserve = Amount,
        BookingReserve = 0m,
      },
    };

  private static WalletAggregate Wallet() =>
    new()
    {
      Principal = WalletPrincipalOf(),
      User = new UserPrincipal
      {
        Id = "user-1",
        Record = new UserRecord { Username = "tester" },
      },
    };

  private static Withdrawal Withdrawal() =>
    new()
    {
      Principal = new WithdrawalPrincipal
      {
        Id = Guid.NewGuid(),
        CreatedAt = DateTime.UtcNow,
        Status = new WithdrawalStatus { Status = WithdrawStatus.Processing },
        Record = Record(WithdrawalMethod.CardRefund),
        Complete = null,
        Payout = Claimed(),
      },
      Wallet = WalletPrincipalOf(),
      User = new UserPrincipal
      {
        Id = "user-1",
        Record = new UserRecord { Username = "tester" },
      },
      Completer = null,
    };
}
