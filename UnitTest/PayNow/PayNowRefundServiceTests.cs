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
  public readonly Dictionary<Guid, DateTime> EmailClaims = [];
  public readonly HashSet<Guid> ConfirmedCancellations = [];

  public PayNowRefund Add(PayNowRefundStatus status = PayNowRefundStatus.Due, decimal amount = 12m,
    PayNowRefundReason reason = PayNowRefundReason.Refunded, DateTime? payableAt = null, string phone = "+6591234567",
    int generation = 0, int attempts = 0, string? transferId = null, DateTime? sendingSince = null,
    DateTime? sendingUntil = null, string? failure = null, bool notPayable = false)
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
      FailureReason = failure,
      SendingSince = sendingSince ?? (attempts > 0 ? DateTime.UtcNow.AddMinutes(-30) : null),
      SendingUntil = sendingUntil ?? (attempts > 0 ? DateTime.UtcNow.AddMinutes(-25) : null),
      PayableAt = notPayable ? null : payableAt ?? DateTime.UtcNow.AddMinutes(-1),
      CreatedAt = DateTime.UtcNow.AddMinutes(-60),
      UpdatedAt = DateTime.UtcNow.AddMinutes(-60),
    };
    this.Rows[r.Id] = r;
    return r;
  }

  private void Bump(Guid id, Func<PayNowRefund, PayNowRefund> f) =>
    this.Rows[id] = f(this.Rows[id]) with { Version = this.Rows[id].Version + 1 };

  public Task<Result<PayNowRefund?>> Get(Guid id) =>
    Task.FromResult((Result<PayNowRefund?>)(this.Rows.TryGetValue(id, out var r) ? r : null));

  public Task<Result<int>> HealPayable(DateTime now)
  {
    var n = 0;
    foreach (var r in this.Rows.Values.Where(r => r.PayableAt == null).ToList())
      if (r.Reason != PayNowRefundReason.Terminated || this.ConfirmedCancellations.Contains(r.BookingId))
      {
        this.Bump(r.Id, x => x with { PayableAt = now });
        n++;
      }
    return Task.FromResult(n.ToResult());
  }

  private Task<Result<IReadOnlyList<PayNowRefund>>> List(Func<PayNowRefund, bool> p, int limit) =>
    Task.FromResult(this.Rows.Values.Where(p).OrderBy(r => r.UpdatedAt).Take(limit).ToList().AsReadOnly()
      .ToResult<IReadOnlyList<PayNowRefund>>());

  public Task<Result<IReadOnlyList<PayNowRefund>>> ListSendable(DateTime now, DateTime dedupeCutoff, int limit) =>
    this.List(r => r.Status == PayNowRefundStatus.Due && r.PayableAt <= now && (r.NextAttemptAt == null || r.NextAttemptAt <= now)
      && (r.SendingSince == null || r.SendingSince > dedupeCutoff), limit);

  public Task<Result<IReadOnlyList<PayNowRefund>>> ListStale(PayNowRefundStatus status, DateTime before, int limit) =>
    this.List(r => r.Status == status && r.UpdatedAt < before, limit);

  public Task<Result<IReadOnlyList<PayNowRefund>>> ListAttempted(DateTime before, DateTime since, int limit) =>
    this.List(r => r.Status is PayNowRefundStatus.Due or PayNowRefundStatus.Failed or PayNowRefundStatus.RequireManualIntervention
        or PayNowRefundStatus.ManualPending or PayNowRefundStatus.ManuallyPaid or PayNowRefundStatus.Settled
      && r.UpdatedAt < before
      && ((r.SendingSince != null && (r.SendingSince > since || r.Status == PayNowRefundStatus.Due))
        || (r.Generation > 0 && r.CreatedAt > since)), limit);

  public Task<Result<IReadOnlyList<PayNowRefund>>> ListEmailDue(DateTime now, int limit) =>
    this.List(r => r.Status is PayNowRefundStatus.Settled or PayNowRefundStatus.ManuallyPaid && r.EmailSentAt == null
      && (!this.EmailClaims.TryGetValue(r.Id, out var until) || until < now), limit);

  public Task<Result<bool>> Claim(Guid id, int version, DateTime now, DateTime leaseUntil, DateTime next, DateTime dedupeCutoff)
  {
    var r = this.Rows[id];
    if (r.Status != PayNowRefundStatus.Due || r.Version != version || r.PayableAt == null || r.PayableAt > now
      || r.NextAttemptAt > now || r.SendingSince <= dedupeCutoff)
      return Task.FromResult(false.ToResult());
    this.Bump(id, x => x with
    {
      Status = PayNowRefundStatus.Sending, Attempts = x.Attempts + 1, SendingSince = x.SendingSince ?? now,
      SendingUntil = leaseUntil, NextAttemptAt = next, UpdatedAt = now,
    });
    return Task.FromResult(true.ToResult());
  }

  public Task<Result<bool>> Move(Guid id, PayNowRefundStatus from, int version, PayNowRefundStatus to,
    string? transferId = null, string? failure = null, bool nextGeneration = false, DateTime? nextAttemptAt = null,
    string? manualReference = null, PayNowPayee? payee = null)
  {
    var r = this.Rows[id];
    if (r.Status != from || r.Version != version)
      return Task.FromResult(false.ToResult());
    this.Bump(id, x => x with
    {
      Status = to,
      TransferId = nextGeneration ? null : transferId ?? x.TransferId,
      FailureReason = failure ?? x.FailureReason,
      Generation = nextGeneration ? x.Generation + 1 : x.Generation,
      Attempts = nextGeneration ? 0 : x.Attempts,
      SendingSince = nextGeneration ? null : x.SendingSince,
      SendingUntil = nextGeneration ? null : x.SendingUntil,
      NextAttemptAt = nextAttemptAt ?? x.NextAttemptAt,
      SettledAt = to is PayNowRefundStatus.Settled or PayNowRefundStatus.ManuallyPaid && from != to ? DateTime.UtcNow : x.SettledAt,
      ManualReference = manualReference ?? x.ManualReference,
      PayeeLegalName = payee?.LegalName ?? x.PayeeLegalName,
      PayeePhone = payee?.Phone ?? x.PayeePhone,
      UpdatedAt = DateTime.UtcNow,
    });
    return Task.FromResult(true.ToResult());
  }

  public Task<Result<bool>> ClaimEmail(Guid id, int version, DateTime now, DateTime until)
  {
    var r = this.Rows[id];
    if (r.Version != version || r.Status is not (PayNowRefundStatus.Settled or PayNowRefundStatus.ManuallyPaid) || r.EmailSentAt != null
      || this.EmailClaims.TryGetValue(id, out var held) && held >= now)
      return Task.FromResult(false.ToResult());
    this.EmailClaims[id] = until;
    return Task.FromResult(true.ToResult());
  }

  public Task<Result<bool>> MarkEmailSent(Guid id, DateTime at, DateTime until)
  {
    if (!this.EmailClaims.TryGetValue(id, out var held) || held != until || this.Rows[id].EmailSentAt != null)
      return Task.FromResult(false.ToResult());
    this.Rows[id] = this.Rows[id] with { EmailSentAt = at };
    return Task.FromResult(true.ToResult());
  }

  public Task<Result<bool>> RecordTransfer(Guid id, int generation, string transferId)
  {
    var r = this.Rows[id];
    if (r.Generation != generation || r.TransferId != null)
      return Task.FromResult(false.ToResult());
    this.Bump(id, x => x with { TransferId = transferId, UpdatedAt = DateTime.UtcNow });
    return Task.FromResult(true.ToResult());
  }

  public Task<Result<bool>> EmailClaimHeld(Guid id, int version, DateTime until, DateTime now)
  {
    var r = this.Rows[id];
    return Task.FromResult((r.Version == version && r.Status is PayNowRefundStatus.Settled or PayNowRefundStatus.ManuallyPaid
      && r.EmailSentAt == null && this.EmailClaims.TryGetValue(id, out var held) && held == until && until > now).ToResult());
  }

  public Task<Result<PayNowRefund?>> MakePayable(Guid bookingId, DateTime at)
  {
    var r = this.Rows.Values.SingleOrDefault(x => x.BookingId == bookingId);
    if (r == null)
      return Task.FromResult((Result<PayNowRefund?>)(PayNowRefund?)null);
    if (r.PayableAt == null)
      this.Bump(r.Id, x => x with { PayableAt = at });
    return Task.FromResult((Result<PayNowRefund?>)this.Rows[r.Id]);
  }

  public Task<Result<IReadOnlyList<PayNowRefund>>> Search(PayNowRefundStatus? status, string? userId, int limit, int skip) =>
    Task.FromResult(this.Rows.Values.Where(r => status == null || r.Status == status).Skip(skip).Take(limit).ToList()
      .AsReadOnly().ToResult<IReadOnlyList<PayNowRefund>>());
}

