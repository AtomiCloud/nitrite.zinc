using CSharp_Result;
using Domain.Booking;
using Domain.PayNow;
using Domain.Withdrawal;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace UnitTest.PayNow;

public sealed class FakeRefunds : IPayNowRefundRepository
{
  public readonly Dictionary<Guid, PayNowRefund> Rows = [];

  public PayNowRefund Add(PayNowRefundStatus status = PayNowRefundStatus.Due, decimal amount = 12m,
    PayNowRefundReason reason = PayNowRefundReason.Refunded, DateTime? payableAt = null, string phone = "+6591234567",
    int generation = 0, int attempts = 0, string? transferId = null)
  {
    var r = new PayNowRefund
    {
      Id = Guid.NewGuid(),
      BookingId = Guid.NewGuid(),
      OrderId = Guid.NewGuid(),
      UserId = "user-1",
      Amount = amount,
      Reason = reason,
      Status = status,
      PayeeLegalName = "Tan Wei Ming",
      PayeePhone = phone,
      Generation = generation,
      Attempts = attempts,
      TransferId = transferId,
      PayableAt = payableAt ?? DateTime.UtcNow.AddMinutes(-1),
      CreatedAt = DateTime.UtcNow.AddMinutes(-10),
      UpdatedAt = DateTime.UtcNow.AddMinutes(-10),
    };
    this.Rows[r.Id] = r;
    return r;
  }

  public Task<Result<PayNowRefund?>> Get(Guid id) =>
    Task.FromResult((Result<PayNowRefund?>)(this.Rows.TryGetValue(id, out var r) ? r : null));

  public Task<Result<IReadOnlyList<PayNowRefund>>> ListSendable(DateTime now, int limit) =>
    Task.FromResult(this.Rows.Values
      .Where(r => r.Status == PayNowRefundStatus.Due && r.PayableAt <= now && (r.NextAttemptAt == null || r.NextAttemptAt <= now))
      .Take(limit).ToList().AsReadOnly().ToResult<IReadOnlyList<PayNowRefund>>());

  public Task<Result<IReadOnlyList<PayNowRefund>>> ListInFlight(DateTime before, int limit) =>
    Task.FromResult(this.Rows.Values.Where(r => r.Status == PayNowRefundStatus.InFlight && r.UpdatedAt < before)
      .Take(limit).ToList().AsReadOnly().ToResult<IReadOnlyList<PayNowRefund>>());

  public Task<Result<IReadOnlyList<PayNowRefund>>> ListEmailDue(DateTime before, int limit) =>
    Task.FromResult(this.Rows.Values
      .Where(r => r.Status is PayNowRefundStatus.Settled or PayNowRefundStatus.ManuallyPaid && r.EmailSentAt == null)
      .Take(limit).ToList().AsReadOnly().ToResult<IReadOnlyList<PayNowRefund>>());

  public Task<Result<bool>> BeginAttempt(Guid id, int generation, DateTime next)
  {
    var r = this.Rows[id];
    if (r.Status != PayNowRefundStatus.Due || r.Generation != generation)
      return Task.FromResult(false.ToResult());
    this.Rows[id] = r with { Attempts = r.Attempts + 1, NextAttemptAt = next };
    return Task.FromResult(true.ToResult());
  }

  public Task<Result<bool>> Move(Guid id, PayNowRefundStatus from, int generation, PayNowRefundStatus to,
    string? transferId = null, string? failure = null, bool nextGeneration = false, DateTime? nextAttemptAt = null,
    string? manualReference = null)
  {
    var r = this.Rows[id];
    if (r.Status != from || r.Generation != generation)
      return Task.FromResult(false.ToResult());
    this.Rows[id] = r with
    {
      Status = to,
      TransferId = nextGeneration ? null : transferId ?? r.TransferId,
      FailureReason = failure ?? r.FailureReason,
      Generation = nextGeneration ? r.Generation + 1 : r.Generation,
      Attempts = nextGeneration ? 0 : r.Attempts,
      NextAttemptAt = nextAttemptAt ?? r.NextAttemptAt,
      SettledAt = to is PayNowRefundStatus.Settled or PayNowRefundStatus.ManuallyPaid ? DateTime.UtcNow : r.SettledAt,
      ManualReference = manualReference ?? r.ManualReference,
      UpdatedAt = DateTime.UtcNow,
    };
    return Task.FromResult(true.ToResult());
  }

  public Task<Result<Unit>> MarkEmailSent(Guid id, DateTime at)
  {
    this.Rows[id] = this.Rows[id] with { EmailSentAt = at };
    return Task.FromResult(new Unit().ToResult());
  }

