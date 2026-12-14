using CSharp_Result;
using Domain.Exceptions;
using Domain.User;
using Domain.Wallet;
using Domain.Withdrawal;

namespace UnitTest.Withdrawals;

// ZINC-16 / ZINC-20: the state guard, the manual-settlement money-safety
// guards and the payout reconciliation sweep are focused contracts. Each is
// exercised here directly, without WithdrawalService around it.
public class WithdrawalSettlementBehaviourTests
{
  private const decimal Amount = 100m;

  // ---- IWithdrawalStateGuard ----

  public sealed class RequireCases : TheoryData<WithdrawStatus, WithdrawStatus[], bool>
  {
    public RequireCases()
    {
      // no explicit list: only Pending may proceed
      this.Add(WithdrawStatus.Pending, [], true);
      this.Add(WithdrawStatus.Processing, [], false);
      // an explicit list replaces the Pending default
      this.Add(
        WithdrawStatus.RequireManualIntervention,
        [WithdrawStatus.Pending, WithdrawStatus.RequireManualIntervention],
        true
      );
      this.Add(
        WithdrawStatus.Completed,
        [WithdrawStatus.Pending, WithdrawStatus.RequireManualIntervention],
        false
      );
    }
  }

  [Theory]
  [ClassData(typeof(RequireCases))]
  public async Task Require_lets_an_operation_fire_only_from_its_allowed_statuses(
    WithdrawStatus status,
    WithdrawStatus[] allowed,
    bool accepted
  )
  {
    var subject = new WithdrawalStateGuard();

    var actual = await subject.Require(
      Withdrawal(status, WithdrawalMethod.PayNow),
      WithdrawalOperations.Cancel,
      allowed
    );

    actual.IsSuccess().Should().Be(accepted);
    if (!accepted)
    {
      var error = actual.FailureOrDefault().Should().BeOfType<InvalidWithdrawalOperationException>();
      error.Which.Message.Should().Contain(WithdrawalOperations.Cancel);
    }
  }

  public sealed class ParkedCases : TheoryData<WithdrawalMethod, WithdrawStatus, bool>
  {
    public ParkedCases()
    {
      this.Add(WithdrawalMethod.CardRefund, WithdrawStatus.RequireManualIntervention, true);
      this.Add(WithdrawalMethod.PayNow, WithdrawStatus.RequireManualIntervention, false);
      this.Add(WithdrawalMethod.CardRefund, WithdrawStatus.Processing, false);
    }
  }

  [Theory]
  [ClassData(typeof(ParkedCases))]
  public void A_parked_card_refund_is_a_card_refund_waiting_for_a_human(
    WithdrawalMethod method,
    WithdrawStatus status,
    bool parked
  )
  {
    new WithdrawalStateGuard().IsParkedCardRefund(Withdrawal(status, method)).Should().Be(parked);
  }

  [Fact]
  public async Task Stale_reports_the_event_as_stale_not_as_an_invalid_operation()
  {
    var actual = await new WithdrawalStateGuard().Stale("late event");

    actual.FailureOrDefault().Should().BeOfType<StalePayoutEventException>();
  }

  // ---- IManualSettlementGuard.VetCardRequeue ----

  [Fact]
  public async Task Requeue_is_refused_when_a_fragment_has_already_settled()
  {
    var w = Parked();
    var h = new Harness(w, Fragment(w, 0, RefundFragmentStatus.Settled, "rf_0"));

    var actual = await h.Manual.VetCardRequeue(w);

    Refused(actual).Should().Contain("settled refund fragments");
    h.RefundGateway.ListedIntents.Should().BeEmpty("no gateway call is needed to refuse");
  }

  [Fact]
  public async Task Requeue_is_refused_when_a_fragment_is_still_live_at_the_gateway()
  {
    var w = Parked();
    var f = Fragment(w, 0, RefundFragmentStatus.Created, "rf_0");
    var h = new Harness(w, f);
    h.RefundGateway.Refunds.Add(GatewayRefund(f, PayoutOutcome.InFlight));

    var actual = await h.Manual.VetCardRequeue(w);

    Refused(actual).Should().Contain("requeueing would refund it a second time");
  }