public sealed class FakePayouts : IPayoutGateway
{
  public Func<PayoutRequest, Result<PayoutConfirmation>> OnCreate = r => new PayoutConfirmation { Id = "tr_" + r.RequestId };
  // by default the gateway answers about the request id it was asked for
  public Func<string, string?, Result<PayoutStatus>> OnStatus = (req, c) =>
    new PayoutStatus { Outcome = PayoutOutcome.InFlight, ConfirmationNumber = c ?? "tr_x", RequestId = req };
  public Func<PayoutRequest, Task>? DuringCreate;
  public Func<PayoutRequest, Task>? BeforeDispatch;
  public readonly List<PayoutRequest> Created = [];
  public readonly List<string> Reads = [];

  public readonly List<PayoutRequest> Refused = [];

  public async Task<Result<PayoutConfirmation>> CreatePayout(PayoutRequest request)
  {
    // like the real gateway: the claim is re-checked after the login, right before dispatch
    if (this.BeforeDispatch != null)
      await this.BeforeDispatch(request);
    if (request.StillOwned != null && !await request.StillOwned())
    {
      this.Refused.Add(request);
      return new InvalidOperationException("claim revoked");
    }
    this.Created.Add(request);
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

  public Func<Task>? BeforeTransport;

  public async Task<Result<Unit>> RefundSent(PayNowRefund refund, Func<Task<bool>>? stillValid = null)
  {
    if (this.BeforeTransport != null)
      await this.BeforeTransport();
    if (stillValid != null && !await stillValid())
      return new InvalidOperationException("claim lost");
    if (this.Fail)
      return new InvalidOperationException("smtp down");
    this.Sent.Add(refund.Id);
    return new Unit();
  }
}

public class PayNowRefundServiceTests
{
  private readonly FakeRefunds refunds = new();
  private readonly FakePayouts payouts = new();
  private readonly FakeRefundMail mail = new();
  private readonly PayNowPayee? profile = new("Tan Wei Ming", "+6598765432");
  private TimeProvider clock = TimeProvider.System;

  private PayNowRefundService Service(bool autoSend = true) =>
    new(this.refunds, this.payouts, this.mail, new FakePayees(this.profile),
      new PayNowRefundSettings { AutoSend = autoSend, RetryAfter = TimeSpan.Zero, MaxRetryAfter = TimeSpan.Zero },
      NullLogger<PayNowRefundService>.Instance, this.clock);

