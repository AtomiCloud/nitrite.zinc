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
    int generation = 0, int attempts = 0, string? transferId = null, DateTime? sendingSince = null)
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
      SendingSince = sendingSince ?? (attempts > 0 ? DateTime.UtcNow.AddMinutes(-30) : null),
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

  public Task<Result<IReadOnlyList<PayNowRefund>>> ListStale(PayNowRefundStatus status, DateTime before, int limit) =>
    Task.FromResult(this.Rows.Values.Where(r => r.Status == status && r.UpdatedAt < before)
      .OrderBy(r => r.UpdatedAt).Take(limit).ToList().AsReadOnly().ToResult<IReadOnlyList<PayNowRefund>>());

  public readonly Dictionary<Guid, DateTime> EmailClaims = [];

  public Task<Result<IReadOnlyList<PayNowRefund>>> ListEmailDue(DateTime now, int limit) =>
    Task.FromResult(this.Rows.Values
      .Where(r => r.Status is PayNowRefundStatus.Settled or PayNowRefundStatus.ManuallyPaid && r.EmailSentAt == null
        && (!this.EmailClaims.TryGetValue(r.Id, out var until) || until < now))
      .Take(limit).ToList().AsReadOnly().ToResult<IReadOnlyList<PayNowRefund>>());

  public Task<Result<bool>> ClaimEmail(Guid id, DateTime now, DateTime until)
  {
    if (this.Rows[id].EmailSentAt != null || this.EmailClaims.TryGetValue(id, out var held) && held >= now)
      return Task.FromResult(false.ToResult());
    this.EmailClaims[id] = until;
    return Task.FromResult(true.ToResult());
  }

  public Task<Result<bool>> Claim(Guid id, int generation, DateTime now, DateTime next)
  {
    var r = this.Rows[id];
    if (r.Status != PayNowRefundStatus.Due || r.Generation != generation || r.PayableAt == null || r.PayableAt > now
      || r.NextAttemptAt > now)
      return Task.FromResult(false.ToResult());
    this.Rows[id] = r with
    {
      Status = PayNowRefundStatus.Sending, Attempts = r.Attempts + 1, SendingSince = r.SendingSince ?? now,
      NextAttemptAt = next, UpdatedAt = now,
    };
    return Task.FromResult(true.ToResult());
  }

  public Task<Result<bool>> Move(Guid id, PayNowRefundStatus from, int generation, PayNowRefundStatus to,
    string? transferId = null, string? failure = null, bool nextGeneration = false, DateTime? nextAttemptAt = null,
    string? manualReference = null, PayNowPayee? payee = null, int? attempts = null)
  {
    var r = this.Rows[id];
    if (r.Status != from || r.Generation != generation || attempts != null && r.Attempts != attempts)
      return Task.FromResult(false.ToResult());
    this.Rows[id] = r with
    {
      Status = to,
      TransferId = nextGeneration ? null : transferId ?? r.TransferId,
      FailureReason = failure ?? r.FailureReason,
      Generation = nextGeneration ? r.Generation + 1 : r.Generation,
      Attempts = nextGeneration ? 0 : r.Attempts,
      SendingSince = nextGeneration ? null : r.SendingSince,
      NextAttemptAt = nextAttemptAt ?? r.NextAttemptAt,
      SettledAt = to is PayNowRefundStatus.Settled or PayNowRefundStatus.ManuallyPaid ? DateTime.UtcNow : r.SettledAt,
      ManualReference = manualReference ?? r.ManualReference,
      PayeeLegalName = payee?.LegalName ?? r.PayeeLegalName,
      PayeePhone = payee?.Phone ?? r.PayeePhone,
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


}

public sealed class FakePayouts : IPayoutGateway
{
  public Func<PayoutRequest, Result<PayoutConfirmation>> OnCreate = r => new PayoutConfirmation { Id = "tr_" + r.RequestId };
  public Func<string, string?, Result<PayoutStatus>> OnStatus = (_, c) =>
    new PayoutStatus { Outcome = PayoutOutcome.InFlight, ConfirmationNumber = c };
  public Func<PayoutRequest, Task>? DuringCreate;
  public readonly List<PayoutRequest> Created = [];
  public readonly List<string> Reads = [];

  public Task<Result<PayoutConfirmation>> CreatePayout(PayoutRequest request)
  {
    this.Created.Add(request);
    return this.Create(request);
  }

  private async Task<Result<PayoutConfirmation>> Create(PayoutRequest request)
  {
    if (this.DuringCreate != null)
      await this.DuringCreate(request);
    return this.OnCreate(request);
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
      new PayNowRefundSettings { AutoSend = autoSend, RetryAfter = TimeSpan.Zero, MaxRetryAfter = TimeSpan.Zero },
      NullLogger<PayNowRefundService>.Instance);

  private static PayoutStatus Status(PayoutOutcome o, string? conf = "tr_1", string? requestId = null) =>
    new() { Outcome = o, ConfirmationNumber = o == PayoutOutcome.NotFound ? null : conf, RequestId = requestId };

  private void Age(Guid id) =>
    this.refunds.Rows[id] = this.refunds.Rows[id] with { UpdatedAt = DateTime.UtcNow.AddMinutes(-5) };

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
    this.refunds.Rows[r.Id].SendingSince.Should().NotBeNull();
  }

  [Fact]
  public async Task While_a_create_is_in_progress_no_other_sender_and_no_admin_can_touch_the_refund()
  {
    var r = this.refunds.Add();
    var reserves = new List<Result<PayNowRefund>>();
    this.payouts.DuringCreate = async _ =>
    {
      this.refunds.Rows[r.Id].Status.Should().Be(PayNowRefundStatus.Sending);
      this.payouts.DuringCreate = null;
      await this.Service().Sweep(10); // a second sweeper
      reserves.Add(await this.Service().ReserveManual(r.Id));
      reserves.Add(await this.Service().Retry(r.Id));
    };

    await this.Service().Sweep(10);

    this.payouts.Created.Should().ContainSingle("only the sender that claimed the row creates a payout");
    reserves[0].FailureOrDefault().Should().BeOfType<BookingSubmitException>().Which.Code.Should().Be("refund_not_open");
    reserves[1].FailureOrDefault().Should().BeOfType<BookingSubmitException>().Which.Code.Should().Be("refund_not_retryable");
    this.refunds.Rows[r.Id].Status.Should().Be(PayNowRefundStatus.InFlight);
  }

  [Fact]
  public async Task With_auto_refund_off_nothing_is_sent_but_payouts_already_made_are_still_followed()
  {
    var due = this.refunds.Add();
    var moving = this.refunds.Add(PayNowRefundStatus.InFlight, transferId: "tr_1", attempts: 1);
    var unknown = this.refunds.Add(PayNowRefundStatus.Sending, attempts: 1);
    this.payouts.OnStatus = (req, c) => req == moving.RequestId
      ? Status(PayoutOutcome.Settled, c)
      : Status(PayoutOutcome.InFlight, "tr_9");

    await this.Service(autoSend: false).Sweep(10);

    this.payouts.Created.Should().BeEmpty();
    this.refunds.Rows[due.Id].Status.Should().Be(PayNowRefundStatus.Due);
    this.refunds.Rows[moving.Id].Status.Should().Be(PayNowRefundStatus.Settled);
    this.refunds.Rows[unknown.Id].Status.Should().Be(PayNowRefundStatus.InFlight, "a create of unknown outcome is resolved by a read");
    this.mail.Sent.Should().Equal(moving.Id);
  }

  [Fact]
  public async Task A_terminated_refund_waits_until_KTMB_confirmed_the_cancellation()
  {
    var r = this.refunds.Add(reason: PayNowRefundReason.Terminated) with { PayableAt = null };
    this.refunds.Rows[r.Id] = r;

    await this.Service().Sweep(10);
    this.payouts.Created.Should().BeEmpty();
    (await this.Service().Retry(r.Id)).FailureOrDefault().Should().BeOfType<BookingSubmitException>()
      .Which.Code.Should().Be("refund_not_payable");
    (await this.Service().ReserveManual(r.Id)).FailureOrDefault().Should().BeOfType<BookingSubmitException>()
      .Which.Code.Should().Be("refund_not_payable");

    await this.refunds.MakePayable(r.BookingId, DateTime.UtcNow.AddSeconds(-1));
    await this.Service().Sweep(10);
    this.payouts.Created.Should().ContainSingle();
  }

  [Fact]
  public async Task A_create_that_timed_out_but_landed_is_found_by_its_request_id_and_never_sent_twice()
  {
    var r = this.refunds.Add();
    this.payouts.OnCreate = _ => new HttpRequestException("timeout");
    this.payouts.OnStatus = (_, _) => Status(PayoutOutcome.InFlight, "tr_9");

    await this.Service().Sweep(10);

    this.payouts.Created.Should().ContainSingle();
    this.refunds.Rows[r.Id].Status.Should().Be(PayNowRefundStatus.InFlight);
    this.refunds.Rows[r.Id].TransferId.Should().Be("tr_9");
  }

  [Fact]
  public async Task A_create_whose_outcome_cannot_be_read_stays_Sending_and_is_resolved_later()
  {
    var r = this.refunds.Add();
    this.payouts.OnCreate = _ => new HttpRequestException("timeout");
    this.payouts.OnStatus = (_, _) => new HttpRequestException("still down");

    await this.Service().Sweep(10);
    this.refunds.Rows[r.Id].Status.Should().Be(PayNowRefundStatus.Sending);

    this.payouts.OnStatus = (_, _) => Status(PayoutOutcome.Settled, "tr_5");
    this.Age(r.Id);
    await this.Service().Sweep(10);

    this.refunds.Rows[r.Id].Status.Should().Be(PayNowRefundStatus.Settled);
    this.payouts.Created.Should().ContainSingle();
  }

  [Fact]
  public async Task A_create_that_never_landed_is_retried_with_the_SAME_request_id_inside_the_dedup_window()
  {
    var r = this.refunds.Add();
    this.payouts.OnCreate = _ => new HttpRequestException("down");
    this.payouts.OnStatus = (_, _) => Status(PayoutOutcome.NotFound);

    await this.Service().Sweep(10);
    await this.Service().Sweep(10);

    this.payouts.Created.Select(c => c.RequestId).Should().Equal($"ssp_{r.Id:N}", $"ssp_{r.Id:N}");
    this.refunds.Rows[r.Id].Status.Should().Be(PayNowRefundStatus.Due);
    this.refunds.Rows[r.Id].Generation.Should().Be(0);
  }

  [Fact]
  public async Task Past_the_dedup_window_an_unknown_outcome_is_never_sent_again()
  {
    var r = this.refunds.Add(PayNowRefundStatus.Sending, attempts: 4, sendingSince: DateTime.UtcNow.AddDays(-7));
    this.payouts.OnStatus = (_, _) => Status(PayoutOutcome.NotFound);

    await this.Service().Sweep(10);

    this.refunds.Rows[r.Id].Status.Should().Be(PayNowRefundStatus.RequireManualIntervention);
    this.refunds.Rows[r.Id].FailureReason.Should().Be("outcome_unknown");
    this.payouts.Created.Should().BeEmpty();
    (await this.Service().Retry(r.Id)).FailureOrDefault().Should().BeOfType<BookingSubmitException>()
      .Which.Code.Should().Be("outcome_unknown");
  }

  [Fact]
  public async Task A_payout_the_gateway_failed_waits_for_a_human_and_is_never_reminted_automatically()
  {
    var r = this.refunds.Add(PayNowRefundStatus.InFlight, transferId: "tr_1", attempts: 1);
    this.payouts.OnStatus = (_, _) => Status(PayoutOutcome.Failed);

    for (var i = 0; i < 3; i++)
    {
      this.Age(r.Id);
      await this.Service().Sweep(10);
    }

    this.refunds.Rows[r.Id].Status.Should().Be(PayNowRefundStatus.Failed);
    this.payouts.Created.Should().BeEmpty();
  }

  [Fact]
  public async Task Admin_retry_of_a_failed_payout_mints_the_next_id_to_the_customers_current_details()
  {
    var r = this.refunds.Add(PayNowRefundStatus.Failed, generation: 1, attempts: 1, transferId: "tr_old");
    this.payouts.OnStatus = (req, c) => req == r.RequestId ? Status(PayoutOutcome.Failed, "tr_old") : Status(PayoutOutcome.InFlight, c);

    var after = await this.Service().Retry(r.Id);

    after.Get().Status.Should().Be(PayNowRefundStatus.InFlight);
    this.payouts.Created.Single().RequestId.Should().Be($"ssp_{r.Id:N}_2");
    this.payouts.Created.Single().PayNowNumber.Should().Be("+6598765432");
  }

  [Fact]
  public async Task Admin_retry_of_an_attempted_create_that_never_landed_keeps_the_id_AND_the_payee()
  {
    var r = this.refunds.Add(PayNowRefundStatus.RequireManualIntervention, attempts: 2);
    this.payouts.OnStatus = (req, c) => this.payouts.Created.Count == 0 ? Status(PayoutOutcome.NotFound) : Status(PayoutOutcome.InFlight, c);

    var after = await this.Service().Retry(r.Id);

    after.IsSuccess().Should().BeTrue();
    this.payouts.Created.Single().RequestId.Should().Be($"ssp_{r.Id:N}");
    this.payouts.Created.Single().PayNowNumber.Should().Be("+6591234567", "the same request id always carries the same payee");
  }

  [Fact]
  public async Task Admin_retry_never_mints_a_new_id_while_the_old_payout_is_alive()
  {
    var r = this.refunds.Add(PayNowRefundStatus.RequireManualIntervention, attempts: 3);
    this.payouts.OnStatus = (_, _) => Status(PayoutOutcome.InFlight, "tr_live");

    var after = await this.Service().Retry(r.Id);

    after.Get().Status.Should().Be(PayNowRefundStatus.InFlight);
    after.Get().TransferId.Should().Be("tr_live");
    this.payouts.Created.Should().BeEmpty();
  }

  [Fact]
  public async Task Paying_by_hand_needs_a_reservation_first_and_the_sender_never_touches_a_reserved_refund()
  {
    var r = this.refunds.Add(PayNowRefundStatus.RequireManualIntervention);

    (await this.Service().MarkManuallyPaid(r.Id, "DBS-1")).FailureOrDefault().Should().BeOfType<BookingSubmitException>()
      .Which.Code.Should().Be("refund_not_reserved");
    (await this.Service().ReserveManual(r.Id)).Get().Status.Should().Be(PayNowRefundStatus.ManualPending);
    await this.Service().Sweep(10);
    this.payouts.Created.Should().BeEmpty();

    var after = await this.Service().MarkManuallyPaid(r.Id, " DBS-123 ");

    after.Get().Status.Should().Be(PayNowRefundStatus.ManuallyPaid);
    after.Get().ManualReference.Should().Be("DBS-123");
    this.mail.Sent.Should().Equal(r.Id);
    (await this.Service().MarkManuallyPaid(r.Id, "again")).FailureOrDefault().Should()
      .BeOfType<BookingSubmitException>().Which.Status.Should().Be(409);
  }

  [Fact]
  public async Task A_reservation_is_refused_while_a_payout_of_ours_is_alive()
  {
    var r = this.refunds.Add(PayNowRefundStatus.Failed, attempts: 1);
    this.payouts.OnStatus = (_, _) => Status(PayoutOutcome.InFlight, "tr_live");

    var after = await this.Service().ReserveManual(r.Id);

    after.FailureOrDefault().Should().BeOfType<BookingSubmitException>().Which.Code.Should().Be("payout_alive");
    this.refunds.Rows[r.Id].Status.Should().Be(PayNowRefundStatus.Failed);
  }

  [Fact]
  public async Task A_reservation_is_refused_when_the_payout_lookup_fails()
  {
    var r = this.refunds.Add(PayNowRefundStatus.Failed, attempts: 1);
    this.payouts.OnStatus = (_, _) => new HttpRequestException("down");

    (await this.Service().ReserveManual(r.Id)).IsFailure().Should().BeTrue();
    this.refunds.Rows[r.Id].Status.Should().Be(PayNowRefundStatus.Failed);
  }

  [Fact]
  public async Task A_lookup_that_answers_with_another_transfer_is_not_an_answer()
  {
    var r = this.refunds.Add(PayNowRefundStatus.InFlight, transferId: "tr_1", attempts: 1);
    this.payouts.OnStatus = (_, _) => Status(PayoutOutcome.Settled, "tr_x", requestId: "ssp_someone_else");

    await this.Service().Sweep(10);

    this.refunds.Rows[r.Id].Status.Should().Be(PayNowRefundStatus.InFlight);
    this.mail.Sent.Should().BeEmpty();
  }

  [Fact]
  public async Task A_settled_payout_later_reported_failed_goes_to_a_human_and_is_not_resent()
  {
    var r = this.refunds.Add(PayNowRefundStatus.Settled, transferId: "tr_1", attempts: 1);
    this.payouts.OnStatus = (_, _) => Status(PayoutOutcome.Failed);

    await this.Service().OnPayoutEvent(r.RequestId);

    this.refunds.Rows[r.Id].Status.Should().Be(PayNowRefundStatus.RequireManualIntervention);
    this.refunds.Rows[r.Id].FailureReason.Should().Be("paid_then_failed");
    this.payouts.Created.Should().BeEmpty();
  }

  [Fact]
  public async Task An_earlier_generation_found_paid_after_all_goes_to_a_human()
  {
    var r = this.refunds.Add(PayNowRefundStatus.InFlight, generation: 1, transferId: "tr_2", attempts: 1);
    this.payouts.OnStatus = (_, _) => Status(PayoutOutcome.Settled, "tr_1");

    await this.Service().OnPayoutEvent($"ssp_{r.Id:N}");

    this.refunds.Rows[r.Id].Status.Should().Be(PayNowRefundStatus.RequireManualIntervention);
    this.refunds.Rows[r.Id].FailureReason.Should().Be("earlier_payout_alive");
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
  public async Task A_refund_email_is_claimed_sent_once_and_retried_after_a_failure()
  {
    var r = this.refunds.Add(PayNowRefundStatus.InFlight, transferId: "tr_1", attempts: 1);
    this.payouts.OnStatus = (_, c) => Status(PayoutOutcome.Settled, c);
    this.mail.Fail = true;
    await this.Service().Sweep(10);
    this.refunds.Rows[r.Id].EmailSentAt.Should().BeNull();

    this.mail.Fail = false;
    await this.Service().Sweep(10);
    this.mail.Sent.Should().BeEmpty("the failed sender's claim still holds");

    this.refunds.EmailClaims[r.Id] = DateTime.UtcNow.AddMinutes(-1);
    await this.Service().Sweep(10);
    await this.Service().Sweep(10);
    this.mail.Sent.Should().Equal(r.Id);
  }

  [Fact]
  public async Task A_payout_webhook_is_a_poke_the_gateway_decides()
  {
    var r = this.refunds.Add(PayNowRefundStatus.InFlight, transferId: "tr_1", attempts: 1);
    this.payouts.OnStatus = (_, c) => Status(PayoutOutcome.Settled, c);

    (await this.Service().OnPayoutEvent($"ssp_{r.Id:N}")).IsSuccess().Should().BeTrue();
    (await this.Service().OnPayoutEvent("ssp_garbage")).IsSuccess().Should().BeTrue();

    this.refunds.Rows[r.Id].Status.Should().Be(PayNowRefundStatus.Settled);
    this.payouts.Reads.Should().ContainSingle();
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