  [Fact]
  public async Task Requeue_is_refused_when_the_gateway_cannot_be_asked()
  {
    var w = Parked();
    var h = new Harness(w, Fragment(w, 0, RefundFragmentStatus.Created, "rf_0"));
    h.RefundGateway.ListFailing = true;

    var actual = await h.Manual.VetCardRequeue(w);

    actual.IsFailure().Should().BeTrue();
    actual.FailureOrDefault().Should().BeOfType<RefundGatewayUnavailableException>();
  }

  [Fact]
  public async Task Requeue_is_refused_when_a_fragment_holds_a_refund_the_gateway_does_not_list()
  {
    var w = Parked();
    var h = new Harness(w, Fragment(w, 0, RefundFragmentStatus.Created, "rf_unlisted"));

    var actual = await h.Manual.VetCardRequeue(w);

    Refused(actual).Should().Contain("zinc cannot prove it dead");
  }

  [Fact]
  public async Task Requeue_is_refused_when_a_hand_refund_appeared_after_the_withdrawal()
  {
    var w = Parked();
    var f = Fragment(w, 0, RefundFragmentStatus.Failed, "rf_0");
    var h = new Harness(w, f);
    h.RefundGateway.Refunds.Add(
      GatewayRefund(f, PayoutOutcome.Settled) with
      {
        Id = "rf_by_hand",
        RequestId = null,
        CreatedAt = w.Principal.CreatedAt.AddMinutes(5),
      }
    );

    var actual = await h.Manual.VetCardRequeue(w);

    Refused(actual).Should().Contain("paid out by hand on the dashboard");
  }

  [Fact]
  public async Task Requeue_releases_only_fragments_the_gateway_proved_dead()
  {
    var w = Parked();
    var dead = Fragment(w, 0, RefundFragmentStatus.Created, "rf_0");
    var h = new Harness(w, dead);
    h.RefundGateway.Refunds.Add(GatewayRefund(dead, PayoutOutcome.Failed));

    var actual = await h.Manual.VetCardRequeue(w);

    actual.IsSuccess().Should().BeTrue();
    actual.SuccessOrDefault().Select(f => f.Id).Should().Equal(dead.Id);
  }

  // ---- IManualSettlementGuard.VetCardComplete ----

  [Fact]
  public async Task Complete_with_no_open_fragment_does_not_ask_the_gateway()
  {
    var w = Parked();
    var h = new Harness(w, Fragment(w, 0, RefundFragmentStatus.Settled, "rf_0"));

    var actual = await h.Manual.VetCardComplete(w);

    actual.SuccessOrDefault().Should().BeEmpty();
    h.RefundGateway.ListedIntents.Should().BeEmpty();
  }

  [Fact]
  public async Task Complete_is_refused_while_an_open_fragment_may_still_be_moving_money()
  {
    var w = Parked();
    var f = Fragment(w, 0, RefundFragmentStatus.Created, "rf_0");
    var h = new Harness(w, f);
    h.RefundGateway.Refunds.Add(GatewayRefund(f, PayoutOutcome.InFlight));

    var actual = await h.Manual.VetCardComplete(w);

    Refused(actual).Should().Contain("could pay the user twice");
  }

  [Fact]
  public async Task Complete_accepts_a_hand_refund_on_the_dashboard_and_returns_the_dead_fragments()
  {
    var w = Parked();
    var f = Fragment(w, 0, RefundFragmentStatus.Created, "rf_0");
    var h = new Harness(w, f);
    h.RefundGateway.Refunds.Add(GatewayRefund(f, PayoutOutcome.Failed));
    h.RefundGateway.Refunds.Add(
      GatewayRefund(f, PayoutOutcome.Settled) with
      {
        Id = "rf_by_hand",
        RequestId = null,
        CreatedAt = w.Principal.CreatedAt.AddMinutes(5),
      }
    );

    var actual = await h.Manual.VetCardComplete(w);

    actual.IsSuccess().Should().BeTrue();
    actual.SuccessOrDefault().Select(x => x.Id).Should().Equal(f.Id);
  }