  // the gateway's answer about the request id it was asked for
  private static PayoutStatus St(string requestId, PayoutOutcome o, string? conf = "tr_1") =>
    new() { Outcome = o, ConfirmationNumber = o == PayoutOutcome.NotFound ? null : conf, RequestId = o == PayoutOutcome.NotFound ? null : requestId };

  private void Age(Guid id, int minutes = 30) =>
    this.refunds.Rows[id] = this.refunds.Rows[id] with { UpdatedAt = DateTime.UtcNow.AddMinutes(-minutes) };

  private static string Code(Result<PayNowRefund> r) =>
    r.FailureOrDefault().Should().BeOfType<BookingSubmitException>().Subject.Code;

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
    var now = this.refunds.Rows[r.Id];
    now.Status.Should().Be(PayNowRefundStatus.InFlight);
    now.TransferId.Should().Be($"tr_ssp_{r.Id:N}");
    now.SendingSince.Should().NotBeNull();
    now.SendingUntil.Should().NotBeNull();
  }

  [Fact]
  public async Task While_a_create_runs_no_other_worker_resolver_or_admin_can_touch_the_refund()
  {
    var r = this.refunds.Add();
    var answers = new List<Result<PayNowRefund>>();
    this.payouts.DuringCreate = async _ =>
    {
      this.payouts.DuringCreate = null;
      this.payouts.OnStatus = (req, _) => St(req, PayoutOutcome.NotFound);
      this.Age(r.Id); // looks stale, but the lease is not over
      await this.Service().Sweep(10);
      answers.Add(await this.Service().ReserveManual(r.Id));
      answers.Add(await this.Service().Retry(r.Id));
      this.refunds.Rows[r.Id].Status.Should().Be(PayNowRefundStatus.Sending, "nobody decides 'not found' inside the lease");
    };

    await this.Service().Sweep(10);

    this.payouts.Created.Should().ContainSingle();
    Code(answers[0]).Should().Be("refund_not_open");
    Code(answers[1]).Should().Be("refund_not_retryable");
    this.refunds.Rows[r.Id].Status.Should().Be(PayNowRefundStatus.InFlight);
  }

  [Fact]
  public async Task A_worker_with_an_old_snapshot_never_sends_the_old_payee()
  {
    var r = this.refunds.Add();
    var stale = this.refunds.Rows[r.Id];
    // an admin retargets it (never attempted) meanwhile: the version moves on
    await this.refunds.Move(r.Id, PayNowRefundStatus.Due, stale.Version, PayNowRefundStatus.Due,
      payee: new PayNowPayee("New Name", "+6588887777"));

    await this.Service().Send(stale);

    this.payouts.Created.Should().BeEmpty("the claim is fenced on the version the worker read");
    await this.Service().Sweep(10);
    this.payouts.Created.Single().PayNowNumber.Should().Be("+6588887777");
  }

  [Fact]
  public async Task A_stale_read_never_settles_a_newer_row()
  {
    var r = this.refunds.Add(PayNowRefundStatus.Sending, attempts: 1);
    var stale = this.refunds.Rows[r.Id];
    await this.refunds.Move(r.Id, PayNowRefundStatus.Sending, stale.Version, PayNowRefundStatus.Failed, failure: "payout_failed");
    this.payouts.OnStatus = (req, c) => St(req, PayoutOutcome.Settled, "tr_old");

    await this.Service().Resolve(stale, own: false);

    this.refunds.Rows[r.Id].Status.Should().Be(PayNowRefundStatus.Failed);
    this.mail.Sent.Should().BeEmpty();
  }

  [Fact]
  public async Task With_auto_refund_off_nothing_is_sent_but_payouts_already_made_are_still_followed()
  {
    var due = this.refunds.Add();
    var moving = this.refunds.Add(PayNowRefundStatus.InFlight, transferId: "tr_1", attempts: 1);
    var unknown = this.refunds.Add(PayNowRefundStatus.Sending, attempts: 1);
    this.payouts.OnStatus = (req, c) => req == moving.RequestId ? St(req, PayoutOutcome.Settled, c) : St(req, PayoutOutcome.InFlight, "tr_9");

    await this.Service(autoSend: false).Sweep(10);

    this.payouts.Created.Should().BeEmpty();
    this.refunds.Rows[due.Id].Status.Should().Be(PayNowRefundStatus.Due);
    this.refunds.Rows[moving.Id].Status.Should().Be(PayNowRefundStatus.Settled);
    this.refunds.Rows[unknown.Id].Status.Should().Be(PayNowRefundStatus.InFlight);
    this.mail.Sent.Should().Equal(moving.Id);
  }

  [Fact]
  public async Task An_attempt_believed_not_sent_that_landed_late_is_picked_up_even_with_auto_refund_off()
  {
    var lateDue = this.refunds.Add(PayNowRefundStatus.Due, attempts: 1);
    var lateFailed = this.refunds.Add(PayNowRefundStatus.Failed, attempts: 1, failure: "payout_failed");
    this.payouts.OnStatus = (req, c) => St(req, PayoutOutcome.Settled, "tr_late");

    await this.Service(autoSend: false).Sweep(10);

    this.refunds.Rows[lateDue.Id].Status.Should().Be(PayNowRefundStatus.Settled);
    this.refunds.Rows[lateFailed.Id].Status.Should().Be(PayNowRefundStatus.Settled);
    this.payouts.Created.Should().BeEmpty();
  }