  public Task<Result<PayNowRefund?>> MakePayable(Guid bookingId, DateTime at)
  {
    var r = this.Rows.Values.SingleOrDefault(x => x.BookingId == bookingId);
    if (r == null)
      return Task.FromResult((Result<PayNowRefund?>)(PayNowRefund?)null);
    this.Rows[r.Id] = r with { PayableAt = r.PayableAt ?? at };
    return Task.FromResult((Result<PayNowRefund?>)this.Rows[r.Id]);
  }

  public Task<Result<IReadOnlyList<PayNowRefund>>> Search(PayNowRefundStatus? status, string? userId, int limit, int skip) =>
    Task.FromResult(this.Rows.Values.Where(r => status == null || r.Status == status).Skip(skip).Take(limit).ToList()
      .AsReadOnly().ToResult<IReadOnlyList<PayNowRefund>>());

  public Task<Result<bool>> RetargetPayee(Guid id, PayNowPayee payee)
  {
    var r = this.Rows[id];
    if (r.Status == PayNowRefundStatus.InFlight)
      return Task.FromResult(false.ToResult());
    this.Rows[id] = r with { PayeeLegalName = payee.LegalName, PayeePhone = payee.Phone };
    return Task.FromResult(true.ToResult());
  }
}

public sealed class FakePayouts : IPayoutGateway
{
  public Func<PayoutRequest, Result<PayoutConfirmation>> OnCreate = r => new PayoutConfirmation { Id = "tr_" + r.RequestId };
  public Func<string, string?, Result<PayoutStatus>> OnStatus = (_, c) =>
    new PayoutStatus { Outcome = PayoutOutcome.InFlight, ConfirmationNumber = c };
  public readonly List<PayoutRequest> Created = [];
  public readonly List<string> Reads = [];

  public Task<Result<PayoutConfirmation>> CreatePayout(PayoutRequest request)
  {
    this.Created.Add(request);
    return Task.FromResult(this.OnCreate(request));
  }

  public Task<Result<PayoutStatus>> GetPayoutStatus(string requestId, string? confirmationNumber)
  {
    this.Reads.Add(requestId);
    return Task.FromResult(this.OnStatus(requestId, confirmationNumber));
  }
}

public sealed class FakeRefundMail : IPayNowRefundNotifier
{
  public readonly List<Guid> Sent = [];
  public bool Fail;

  public Task<Result<Unit>> RefundSent(PayNowRefund refund)
  {
    if (this.Fail)
      return Task.FromResult((Result<Unit>)new InvalidOperationException("smtp down"));
    this.Sent.Add(refund.Id);
    return Task.FromResult(new Unit().ToResult());
  }
}

public class PayNowRefundServiceTests
{
  private readonly FakeRefunds refunds = new();
  private readonly FakePayouts payouts = new();
  private readonly FakeRefundMail mail = new();
  private readonly PayNowPayee? profile = new("Tan Wei Ming", "+6598765432");

  private PayNowRefundService Service(bool autoSend = true) =>
    new(this.refunds, this.payouts, this.mail, new FakePayees(this.profile),
      new PayNowRefundSettings { AutoSend = autoSend, RetryAfter = TimeSpan.Zero },
      NullLogger<PayNowRefundService>.Instance);

  [Fact]
  public async Task A_due_refund_is_sent_to_the_snapshotted_payee_with_its_own_request_id()
  {
    var r = this.refunds.Add(amount: 12.5m);

    await this.Service().Sweep(10);

    var sent = this.payouts.Created.Single();
    sent.RequestId.Should().Be($"ssp_{r.Id:N}");
    sent.Amount.Should().Be(12.5m);
    sent.PayNowNumber.Should().Be("+6591234567");
    sent.LegalName.Should().Be("Tan Wei Ming");
    sent.Reference.Should().Be(PayNowRefundService.Reference);
    this.refunds.Rows[r.Id].Status.Should().Be(PayNowRefundStatus.InFlight);
    this.refunds.Rows[r.Id].TransferId.Should().Be($"tr_ssp_{r.Id:N}");
  }

  [Fact]
  public async Task With_auto_refund_off_nothing_is_sent_but_a_payout_in_flight_is_still_followed()
  {
    var due = this.refunds.Add();
    var moving = this.refunds.Add(PayNowRefundStatus.InFlight, transferId: "tr_1");
    this.payouts.OnStatus = (_, c) => new PayoutStatus { Outcome = PayoutOutcome.Settled, ConfirmationNumber = c };

    await this.Service(autoSend: false).Sweep(10);

    this.payouts.Created.Should().BeEmpty();
    this.refunds.Rows[due.Id].Status.Should().Be(PayNowRefundStatus.Due);
    this.refunds.Rows[moving.Id].Status.Should().Be(PayNowRefundStatus.Settled);
    this.mail.Sent.Should().Equal(moving.Id);
  }