  // ---- IManualSettlementGuard.VetPayNowComplete ----

  public sealed class PayNowOutcomes : TheoryData<PayoutOutcome, bool>
  {
    public PayNowOutcomes()
    {
      this.Add(PayoutOutcome.Failed, true);
      this.Add(PayoutOutcome.NotFound, true);
      this.Add(PayoutOutcome.Settled, false);
      this.Add(PayoutOutcome.InFlight, false);
    }
  }

  [Theory]
  [ClassData(typeof(PayNowOutcomes))]
  public async Task A_parked_paynow_may_be_completed_by_hand_only_when_its_transfer_is_dead(
    PayoutOutcome outcome,
    bool allowed
  )
  {
    var w = Withdrawal(
      WithdrawStatus.RequireManualIntervention,
      WithdrawalMethod.PayNow,
      new WithdrawalPayout { ConfirmationNumber = "tr_1", Fee = 4m, Attempt = 2 }
    );
    var h = new Harness(w);
    h.PayNow.Scripted = new PayoutStatus { Outcome = outcome, ConfirmationNumber = "tr_1" };

    var actual = await h.Manual.VetPayNowComplete(w);

    actual.IsSuccess().Should().Be(allowed);
    h.PayNow.Asked.Should().Equal(($"{w.Principal.Id}-2", "tr_1"));
  }

  [Fact]
  public async Task A_parked_paynow_is_refused_when_the_transfer_cannot_be_read()
  {
    var w = Withdrawal(
      WithdrawStatus.RequireManualIntervention,
      WithdrawalMethod.PayNow,
      new WithdrawalPayout { ConfirmationNumber = null, Fee = 4m, Attempt = 1 }
    );
    var h = new Harness(w);
    h.PayNow.Scripted = null;

    var actual = await h.Manual.VetPayNowComplete(w);

    Refused(actual).Should().Contain("cannot prove it is not moving money");
  }

  [Fact]
  public async Task A_paynow_withdrawal_with_no_payout_bookkeeping_has_nothing_to_vet()
  {
    var w = Withdrawal(WithdrawStatus.RequireManualIntervention, WithdrawalMethod.PayNow);
    var h = new Harness(w);

    var actual = await h.Manual.VetPayNowComplete(w);

    actual.IsSuccess().Should().BeTrue();
    h.PayNow.Asked.Should().BeEmpty();
  }

  // ---- IManualSettlementGuard.ReleaseVetted ----

  [Fact]
  public async Task Release_marks_the_vetted_open_fragments_failed()
  {
    var w = Parked();
    var open = Fragment(w, 0, RefundFragmentStatus.Created, "rf_0");
    var h = new Harness(w, open);

    var actual = await h.Manual.ReleaseVetted(w, [open]);

    actual.SuccessOrDefault().Should().Be(1);
    h.Refunds.Fragments.Single().Status.Should().Be(RefundFragmentStatus.Failed);
  }

  [Fact]
  public async Task Release_refuses_an_open_fragment_the_guard_never_saw()
  {
    var w = Parked();
    var seen = Fragment(w, 0, RefundFragmentStatus.Created, "rf_0");
    var unseen = Fragment(w, 1, RefundFragmentStatus.Created, "rf_1");
    var h = new Harness(w, seen, unseen);

    var actual = await h.Manual.ReleaseVetted(w, [seen]);

    Refused(actual).Should().Contain("changed while it was being completed");
    h.Refunds.Fragments.Should().OnlyContain(f => f.Status == RefundFragmentStatus.Created);
  }

  [Fact]
  public async Task Release_refuses_when_the_withdrawal_stopped_being_parked_after_it_was_vetted()
  {
    var w = Withdrawal(WithdrawStatus.Processing, WithdrawalMethod.CardRefund);
    var h = new Harness(w);

    var actual = await h.Manual.ReleaseVetted(w, []);

    Refused(actual).Should().Contain("changed while it was being completed");
  }