  [Fact]
  public async Task A_refund_written_without_payability_heals_itself()
  {
    var plain = this.refunds.Add(notPayable: true);
    var terminated = this.refunds.Add(reason: PayNowRefundReason.Terminated, notPayable: true);
    var waiting = this.refunds.Add(reason: PayNowRefundReason.Terminated, notPayable: true);
    this.refunds.ConfirmedCancellations.Add(terminated.BookingId);

    await this.Service().Sweep(10);

    this.payouts.Created.Select(c => c.RequestId).Should().BeEquivalentTo([plain.RequestId, terminated.RequestId]);
    this.refunds.Rows[waiting.Id].Status.Should().Be(PayNowRefundStatus.Due);
    Code(await this.Service().Retry(waiting.Id)).Should().Be("refund_not_payable");
    Code(await this.Service().ReserveManual(waiting.Id)).Should().Be("refund_not_payable");
  }

  [Fact]
  public async Task A_create_that_timed_out_but_landed_is_found_by_its_request_id_and_never_sent_twice()
  {
    var r = this.refunds.Add();
    this.payouts.OnCreate = _ => new HttpRequestException("timeout");
    this.payouts.OnStatus = (req, _) => St(req, PayoutOutcome.InFlight, "tr_9");

    await this.Service().Sweep(10);

    this.payouts.Created.Should().ContainSingle();
    this.refunds.Rows[r.Id].Status.Should().Be(PayNowRefundStatus.InFlight);
    this.refunds.Rows[r.Id].TransferId.Should().Be("tr_9");
  }

  [Fact]
  public async Task A_create_whose_outcome_cannot_be_read_stays_Sending_and_is_resolved_after_its_lease()
  {
    var fake = new UnitTest.Cards.FakeClock(DateTimeOffset.UtcNow);
    this.clock = fake;
    var r = this.refunds.Add();
    this.payouts.OnCreate = _ => new HttpRequestException("timeout");
    this.payouts.OnStatus = (_, _) => new HttpRequestException("still down");

    await this.Service().Sweep(10);
    this.refunds.Rows[r.Id].Status.Should().Be(PayNowRefundStatus.Sending);

    this.payouts.OnStatus = (req, _) => St(req, PayoutOutcome.Settled, "tr_5");
    this.Age(r.Id);
    fake.Advance(TimeSpan.FromMinutes(6));
    await this.Service().Sweep(10);

    this.refunds.Rows[r.Id].Status.Should().Be(PayNowRefundStatus.Settled);
    this.payouts.Created.Should().ContainSingle();
  }

  [Fact]
  public async Task A_create_that_never_landed_is_retried_with_the_SAME_request_id_inside_the_dedup_window()
  {
    var r = this.refunds.Add();
    this.payouts.OnCreate = _ => new HttpRequestException("down");
    this.payouts.OnStatus = (req, _) => St(req, PayoutOutcome.NotFound);

    await this.Service().Sweep(10);
    await this.Service().Sweep(10);

    this.payouts.Created.Select(c => c.RequestId).Should().Equal($"ssp_{r.Id:N}", $"ssp_{r.Id:N}");
    this.refunds.Rows[r.Id].Status.Should().Be(PayNowRefundStatus.Due);
    this.refunds.Rows[r.Id].Generation.Should().Be(0);
  }

  [Fact]
  public async Task Past_the_dedup_window_an_attempted_refund_is_never_POSTed_again()
  {
    var due = this.refunds.Add(PayNowRefundStatus.Due, attempts: 3, sendingSince: DateTime.UtcNow.AddDays(-8));
    var sending = this.refunds.Add(PayNowRefundStatus.Sending, attempts: 4, sendingSince: DateTime.UtcNow.AddDays(-7));
    this.payouts.OnStatus = (req, _) => St(req, PayoutOutcome.NotFound);

    await this.Service().Sweep(10);
    await this.Service().Send(this.refunds.Rows[due.Id]);

    this.payouts.Created.Should().BeEmpty();
    this.refunds.Rows[due.Id].Status.Should().Be(PayNowRefundStatus.RequireManualIntervention);
    this.refunds.Rows[sending.Id].Status.Should().Be(PayNowRefundStatus.RequireManualIntervention);
    this.refunds.Rows[sending.Id].FailureReason.Should().Be("outcome_unknown");
    Code(await this.Service().Retry(sending.Id)).Should().Be("outcome_unknown");
  }

  [Fact]
  public async Task A_payout_the_gateway_failed_waits_for_a_human_and_is_never_reminted_automatically()
  {
    var r = this.refunds.Add(PayNowRefundStatus.InFlight, transferId: "tr_1", attempts: 1);
    this.payouts.OnStatus = (req, _) => St(req, PayoutOutcome.Failed);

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
    this.payouts.OnStatus = (req, c) => this.payouts.Created.Count == 0 ? St(req, PayoutOutcome.Failed) : St(req, PayoutOutcome.InFlight, c);

    var after = await this.Service().Retry(r.Id);

    after.Get().Status.Should().Be(PayNowRefundStatus.InFlight);
    this.payouts.Reads.Should().Contain($"ssp_{r.Id:N}", "every earlier generation is checked first");
    this.payouts.Created.Single().RequestId.Should().Be($"ssp_{r.Id:N}_2");
    this.payouts.Created.Single().PayNowNumber.Should().Be("+6598765432");
  }

  [Fact]
  public async Task An_earlier_generation_alive_blocks_retry_and_manual_payment_for_good()
  {
    var r = this.refunds.Add(PayNowRefundStatus.Failed, generation: 1, attempts: 1);
    this.payouts.OnStatus = (req, c) => req == $"ssp_{r.Id:N}" ? St(req, PayoutOutcome.Settled, "tr_0") : St(req, PayoutOutcome.Failed);

    Code(await this.Service().Retry(r.Id)).Should().Be("payout_alive");
    this.refunds.Rows[r.Id].FailureReason.Should().Be("earlier_payout_alive");
    Code(await this.Service().Retry(r.Id)).Should().Be("refund_escalated");
    Code(await this.Service().ReserveManual(r.Id)).Should().Be("refund_escalated");
    this.payouts.Created.Should().BeEmpty();
  }