  [Fact]
  public async Task A_terminated_refund_waits_until_KTMB_confirmed_the_cancellation()
  {
    var r = this.refunds.Add(reason: PayNowRefundReason.Terminated) with { PayableAt = null };
    this.refunds.Rows[r.Id] = r;

    await this.Service().Sweep(10);
    this.payouts.Created.Should().BeEmpty();

    await this.refunds.MakePayable(r.BookingId, DateTime.UtcNow.AddSeconds(-1));
    await this.Service().Sweep(10);
    this.payouts.Created.Should().ContainSingle();
  }

  [Fact]
  public async Task A_create_that_timed_out_but_landed_is_found_by_its_request_id_and_never_sent_twice()
  {
    var r = this.refunds.Add();
    this.payouts.OnCreate = _ => new HttpRequestException("timeout");
    this.payouts.OnStatus = (_, _) => new PayoutStatus { Outcome = PayoutOutcome.InFlight, ConfirmationNumber = "tr_9" };

    await this.Service().Sweep(10);

    this.payouts.Created.Should().ContainSingle();
    this.refunds.Rows[r.Id].Status.Should().Be(PayNowRefundStatus.InFlight);
    this.refunds.Rows[r.Id].TransferId.Should().Be("tr_9");
  }

  [Fact]
  public async Task A_create_that_never_landed_stays_due_and_is_retried_with_the_SAME_request_id()
  {
    var r = this.refunds.Add();
    this.payouts.OnCreate = _ => new HttpRequestException("down");
    this.payouts.OnStatus = (_, _) => new PayoutStatus { Outcome = PayoutOutcome.NotFound, ConfirmationNumber = null };

    await this.Service().Sweep(10);
    await this.Service().Sweep(10);

    this.payouts.Created.Select(c => c.RequestId).Should().Equal($"ssp_{r.Id:N}", $"ssp_{r.Id:N}");
    this.refunds.Rows[r.Id].Status.Should().Be(PayNowRefundStatus.Due);
    this.refunds.Rows[r.Id].Generation.Should().Be(0);
  }

  [Fact]
  public async Task A_payout_the_gateway_failed_is_retried_under_a_new_request_id_then_parked_after_three()
  {
    var r = this.refunds.Add(PayNowRefundStatus.InFlight, transferId: "tr_1");
    this.payouts.OnStatus = (_, _) => new PayoutStatus { Outcome = PayoutOutcome.Failed, ConfirmationNumber = "tr_x" };
    this.payouts.OnCreate = req => new PayoutConfirmation { Id = "tr_" + req.RequestId };

    await this.Service().Sweep(10); // gen 0 failed -> due gen 1
    this.refunds.Rows[r.Id].Status.Should().Be(PayNowRefundStatus.Due);
    this.refunds.Rows[r.Id].RequestId.Should().Be($"ssp_{r.Id:N}_1");

    for (var i = 0; i < 6; i++)
    {
      this.refunds.Rows[r.Id] = this.refunds.Rows[r.Id] with { UpdatedAt = DateTime.UtcNow.AddMinutes(-5) };
      await this.Service().Sweep(10);
    }

    this.refunds.Rows[r.Id].Status.Should().Be(PayNowRefundStatus.RequireManualIntervention);
    this.payouts.Created.Select(c => c.RequestId).Should().OnlyHaveUniqueItems();
    this.payouts.Created.Should().HaveCount(2, "gen 1 and gen 2 were sent; gen 2 failing parks it");
  }

  [Fact]
  public async Task A_refund_with_no_payee_left_is_parked_for_a_human()
  {
    var r = this.refunds.Add(phone: "");

    await this.Service().Sweep(10);

    this.payouts.Created.Should().BeEmpty();
    this.refunds.Rows[r.Id].Status.Should().Be(PayNowRefundStatus.RequireManualIntervention);
    this.refunds.Rows[r.Id].FailureReason.Should().Be("no_payee");
  }

  [Fact]
  public async Task A_refund_email_that_failed_is_sent_by_a_later_sweep_once()
  {
    var r = this.refunds.Add(PayNowRefundStatus.InFlight, transferId: "tr_1");
    this.payouts.OnStatus = (_, c) => new PayoutStatus { Outcome = PayoutOutcome.Settled, ConfirmationNumber = c };
    this.mail.Fail = true;
    await this.Service().Sweep(10);
    this.refunds.Rows[r.Id].EmailSentAt.Should().BeNull();

    this.mail.Fail = false;
    await this.Service().Sweep(10);
    await this.Service().Sweep(10);

    this.mail.Sent.Should().Equal(r.Id);
  }