  [Fact]
  public async Task Release_does_nothing_for_a_withdrawal_that_was_never_a_vetted_card_refund()
  {
    var w = Withdrawal(WithdrawStatus.Pending, WithdrawalMethod.PayNow);
    var h = new Harness(w);

    var actual = await h.Manual.ReleaseVetted(w, null);

    actual.SuccessOrDefault().Should().Be(0);
  }

  // ---- IPayoutReconciler.Sweep: PayNow ----

  [Fact]
  public async Task Sweep_reports_a_settled_paynow_transfer_with_its_confirmation_number()
  {
    var w = Processing(WithdrawalMethod.PayNow);
    var h = new Harness(w);
    h.PayNow.Scripted = new PayoutStatus
    {
      Outcome = PayoutOutcome.Settled,
      ConfirmationNumber = "tr_9",
    };

    var actual = await h.Reconciler.Sweep(w);

    actual.SuccessOrDefault().Verdict.Should().Be(ReconcileVerdict.PayoutSettled);
    actual.SuccessOrDefault().ConfirmationNumber.Should().Be("tr_9");
  }

  public sealed class InconclusivePayNow : TheoryData<PayoutOutcome?>
  {
    public InconclusivePayNow()
    {
      this.Add(PayoutOutcome.InFlight);
      this.Add(PayoutOutcome.NotFound);
      // the gateway lookup itself failed
      this.Add(null);
    }
  }

  [Theory]
  [ClassData(typeof(InconclusivePayNow))]
  public async Task Sweep_counts_an_unresolved_paynow_lookup_as_inconclusive(PayoutOutcome? outcome)
  {
    var w = Processing(WithdrawalMethod.PayNow);
    var h = new Harness(w);
    h.PayNow.Scripted =
      outcome == null ? null : new PayoutStatus { Outcome = outcome.Value, ConfirmationNumber = null };

    var actual = await h.Reconciler.Sweep(w);

    actual.SuccessOrDefault().Verdict.Should().Be(ReconcileVerdict.Inconclusive);
  }

  [Fact]
  public async Task Sweep_reports_a_terminally_failed_paynow_transfer()
  {
    var w = Processing(WithdrawalMethod.PayNow);
    var h = new Harness(w);
    h.PayNow.Scripted = new PayoutStatus
    {
      Outcome = PayoutOutcome.Failed,
      ConfirmationNumber = null,
    };

    var actual = await h.Reconciler.Sweep(w);

    actual.SuccessOrDefault().Verdict.Should().Be(ReconcileVerdict.PayoutFailed);
  }

  // ---- IPayoutReconciler.Sweep: card refund ----

  [Fact]
  public async Task Sweep_returns_the_settled_fragments_with_their_arn()
  {
    var w = Processing(WithdrawalMethod.CardRefund);
    var f = Fragment(w, 0, RefundFragmentStatus.Created, "rf_0");
    var h = new Harness(w, f);
    h.RefundGateway.Statuses["rf_0"] = Status(PayoutOutcome.Settled, "SETTLED", "arn-1");

    var actual = await h.Reconciler.Sweep(w);

    var finding = actual.SuccessOrDefault();
    finding.Verdict.Should().Be(ReconcileVerdict.RefundsDecided);
    finding.Settled.Should().ContainSingle().Which.AcquirerReferenceNumber.Should().Be("arn-1");
    finding.Failed.Should().BeNull();
  }

  [Fact]
  public async Task Sweep_stops_at_the_first_failed_fragment()
  {
    var w = Processing(WithdrawalMethod.CardRefund);
    var f0 = Fragment(w, 0, RefundFragmentStatus.Created, "rf_0");
    var f1 = Fragment(w, 1, RefundFragmentStatus.Created, "rf_1");
    var f2 = Fragment(w, 2, RefundFragmentStatus.Created, "rf_2");
    var h = new Harness(w, f0, f1, f2);
    h.RefundGateway.Statuses["rf_0"] = Status(PayoutOutcome.Settled, "SETTLED", "arn-0");
    h.RefundGateway.Statuses["rf_1"] = Status(PayoutOutcome.Failed, "FAILED", null);
    h.RefundGateway.Statuses["rf_2"] = Status(PayoutOutcome.Settled, "SETTLED", "arn-2");

    var actual = await h.Reconciler.Sweep(w);

    var finding = actual.SuccessOrDefault();
    finding.Verdict.Should().Be(ReconcileVerdict.RefundsDecided);
    finding.Settled.Select(s => s.AirwallexRefundId).Should().Equal("rf_0");
    finding.Failed!.AirwallexRefundId.Should().Be("rf_1");
  }