  [Fact]
  public async Task An_earlier_generation_found_paid_by_a_webhook_goes_to_a_human()
  {
    var r = this.refunds.Add(PayNowRefundStatus.InFlight, generation: 1, transferId: "tr_2", attempts: 1);
    this.payouts.OnStatus = (req, _) => St(req, PayoutOutcome.Settled, "tr_1");

    await this.Service().OnPayoutEvent($"ssp_{r.Id:N}");

    this.refunds.Rows[r.Id].Status.Should().Be(PayNowRefundStatus.RequireManualIntervention);
    this.refunds.Rows[r.Id].FailureReason.Should().Be("earlier_payout_alive");
  }

  [Fact]
  public async Task Admin_retry_of_an_attempted_create_that_never_landed_keeps_the_id_AND_the_payee()
  {
    var r = this.refunds.Add(PayNowRefundStatus.RequireManualIntervention, attempts: 2);
    this.payouts.OnStatus = (req, c) => this.payouts.Created.Count == 0 ? St(req, PayoutOutcome.NotFound) : St(req, PayoutOutcome.InFlight, c);

    (await this.Service().Retry(r.Id)).IsSuccess().Should().BeTrue();

    this.payouts.Created.Single().RequestId.Should().Be($"ssp_{r.Id:N}");
    this.payouts.Created.Single().PayNowNumber.Should().Be("+6591234567", "the same request id always carries the same payee");
  }

  [Fact]
  public async Task Admin_retry_never_mints_a_new_id_while_the_old_payout_is_alive()
  {
    var r = this.refunds.Add(PayNowRefundStatus.RequireManualIntervention, attempts: 3);
    this.payouts.OnStatus = (req, _) => St(req, PayoutOutcome.InFlight, "tr_live");

    var after = await this.Service().Retry(r.Id);

    after.Get().Status.Should().Be(PayNowRefundStatus.InFlight);
    after.Get().TransferId.Should().Be("tr_live");
    this.payouts.Created.Should().BeEmpty();
  }

  [Fact]
  public async Task Paying_by_hand_needs_an_exclusive_reservation_first()
  {
    var r = this.refunds.Add(PayNowRefundStatus.RequireManualIntervention);

    Code(await this.Service().MarkManuallyPaid(r.Id, "DBS-1")).Should().Be("refund_not_reserved");
    (await this.Service().ReserveManual(r.Id)).Get().Status.Should().Be(PayNowRefundStatus.ManualPending);
    Code(await this.Service().Retry(r.Id)).Should().Be("refund_not_retryable");
    Code(await this.Service().ReserveManual(r.Id)).Should().Be("refund_not_open");
    await this.Service().Sweep(10);
    this.payouts.Created.Should().BeEmpty();

    var after = await this.Service().MarkManuallyPaid(r.Id, " DBS-123 ");

    after.Get().Status.Should().Be(PayNowRefundStatus.ManuallyPaid);
    after.Get().ManualReference.Should().Be("DBS-123");
    this.mail.Sent.Should().Equal(r.Id);
  }

  [Fact]
  public async Task A_reservation_can_be_released_and_then_retried()
  {
    var r = this.refunds.Add(PayNowRefundStatus.RequireManualIntervention);
    await this.Service().ReserveManual(r.Id);

    (await this.Service().ReleaseManual(r.Id)).Get().Status.Should().Be(PayNowRefundStatus.RequireManualIntervention);
    (await this.Service().Retry(r.Id)).Get().Status.Should().Be(PayNowRefundStatus.InFlight);
  }

  [Fact]
  public async Task A_payout_alive_while_reserved_or_after_paying_by_hand_goes_to_a_human()
  {
    var reserved = this.refunds.Add(PayNowRefundStatus.ManualPending, attempts: 1);
    var paid = this.refunds.Add(PayNowRefundStatus.ManuallyPaid, attempts: 1);
    this.payouts.OnStatus = (req, _) => St(req, PayoutOutcome.Settled, "tr_late");

    await this.Service().OnPayoutEvent(reserved.RequestId);
    await this.Service().OnPayoutEvent(paid.RequestId);

    this.refunds.Rows[reserved.Id].FailureReason.Should().Be("payout_alive_while_reserved");
    this.refunds.Rows[paid.Id].FailureReason.Should().Be("double_paid");
  }

  [Fact]
  public async Task A_late_payout_under_a_reservation_is_caught_by_the_sweep_without_a_webhook()
  {
    var reserved = this.refunds.Add(PayNowRefundStatus.ManualPending, attempts: 1);
    var paid = this.refunds.Add(PayNowRefundStatus.ManuallyPaid, attempts: 1);
    this.payouts.OnStatus = (req, _) => St(req, PayoutOutcome.InFlight, "tr_late");

    await this.Service(autoSend: false).Sweep(10);

    this.refunds.Rows[reserved.Id].FailureReason.Should().Be("payout_alive_while_reserved");
    this.refunds.Rows[paid.Id].FailureReason.Should().Be("double_paid");
  }

  [Fact]
  public async Task A_reservation_is_refused_while_a_payout_of_ours_is_alive_or_unreadable()
  {
    var alive = this.refunds.Add(PayNowRefundStatus.Failed, attempts: 1);
    this.payouts.OnStatus = (req, _) => St(req, PayoutOutcome.InFlight, "tr_live");
    Code(await this.Service().ReserveManual(alive.Id)).Should().Be("payout_alive");

    this.payouts.OnStatus = (_, _) => new HttpRequestException("down");
    (await this.Service().ReserveManual(alive.Id)).IsFailure().Should().BeTrue();
    this.refunds.Rows[alive.Id].Status.Should().Be(PayNowRefundStatus.Failed);
  }