  [Fact]
  public async Task A_payout_webhook_is_a_poke_the_gateway_decides()
  {
    var r = this.refunds.Add(PayNowRefundStatus.InFlight, transferId: "tr_1");
    this.payouts.OnStatus = (_, c) => new PayoutStatus { Outcome = PayoutOutcome.Settled, ConfirmationNumber = c };

    (await this.Service().OnPayoutEvent($"ssp_{r.Id:N}")).IsSuccess().Should().BeTrue();
    (await this.Service().OnPayoutEvent("ssp_garbage")).IsSuccess().Should().BeTrue();

    this.refunds.Rows[r.Id].Status.Should().Be(PayNowRefundStatus.Settled);
    this.payouts.Reads.Should().ContainSingle();
  }

  [Fact]
  public async Task Admin_retry_sends_to_the_customers_current_PayNow_details()
  {
    var r = this.refunds.Add(PayNowRefundStatus.RequireManualIntervention, generation: 2, transferId: "tr_old");
    this.payouts.OnStatus = (_, _) => new PayoutStatus { Outcome = PayoutOutcome.Failed, ConfirmationNumber = "tr_old" };

    var after = await this.Service().Retry(r.Id);

    after.Get().Status.Should().Be(PayNowRefundStatus.InFlight);
    this.payouts.Created.Single().PayNowNumber.Should().Be("+6598765432");
    this.payouts.Created.Single().RequestId.Should().Be($"ssp_{r.Id:N}_3");
  }

  [Fact]
  public async Task Admin_retry_never_mints_a_new_id_while_the_old_payout_is_alive()
  {
    var r = this.refunds.Add(PayNowRefundStatus.RequireManualIntervention, attempts: 10);
    this.payouts.OnStatus = (_, _) => new PayoutStatus { Outcome = PayoutOutcome.InFlight, ConfirmationNumber = "tr_live" };

    var after = await this.Service().Retry(r.Id);

    after.Get().Status.Should().Be(PayNowRefundStatus.InFlight);
    after.Get().TransferId.Should().Be("tr_live");
    this.payouts.Created.Should().BeEmpty();
  }

  [Fact]
  public async Task Marking_paid_by_hand_records_the_reference_and_emails_once()
  {
    var r = this.refunds.Add(PayNowRefundStatus.RequireManualIntervention);

    var after = await this.Service().MarkManuallyPaid(r.Id, " DBS-123 ");

    after.Get().Status.Should().Be(PayNowRefundStatus.ManuallyPaid);
    after.Get().ManualReference.Should().Be("DBS-123");
    this.mail.Sent.Should().Equal(r.Id);
    (await this.Service().MarkManuallyPaid(r.Id, "again")).FailureOrDefault().Should()
      .BeOfType<BookingSubmitException>().Which.Status.Should().Be(409);
  }

  [Fact]
  public async Task Marking_paid_by_hand_is_refused_while_a_payout_of_ours_is_alive()
  {
    var r = this.refunds.Add(PayNowRefundStatus.Failed, attempts: 1);
    this.payouts.OnStatus = (_, _) => new PayoutStatus { Outcome = PayoutOutcome.InFlight, ConfirmationNumber = "tr_live" };

    var after = await this.Service().MarkManuallyPaid(r.Id, "DBS-1");

    after.FailureOrDefault().Should().BeOfType<BookingSubmitException>().Which.Code.Should().Be("payout_alive");
    this.refunds.Rows[r.Id].Status.Should().Be(PayNowRefundStatus.Failed);
  }

  [Theory]
  [InlineData("ssp_0123456789abcdef0123456789abcdef", true)]
  [InlineData("ssp_0123456789abcdef0123456789abcdef_2", true)]
  [InlineData("ssn_0123456789abcdef0123456789abcdef", false)]
  [InlineData("0123456789abcdef0123456789abcdef", false)]
  [InlineData(null, false)]
  public void Only_our_refund_request_ids_are_recognised(string? id, bool ours) =>
    (PayNowRefundService.RefundId(id) != null).Should().Be(ours);

  [Theory]
  [InlineData(PayNowRefundReason.Cancelled)]
  [InlineData(PayNowRefundReason.Refunded)]
  [InlineData(PayNowRefundReason.Duplicate)]
  [InlineData(PayNowRefundReason.Terminated)]
  [InlineData(PayNowRefundReason.LatePaid)]
  public void Every_reason_has_an_email_sentence(PayNowRefundReason reason) =>
    PayNowRefundReasons.Sentence(reason).Should().NotBe("Your booking did not go ahead.");
}