  [Fact]
  public async Task Sweep_is_a_healthy_wait_when_every_pending_fragment_is_confirmed_in_flight()
  {
    var w = Processing(WithdrawalMethod.CardRefund);
    var f = Fragment(w, 0, RefundFragmentStatus.Created, "rf_0");
    var h = new Harness(w, f);
    h.RefundGateway.Statuses["rf_0"] = Status(PayoutOutcome.InFlight, "ACCEPTED", null);

    var actual = await h.Reconciler.Sweep(w);

    actual.SuccessOrDefault().Verdict.Should().Be(ReconcileVerdict.HealthyWait);
    h.Refunds.ProgressWrites.Should().Be(1, "the in-flight answer is recorded for the admin page");
  }

  [Fact]
  public async Task Sweep_stops_treating_the_wait_as_healthy_past_the_in_flight_window()
  {
    var w = Processing(WithdrawalMethod.CardRefund);
    var old = Fragment(w, 0, RefundFragmentStatus.Created, "rf_0") with
    {
      CreatedAt = DateTime.UtcNow - IPayoutReconciler.MaxCardRefundInFlight - TimeSpan.FromDays(1),
    };
    var h = new Harness(w, old);
    h.RefundGateway.Statuses["rf_0"] = Status(PayoutOutcome.InFlight, "ACCEPTED", null);

    var actual = await h.Reconciler.Sweep(w);

    actual.SuccessOrDefault().Verdict.Should().Be(ReconcileVerdict.Inconclusive);
  }

  public sealed class UnconfirmedCardAnswers : TheoryData<string?>
  {
    public UnconfirmedCardAnswers()
    {
      this.Add("SOMETHING_NEW");
      this.Add((string?)null);
    }
  }

  [Theory]
  [ClassData(typeof(UnconfirmedCardAnswers))]
  public async Task Sweep_does_not_trust_an_unrecognised_in_flight_status(string? gatewayStatus)
  {
    var w = Processing(WithdrawalMethod.CardRefund);
    var h = new Harness(w, Fragment(w, 0, RefundFragmentStatus.Created, "rf_0"));
    h.RefundGateway.Statuses["rf_0"] = Status(PayoutOutcome.InFlight, gatewayStatus, null);

    var actual = await h.Reconciler.Sweep(w);

    actual.SuccessOrDefault().Verdict.Should().Be(ReconcileVerdict.Inconclusive);
  }

  [Fact]
  public async Task Sweep_is_inconclusive_when_a_lookup_fails_or_a_fragment_has_no_refund_id()
  {
    var w = Processing(WithdrawalMethod.CardRefund);
    var noId = Fragment(w, 0, RefundFragmentStatus.Created, null);
    var unreachable = Fragment(w, 1, RefundFragmentStatus.Created, "rf_unreachable");
    var h = new Harness(w, noId, unreachable);

    var actual = await h.Reconciler.Sweep(w);

    actual.SuccessOrDefault().Verdict.Should().Be(ReconcileVerdict.Inconclusive);
  }

  [Fact]
  public async Task Sweep_ignores_fragments_of_an_earlier_attempt()
  {
    var w = Processing(WithdrawalMethod.CardRefund, attempt: 2);
    var stale = Fragment(w, 0, RefundFragmentStatus.Created, "rf_old") with
    {
      RequestId = $"{w.Principal.Id}-1-0",
    };
    var h = new Harness(w, stale);
    h.RefundGateway.Statuses["rf_old"] = Status(PayoutOutcome.Settled, "SETTLED", "arn");

    var actual = await h.Reconciler.Sweep(w);

    actual.SuccessOrDefault().Verdict.Should().Be(ReconcileVerdict.Inconclusive);
  }