  [Fact]
  public async Task A_lookup_that_does_not_name_our_request_id_is_not_an_answer()
  {
    var other = this.refunds.Add(PayNowRefundStatus.InFlight, transferId: "tr_1", attempts: 1);
    var unnamed = this.refunds.Add(PayNowRefundStatus.InFlight, transferId: "tr_2", attempts: 1);
    this.payouts.OnStatus = (req, c) => new PayoutStatus
    {
      Outcome = PayoutOutcome.Settled, ConfirmationNumber = c, RequestId = req == other.RequestId ? "ssp_someone_else" : null,
    };

    await this.Service().Sweep(10);

    this.refunds.Rows[other.Id].Status.Should().Be(PayNowRefundStatus.InFlight);
    this.refunds.Rows[unnamed.Id].Status.Should().Be(PayNowRefundStatus.InFlight);
    this.mail.Sent.Should().BeEmpty();
  }

  [Fact]
  public async Task A_settled_payout_later_reported_failed_goes_to_a_human_and_is_not_resent()
  {
    var r = this.refunds.Add(PayNowRefundStatus.Settled, transferId: "tr_1", attempts: 1);
    this.payouts.OnStatus = (req, _) => St(req, PayoutOutcome.Failed);

    await this.Service().OnPayoutEvent(r.RequestId);

    this.refunds.Rows[r.Id].Status.Should().Be(PayNowRefundStatus.RequireManualIntervention);
    this.refunds.Rows[r.Id].FailureReason.Should().Be("paid_then_failed");
    this.payouts.Created.Should().BeEmpty();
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
    this.payouts.OnStatus = (req, c) => St(req, PayoutOutcome.Settled, c);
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
    this.payouts.OnStatus = (req, c) => St(req, PayoutOutcome.Settled, c);

    (await this.Service().OnPayoutEvent($"ssp_{r.Id:N}")).IsSuccess().Should().BeTrue();
    (await this.Service().OnPayoutEvent("ssp_garbage")).IsSuccess().Should().BeTrue();

    this.refunds.Rows[r.Id].Status.Should().Be(PayNowRefundStatus.Settled);
    this.payouts.Reads.Should().ContainSingle();
  }

  [Fact]
  public async Task The_create_carries_a_deadline_inside_its_lease()
  {
    var r = this.refunds.Add();
    await this.Service().Sweep(10);
    var sent = this.payouts.Created.Single();
    var row = this.refunds.Rows[r.Id];
    sent.NotAfter.Should().NotBeNull();
    sent.NotAfter!.Value.Should().BeBefore(row.SendingUntil!.Value);
  }

  [Fact]
  public async Task An_escalation_that_loses_a_race_is_retried_against_the_new_state()
  {
    var r = this.refunds.Add(PayNowRefundStatus.Settled, transferId: "tr_1", attempts: 1);
    this.payouts.OnStatus = (req, _) =>
    {
      // a concurrent change (another sweeper's touch) lands while we read
      var x = this.refunds.Rows[r.Id];
      this.refunds.Rows[r.Id] = x with { Version = x.Version + 1 };
      return St(req, PayoutOutcome.Failed);
    };

    await this.Service().OnPayoutEvent(r.RequestId);

    this.refunds.Rows[r.Id].Status.Should().Be(PayNowRefundStatus.RequireManualIntervention);
    this.refunds.Rows[r.Id].FailureReason.Should().Be("paid_then_failed");
  }

  [Fact]
  public async Task The_sweep_finds_a_returned_payout_and_an_earlier_generation_alive_without_a_webhook()
  {
    var returned = this.refunds.Add(PayNowRefundStatus.Settled, transferId: "tr_1", attempts: 1);
    var reminted = this.refunds.Add(PayNowRefundStatus.Due, generation: 1);
    this.payouts.OnStatus = (req, _) => req == returned.RequestId ? St(req, PayoutOutcome.Failed)
      : req == $"ssp_{reminted.Id:N}" ? St(req, PayoutOutcome.Settled, "tr_0") : St(req, PayoutOutcome.NotFound);

    await this.Service(autoSend: false).Sweep(10);

    this.refunds.Rows[returned.Id].FailureReason.Should().Be("paid_then_failed");
    this.refunds.Rows[reminted.Id].FailureReason.Should().Be("earlier_payout_alive");
    this.refunds.Rows[reminted.Id].Status.Should().Be(PayNowRefundStatus.RequireManualIntervention);
  }

  [Fact]
  public async Task A_dormant_attempted_refund_past_the_lookup_window_is_parked_without_a_read()
  {
    var r = this.refunds.Add(PayNowRefundStatus.Due, attempts: 2, sendingSince: DateTime.UtcNow.AddDays(-40));

    await this.Service(autoSend: false).Sweep(10);

    this.refunds.Rows[r.Id].Status.Should().Be(PayNowRefundStatus.RequireManualIntervention);
    this.refunds.Rows[r.Id].FailureReason.Should().Be("outcome_unknown");
    this.payouts.Reads.Should().BeEmpty();
  }

  [Fact]
  public async Task A_payout_that_vanished_from_the_gateway_goes_to_a_human()
  {
    var fresh = this.refunds.Add(PayNowRefundStatus.InFlight, transferId: "tr_1", attempts: 1);
    var old = this.refunds.Add(PayNowRefundStatus.InFlight, transferId: "tr_2", attempts: 1, sendingSince: DateTime.UtcNow.AddDays(-2));
    this.payouts.OnStatus = (req, _) => St(req, PayoutOutcome.NotFound);

    await this.Service().Sweep(10);

    this.refunds.Rows[fresh.Id].Status.Should().Be(PayNowRefundStatus.InFlight);
    this.refunds.Rows[old.Id].FailureReason.Should().Be("payout_vanished");
  }