  // ---- IPayoutReconciler strike counter ----

  [Fact]
  public async Task ResetStrikes_clears_the_counter_without_touching_the_status()
  {
    var w = Processing(WithdrawalMethod.CardRefund, reconcileAttempts: 3);
    var h = new Harness(w);

    var actual = await h.Reconciler.ResetStrikes(w.Principal.Id, w.Principal.Payout!);

    actual.IsSuccess().Should().BeTrue();
    actual.SuccessOrDefault().Payout!.ReconcileAttempts.Should().Be(0);
    h.Repo.StatusWrites.Should().BeEmpty();
  }

  [Fact]
  public async Task CountInconclusive_adds_a_strike_below_the_cap()
  {
    var w = Processing(WithdrawalMethod.PayNow, reconcileAttempts: 2);
    var h = new Harness(w);

    var actual = await h.Reconciler.CountInconclusive(w.Principal.Id, 1);

    actual.SuccessOrDefault().Payout!.ReconcileAttempts.Should().Be(3);
    h.Repo.StatusWrites.Should().BeEmpty();
  }

  [Fact]
  public async Task CountInconclusive_parks_the_withdrawal_at_the_cap()
  {
    var w = Processing(
      WithdrawalMethod.PayNow,
      reconcileAttempts: IPayoutReconciler.MaxReconcileAttempts - 1
    );
    var h = new Harness(w);

    var actual = await h.Reconciler.CountInconclusive(w.Principal.Id, 1);

    actual.SuccessOrDefault().Payout!.ReconcileAttempts.Should().Be(
      IPayoutReconciler.MaxReconcileAttempts
    );
    h.Repo.StatusWrites.Select(s => s.Status)
      .Should()
      .Equal(WithdrawStatus.RequireManualIntervention);
  }

  [Fact]
  public async Task CountInconclusive_never_clobbers_a_newer_attempt()
  {
    var w = Processing(WithdrawalMethod.PayNow, attempt: 2, reconcileAttempts: 1);
    var h = new Harness(w);

    var actual = await h.Reconciler.CountInconclusive(w.Principal.Id, 1);

    actual.IsSuccess().Should().BeTrue();
    h.Repo.LastPayoutWritten.Should().BeNull("the sweep belongs to a superseded attempt");
  }

  // ---- fixtures ----

  private sealed class Harness
  {
    public Harness(Withdrawal w, params WithdrawalRefundFragment[] fragments)
    {
      Repo = new WithdrawalCardRefundTests.FakeWithdrawalRepository(w);
      Refunds = new WithdrawalCardRefundTests.FakeRefundRepository();
      Refunds.Fragments.AddRange(fragments);
      RefundGateway = new WithdrawalCardRefundTests.FakeRefundGateway();
      PayNow = new ScriptedPayoutGateway();
      var pool = new RefundablePoolReader(Refunds, RefundGateway);
      Manual = new ManualSettlementGuard(Refunds, pool, PayNow, new WithdrawalStateGuard());
      Reconciler = new PayoutReconciler(
        Repo,
        Refunds,
        RefundGateway,
        PayNow,
        new WithdrawalCardRefundTests.PassThroughTransactionManager()
      );
    }

    public WithdrawalCardRefundTests.FakeWithdrawalRepository Repo { get; }
    public WithdrawalCardRefundTests.FakeRefundRepository Refunds { get; }
    public WithdrawalCardRefundTests.FakeRefundGateway RefundGateway { get; }
    public ScriptedPayoutGateway PayNow { get; }
    public ManualSettlementGuard Manual { get; }
    public PayoutReconciler Reconciler { get; }
  }

  // answers GetPayoutStatus with one scripted status; null = the lookup fails
  private sealed class ScriptedPayoutGateway : IPayoutGateway
  {
    public PayoutStatus? Scripted { get; set; }