  [Fact]
  public async Task Paying_by_hand_waits_past_the_last_creates_lease_and_a_settle_margin()
  {
    var r = this.refunds.Add(PayNowRefundStatus.RequireManualIntervention, attempts: 1,
      sendingUntil: DateTime.UtcNow.AddMinutes(-2));
    this.payouts.OnStatus = (req, _) => St(req, PayoutOutcome.NotFound);

    Code(await this.Service().ReserveManual(r.Id)).Should().Be("refund_busy");
    this.refunds.Rows[r.Id] = this.refunds.Rows[r.Id] with { SendingUntil = DateTime.UtcNow.AddMinutes(-6) };
    (await this.Service().ReserveManual(r.Id)).Get().Status.Should().Be(PayNowRefundStatus.ManualPending);
  }

  [Fact]
  public async Task A_refund_email_describes_the_version_it_claimed()
  {
    var r = this.refunds.Add(PayNowRefundStatus.Settled, transferId: "tr_1", attempts: 1);
    var stale = this.refunds.Rows[r.Id];
    await this.refunds.Move(r.Id, PayNowRefundStatus.Settled, stale.Version, PayNowRefundStatus.RequireManualIntervention,
      failure: "paid_then_failed");
    (await this.refunds.ClaimEmail(r.Id, stale.Version, DateTime.UtcNow, DateTime.UtcNow.AddMinutes(5))).Get().Should().BeFalse();
    (await this.refunds.MarkEmailSent(r.Id, DateTime.UtcNow, DateTime.UtcNow)).Get().Should().BeFalse("no claim held");
  }

  [Fact]
  public async Task A_later_generation_is_never_sent_while_an_earlier_one_is_alive_or_unknown()
  {
    var alive = this.refunds.Add(PayNowRefundStatus.Due, generation: 1);
    var unknown = this.refunds.Add(PayNowRefundStatus.Due, generation: 1);
    this.payouts.OnStatus = (req, _) => req == $"ssp_{alive.Id:N}" ? St(req, PayoutOutcome.InFlight, "tr_0")
      : req == $"ssp_{unknown.Id:N}" ? St(req, PayoutOutcome.NotFound) : St(req, PayoutOutcome.InFlight);

    await this.Service().Sweep(10);

    this.payouts.Created.Should().BeEmpty();
    this.refunds.Rows[alive.Id].FailureReason.Should().Be("earlier_payout_alive");
    this.refunds.Rows[unknown.Id].FailureReason.Should().Be("earlier_payout_unknown");
  }

  [Fact]
  public async Task An_in_flight_later_generation_still_watches_its_earlier_ones()
  {
    var r = this.refunds.Add(PayNowRefundStatus.InFlight, generation: 2, transferId: "tr_2", attempts: 1);
    this.payouts.OnStatus = (req, _) => req == $"ssp_{r.Id:N}" ? new HttpRequestException("down")
      : req == $"ssp_{r.Id:N}_1" ? St(req, PayoutOutcome.Settled, "tr_1") : St(req, PayoutOutcome.InFlight, "tr_2");

    await this.Service().Sweep(10);

    this.payouts.Reads.Should().Contain($"ssp_{r.Id:N}_1", "one failed read never hides the next generation");
    this.refunds.Rows[r.Id].FailureReason.Should().Be("earlier_payout_alive");
  }

  [Fact]
  public async Task A_claim_revoked_during_the_gateway_login_is_never_dispatched()
  {
    var r = this.refunds.Add();
    this.payouts.BeforeDispatch = async _ =>
    {
      var x = this.refunds.Rows[r.Id];
      await this.refunds.Move(r.Id, x.Status, x.Version, PayNowRefundStatus.RequireManualIntervention, failure: "earlier_payout_alive");
    };

    await this.Service().Sweep(10);

    this.payouts.Created.Should().BeEmpty();
    this.payouts.Refused.Should().ContainSingle();
  }

  [Fact]
  public async Task A_payout_Airwallex_once_had_is_not_proven_dead_by_its_absence()
  {
    var known = this.refunds.Add(PayNowRefundStatus.Failed, attempts: 1, transferId: "tr_1");
    var vanished = this.refunds.Add(PayNowRefundStatus.RequireManualIntervention, attempts: 1, transferId: "tr_2",
      failure: "payout_vanished");
    this.payouts.OnStatus = (req, _) => St(req, PayoutOutcome.NotFound);

    Code(await this.Service().ReserveManual(known.Id)).Should().Be("outcome_unknown");
    Code(await this.Service().ReserveManual(vanished.Id)).Should().Be("refund_escalated");
    Code(await this.Service().Retry(vanished.Id)).Should().Be("refund_escalated");
  }

  [Fact]
  public async Task A_failed_transfer_seen_once_is_remembered_so_its_later_absence_never_allows_paying_by_hand()
  {
    var lost = this.refunds.Add(PayNowRefundStatus.Sending, attempts: 1);
    var watched = this.refunds.Add(PayNowRefundStatus.Failed, attempts: 1);
    this.payouts.OnStatus = (req, _) => St(req, PayoutOutcome.Failed, "tr_f_" + req[^4..]);

    await this.Service(autoSend: false).Sweep(10);

    this.refunds.Rows[lost.Id].Status.Should().Be(PayNowRefundStatus.Failed);
    this.refunds.Rows[lost.Id].TransferId.Should().NotBeNull();
    this.refunds.Rows[watched.Id].TransferId.Should().NotBeNull();
    this.payouts.OnStatus = (req, _) => St(req, PayoutOutcome.NotFound);
    Code(await this.Service().ReserveManual(lost.Id)).Should().Be("outcome_unknown");
    Code(await this.Service().ReserveManual(watched.Id)).Should().Be("outcome_unknown");
  }