    public List<(string RequestId, string? ConfirmationNumber)> Asked { get; } = [];

    public Task<Result<PayoutConfirmation>> CreatePayout(PayoutRequest request) =>
      throw new NotImplementedException();

    public Task<Result<PayoutStatus>> GetPayoutStatus(
      string requestId,
      string? confirmationNumber
    )
    {
      Asked.Add((requestId, confirmationNumber));
      return Task.FromResult<Result<PayoutStatus>>(
        Scripted != null ? Scripted : new HttpRequestException("gateway timeout")
      );
    }
  }

  private static string Refused<T>(Result<T> actual)
  {
    actual.IsFailure().Should().BeTrue();
    return actual
      .FailureOrDefault()
      .Should()
      .BeOfType<InvalidWithdrawalOperationException>()
      .Which.Message;
  }

  private static Withdrawal Parked() =>
    Withdrawal(WithdrawStatus.RequireManualIntervention, WithdrawalMethod.CardRefund);

  private static Withdrawal Processing(
    WithdrawalMethod method,
    int attempt = 1,
    int reconcileAttempts = 0
  ) =>
    Withdrawal(
      WithdrawStatus.Processing,
      method,
      new WithdrawalPayout
      {
        ConfirmationNumber = method == WithdrawalMethod.PayNow ? "tr_1" : null,
        Fee = 4m,
        Attempt = attempt,
        ReconcileAttempts = reconcileAttempts,
      }
    );

  private static Withdrawal Withdrawal(
    WithdrawStatus status,
    WithdrawalMethod method,
    WithdrawalPayout? payout = null
  ) =>
    new()
    {
      Principal = new WithdrawalPrincipal
      {
        Id = Guid.NewGuid(),
        CreatedAt = DateTime.UtcNow.AddHours(-1),
        Status = new WithdrawalStatus { Status = status },
        Record = new WithdrawalRecord
        {
          Amount = Amount,
          Method = method,
          PayNowNumber = method == WithdrawalMethod.PayNow ? "91234567" : null,
        },
        Complete = null,
        Payout = payout,
      },
      Wallet = new WalletPrincipal
      {
        Id = Guid.NewGuid(),
        UserId = "user-1",
        Record = new WalletRecord
        {
          Usable = 0m,
          WithdrawReserve = Amount,
          BookingReserve = 0m,
        },
      },
      User = new UserPrincipal { Id = "user-1", Record = new UserRecord { Username = "tester" } },
      Completer = null,
    };

  // request id follows the production convention "{withdrawalId}-{attempt}-{index}"
  private static WithdrawalRefundFragment Fragment(
    Withdrawal w,
    int index,
    RefundFragmentStatus status,
    string? refundId
  ) =>
    new()
    {
      Id = Guid.NewGuid(),
      WithdrawalId = w.Principal.Id,
      PaymentId = Guid.NewGuid(),
      PaymentIntentId = "int_A",
      AirwallexRefundId = refundId,
      RequestId = $"{w.Principal.Id}-{w.Principal.Payout?.Attempt ?? 1}-{index}",
      Amount = 25m,
      Status = status,
      CreatedAt = DateTime.UtcNow.AddHours(-2),
      SettledAt = null,
    };

  private static GatewayRefund GatewayRefund(WithdrawalRefundFragment f, PayoutOutcome outcome) =>
    new()
    {
      Id = f.AirwallexRefundId ?? $"rf_{f.RequestId}",
      PaymentIntentId = f.PaymentIntentId,
      Amount = f.Amount,
      Outcome = outcome,
      AcquirerReferenceNumber = null,
      CreatedAt = DateTime.UtcNow.AddHours(-2),
      UpdatedAt = DateTime.UtcNow.AddHours(-2),
      RequestId = f.RequestId,
    };

  private static RefundStatus Status(PayoutOutcome outcome, string? gatewayStatus, string? arn) =>
    new()
    {
      Outcome = outcome,
      ConfirmationNumber = null,
      AcquirerReferenceNumber = arn,
      GatewayStatus = gatewayStatus,
    };
}