  [Fact]
  public async Task A_reservation_keeps_every_transfer_it_saw_so_release_never_reopens_paying_by_hand()
  {
    var alive = this.refunds.Add(PayNowRefundStatus.RequireManualIntervention, attempts: 1);
    var failed = this.refunds.Add(PayNowRefundStatus.RequireManualIntervention, attempts: 1);
    this.payouts.OnStatus = (req, _) => req == alive.RequestId ? St(req, PayoutOutcome.InFlight, "tr_alive") : St(req, PayoutOutcome.Failed, "tr_failed");

    Code(await this.Service().ReserveManual(alive.Id)).Should().Be("payout_alive");
    this.refunds.Rows[alive.Id].TransferId.Should().Be("tr_alive");
    (await this.Service().ReserveManual(failed.Id)).Get().TransferId.Should().Be("tr_failed");
    await this.Service().ReleaseManual(failed.Id);

    this.payouts.OnStatus = (req, _) => St(req, PayoutOutcome.NotFound);
    Code(await this.Service().ReserveManual(alive.Id)).Should().Be("outcome_unknown");
    Code(await this.Service().ReserveManual(failed.Id)).Should().Be("outcome_unknown");
  }

  [Fact]
  public async Task A_confirmed_transfer_is_recorded_even_when_its_version_fence_is_lost()
  {
    var monitored = this.refunds.Add(PayNowRefundStatus.Failed, attempts: 1);
    var resolving = this.refunds.Add(PayNowRefundStatus.Sending, attempts: 1);
    var reserving = this.refunds.Add(PayNowRefundStatus.RequireManualIntervention, attempts: 1);
    this.payouts.OnStatus = (req, _) =>
    {
      // a concurrent touch lands on every row while each read runs
      foreach (var id in this.refunds.Rows.Keys.ToList())
        this.refunds.Rows[id] = this.refunds.Rows[id] with { Version = this.refunds.Rows[id].Version + 1 };
      return St(req, PayoutOutcome.Failed, "tr_" + req[^6..]);
    };

    await this.Service(autoSend: false).Sweep(10);
    await this.Service().ReserveManual(reserving.Id);

    this.refunds.Rows[monitored.Id].TransferId.Should().NotBeNull();
    this.refunds.Rows[resolving.Id].TransferId.Should().NotBeNull();
    this.refunds.Rows[reserving.Id].TransferId.Should().NotBeNull();
  }

  [Fact]
  public async Task A_reservation_never_adopts_a_row_escalated_while_its_evidence_was_recorded()
  {
    var r = this.refunds.Add(PayNowRefundStatus.RequireManualIntervention, attempts: 1);
    this.payouts.OnStatus = (req, _) =>
    {
      var x = this.refunds.Rows[r.Id];
      // a same-status escalation lands while the reservation reads the gateway
      this.refunds.Rows[r.Id] = x with { Version = x.Version + 1, FailureReason = "earlier_payout_alive" };
      return St(req, PayoutOutcome.Failed, "tr_f");
    };

    Code(await this.Service().ReserveManual(r.Id)).Should().Be("refund_moved");

    this.refunds.Rows[r.Id].Status.Should().Be(PayNowRefundStatus.RequireManualIntervention);
    this.refunds.Rows[r.Id].FailureReason.Should().Be("earlier_payout_alive");
    this.refunds.Rows[r.Id].TransferId.Should().Be("tr_f", "the evidence is kept even when the reservation is refused");
  }

  [Fact]
  public async Task A_transfer_is_never_recorded_against_another_generation()
  {
    var r = this.refunds.Add(PayNowRefundStatus.Due, generation: 1);

    (await this.refunds.RecordTransfer(r.Id, 0, "tr_old")).Get().Should().BeFalse();
    this.refunds.Rows[r.Id].TransferId.Should().BeNull();
  }

  [Fact]
  public async Task A_refund_email_is_not_handed_to_the_transport_once_its_refund_changed()
  {
    var r = this.refunds.Add(PayNowRefundStatus.InFlight, transferId: "tr_1", attempts: 1);
    this.payouts.OnStatus = (req, c) => St(req, PayoutOutcome.Settled, c);
    this.mail.BeforeTransport = async () =>
    {
      this.mail.BeforeTransport = null;
      var x = this.refunds.Rows[r.Id];
      await this.refunds.Move(r.Id, x.Status, x.Version, PayNowRefundStatus.RequireManualIntervention, failure: "paid_then_failed");
    };

    await this.Service().Sweep(10);

    this.mail.Sent.Should().BeEmpty();
    this.refunds.Rows[r.Id].EmailSentAt.Should().BeNull();
  }

  [Fact]
  public async Task A_paid_refunds_date_is_kept_by_later_rechecks()
  {
    var r = this.refunds.Add(PayNowRefundStatus.InFlight, transferId: "tr_1", attempts: 1);
    this.payouts.OnStatus = (req, c) => St(req, PayoutOutcome.Settled, c);
    await this.Service().Sweep(10);
    var paidAt = this.refunds.Rows[r.Id].SettledAt;
    paidAt.Should().NotBeNull();

    this.refunds.Rows[r.Id] = this.refunds.Rows[r.Id] with { UpdatedAt = DateTime.UtcNow.AddHours(-1) };
    await Task.Delay(5);
    await this.Service().Sweep(10);

    this.payouts.Reads.Should().HaveCountGreaterThan(1, "the settled payout was re-checked");
    this.refunds.Rows[r.Id].SettledAt.Should().Be(paidAt);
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
