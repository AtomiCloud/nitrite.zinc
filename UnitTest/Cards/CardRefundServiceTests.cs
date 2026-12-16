using System.Reflection;
using App.Modules.Cards.API.V1;
using App.StartUp.Registry;
using CSharp_Result;
using Domain.Booking;
using Domain.Card;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace UnitTest.Cards;

public sealed class FakeRefundRepo : ICardRefundRepository
{
  public readonly List<CardRefund> Rows = [];
  public readonly Dictionary<Guid, int> Backoffs = [];
  public bool ChargeCaptured = true;
  public bool FailSetSendAmount;

  private void Put(CardRefund r) => this.Rows[this.Rows.FindIndex(x => x.Id == r.Id)] = r;

  public Task<Result<CardRefund?>> RecordDue(Guid bookingId, decimal amount)
  {
    if (this.Rows.FirstOrDefault(x => x.BookingId == bookingId) is { } e)
      return Task.FromResult(((CardRefund?)e).ToResult());
    if (!this.ChargeCaptured)
      return Task.FromResult(((CardRefund?)null).ToResult());
    var r = new CardRefund
    {
      Id = Guid.NewGuid(),
      CardChargeId = Guid.NewGuid(),
      BookingId = bookingId,
      UserId = "user-1",
      Amount = amount,
      CapturedAmount = 100m,
      Status = CardRefundStatus.Due,
      IntentId = "int_1",
      SavedCardId = Guid.NewGuid(),
      CreatedAt = DateTime.UtcNow.AddHours(-1),
      UpdatedAt = DateTime.UtcNow.AddHours(-1),
    };
    this.Rows.Add(r);
    return Task.FromResult(((CardRefund?)r).ToResult());
  }

  public Task<Result<CardRefund?>> StartRequest(Guid bookingId, string attemptId)
  {
    var r = this.Rows.FirstOrDefault(x => x.BookingId == bookingId && x.Status == CardRefundStatus.Due);
    if (r == null)
      return Task.FromResult(((CardRefund?)null).ToResult());
    var moved = r with { Status = CardRefundStatus.Requested };
    this.Put(moved);
    return Task.FromResult(((CardRefund?)moved).ToResult());
  }

  public Task<Result<CardRefund?>> Get(Guid id) => Task.FromResult(this.Rows.FirstOrDefault(x => x.Id == id).ToResult());

  public Task<Result<bool>> SetSendAmount(Guid id, int generation, decimal amount)
  {
    if (this.FailSetSendAmount)
      return Task.FromResult(((Result<bool>)new InvalidOperationException("db write failed")));
    var r = this.Rows.FirstOrDefault(x => x.Id == id && x.Generation == generation && x.Status == CardRefundStatus.Requested && x.AirwallexRefundId == null && x.RequestedAmount == null && amount > 0 && amount < x.Amount);
    if (r == null)
      return Task.FromResult(false.ToResult());
    this.Put(r with { RequestedAmount = amount });
    return Task.FromResult(true.ToResult());
  }

  public Task<Result<CardRefund?>> GetForBooking(Guid bookingId) => Task.FromResult(this.Rows.FirstOrDefault(x => x.BookingId == bookingId).ToResult());

  public Task<Result<CardRefund?>> Apply(Guid id, int generation, CardRefundStatus to, string? gatewayRefundId, string? arn, string? reason)
  {
    var r = this.Rows.FirstOrDefault(x => x.Id == id && x.Generation == generation);
    var ok = r != null && (
      (to == CardRefundStatus.Accepted && r.Status == CardRefundStatus.Requested)
      || (to == CardRefundStatus.Settled && r.Status is CardRefundStatus.Requested or CardRefundStatus.Accepted)
      || (to == CardRefundStatus.Failed && r.Status is CardRefundStatus.Requested or CardRefundStatus.Accepted));
    if (!ok)
      return Task.FromResult(((CardRefund?)null).ToResult());
    var moved = r! with { Status = to, AirwallexRefundId = gatewayRefundId ?? r.AirwallexRefundId, Arn = arn ?? r.Arn, FailureReason = to == CardRefundStatus.Failed || (to == CardRefundStatus.Settled && reason != null) ? reason : r.FailureReason };
    this.Put(moved);
    return Task.FromResult(((CardRefund?)moved).ToResult());
  }

  public bool? LastReopenNewKey;

  public Task<Result<bool>> Reopen(Guid id, int generation, bool newRequestId = false)
  {
    var r = this.Rows.FirstOrDefault(x => x.Id == id && x.Status == CardRefundStatus.Failed && x.Generation == generation);
    if (r == null)
      return Task.FromResult(false.ToResult());
    this.LastReopenNewKey = newRequestId;
    this.Put(
      r with
      {
        Status = CardRefundStatus.Requested,
        Attempts = 0,
        Generation = newRequestId ? r.Generation + 1 : r.Generation,
        AirwallexRefundId = newRequestId ? null : r.AirwallexRefundId,
        RequestedAmount = newRequestId || r.FailureReason == "entitlement_changed" ? null : r.RequestedAmount,
        EmailSentAt = newRequestId ? null : r.EmailSentAt,
        FailureReason = null,
      }
    );
    return Task.FromResult(true.ToResult());
  }

  public Task<Result<bool>> ClaimEmail(Guid id)
  {
    var r = this.Rows.First(x => x.Id == id);
    if (r.EmailSentAt != null)
      return Task.FromResult(false.ToResult());
    this.Put(r with { EmailSentAt = DateTime.UtcNow });
    return Task.FromResult(true.ToResult());
  }

  public Task<Result<IReadOnlyList<CardRefund>>> ListOpen(DateTime olderThan, int limit)
  {
    IReadOnlyList<CardRefund> l = this.Rows.Where(r => r.Status is CardRefundStatus.Requested or CardRefundStatus.Accepted && r.UpdatedAt < olderThan && !this.Backoffs.ContainsKey(r.Id)).Take(limit).ToList();
    return Task.FromResult(l.ToResult());
  }

  public Task<Result<IReadOnlyList<CardRefund>>> ListByStatus(CardRefundStatus status, int limit)
  {
    IReadOnlyList<CardRefund> l = this.Rows.Where(r => r.Status == status).Take(limit).ToList();
    return Task.FromResult(l.ToResult());
  }

  public readonly Dictionary<Guid, int> Deferred = [];

  // what the next Defer answers: "the alert is due"
  public bool AlertDue;

  public Task<Result<bool>> Defer(Guid id, int generation, TimeSpan stuckAfter, TimeSpan repeatEvery)
  {
    this.Deferred[id] = this.Deferred.GetValueOrDefault(id) + 1;
    return Task.FromResult(this.AlertDue.ToResult());
  }

  public Task<Result<int>> Backoff(Guid id, int generation)
  {
    var n = this.Backoffs.GetValueOrDefault(id) + 1;
    this.Backoffs[id] = n;
    var r = this.Rows.First(x => x.Id == id);
    this.Put(r with { Attempts = n });
    return Task.FromResult(n.ToResult());
  }
}

public class CardRefundServiceTests
{
  public sealed class ListLogger : ILogger<CardRefundService>
  {
    public readonly List<string> Errors = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
      if (logLevel >= LogLevel.Error)
        this.Errors.Add(formatter(state, exception));
    }
  }

  private sealed class Harness
  {
    public readonly FakeRefundRepo Repo = new();
    public readonly FakePayGateway Gw = new();
    public readonly FakeNotifications Mail = new();
    public readonly ListLogger Logs = new();
    public readonly CardRefundService Svc;
    public readonly Guid BookingId = Guid.NewGuid();

    public Harness()
    {
      this.Svc = new CardRefundService(
        this.Repo,
        null!,
        this.Gw,
        new FakeCardRepo(TimeProvider.System),
        Bookings(),
        this.Mail,
        this.Logs
      );
    }

    private static IBookingRepository Bookings()
    {
      BookingRepoProxy.Make(BuyingHarness.MakeBooking(BookStatus.Terminated, 20m, null), out var repo);
      return repo;
    }

    // a Requested refund (KTMB confirmed)
    public async Task<CardRefund> Requested(decimal amount = 18m)
    {
      await this.Repo.RecordDue(this.BookingId, amount);
      return (await this.Repo.StartRequest(this.BookingId, "run-1")).SuccessOrDefault()!;
    }
  }

  [Fact]
  public void The_admin_refund_routes_are_OnlyAdmin()
  {
    foreach (var name in new[] { nameof(CardController.Refunds), nameof(CardController.RetryRefund) })
      typeof(CardController).GetMethod(name)!.GetCustomAttribute<AuthorizeAttribute>()!.Policy.Should().Be(AuthPolicies.OnlyAdmin);
  }

  [Theory]
  [InlineData("SETTLED", CardRefundStatus.Settled)]
  [InlineData("SUCCEEDED", CardRefundStatus.Settled)]
  [InlineData("FAILED", CardRefundStatus.Failed)]
  [InlineData("cancelled", CardRefundStatus.Failed)]
  [InlineData("RECEIVED", CardRefundStatus.Accepted)]
  [InlineData("ACCEPTED", CardRefundStatus.Accepted)]
  public void Gateway_statuses_map_forward(string gateway, CardRefundStatus ours) =>
    CardRefundService.Map(gateway).Should().Be(ours);

  [Fact]
  public void An_unknown_gateway_status_is_not_acted_on() => CardRefundService.Map("WHATEVER").Should().BeNull();

  [Fact]
  public async Task Send_accepted_refund_moves_to_Accepted_and_emails_once()
  {
    var h = new Harness();
    var r = await h.Requested();

    await h.Svc.Send(r);
    await h.Svc.Send(r with { Status = CardRefundStatus.Requested });

    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Accepted);
    h.Gw.Refunds.Should().Contain(r.RequestId);
    // the second Send found it already moved; the email was claimed once
    h.Repo.Rows.Single().EmailSentAt.Should().NotBeNull();
  }

  [Fact]
  public async Task A_refused_refund_is_Failed_with_no_email()
  {
    var h = new Harness();
    var r = await h.Requested();
    h.Gw.RefundAnswer = _ => new RefundOutcome { Kind = RefundKind.Refused, Reason = "amount_above_limit" };

    await h.Svc.Send(r);

    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Failed);
    h.Repo.Rows.Single().FailureReason.Should().Be("amount_above_limit");
    h.Mail.RefundSent.Should().BeEmpty();
  }

  [Fact]
  public async Task An_unclear_refund_stays_Requested_then_is_parked_Failed_after_the_attempt_budget()
  {
    var h = new Harness();
    var r = await h.Requested();
    h.Gw.RefundAnswer = _ => new RefundOutcome { Kind = RefundKind.Unknown };

    for (var i = 0; i < CardRefundService.MaxAttempts - 1; i++)
      await h.Svc.Send(r);
    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Requested);

    await h.Svc.Send(r);
    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Failed);
    h.Repo.Rows.Single().FailureReason.Should().Be("gateway_unreachable");
  }

  [Fact]
  public async Task A_gateway_that_throws_never_escapes_Send()
  {
    var h = new Harness();
    var r = await h.Requested();
    h.Gw.RefundAnswer = _ => throw new InvalidOperationException("boom");

    await h.Svc.Send(r);

    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Requested);
  }

  [Fact]
  public async Task Webhook_settles_an_accepted_refund_and_a_stale_backwards_event_changes_nothing()
  {
    var h = new Harness();
    var r = await h.Requested();
    await h.Svc.Send(r);

    var gid = h.Repo.Rows.Single().AirwallexRefundId!;
    h.Gw.GetRefundAnswer = id => h.Gw.Seen(id, RefundKind.Created, CardRefundStatus.Settled) with { Arn = "ARN123" };

    (await h.Svc.OnEvent(r.RequestId, gid, "SETTLED")).Should().Be(RefundEventResult.Applied);
    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Settled);
    h.Repo.Rows.Single().Arn.Should().Be("ARN123");

    h.Gw.GetRefundAnswer = id => h.Gw.Seen(id, RefundKind.Created, CardRefundStatus.Accepted);
    (await h.Svc.OnEvent(r.RequestId, gid, "ACCEPTED")).Should().Be(RefundEventResult.Ignored, "backwards");
    h.Gw.GetRefundAnswer = id => h.Gw.Seen(id, RefundKind.Refused);
    (await h.Svc.OnEvent(r.RequestId, gid, "FAILED")).Should().Be(RefundEventResult.Ignored, "a settled refund never fails");
    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Settled);
  }

  [Theory]
  [InlineData("rf-not-ours")]
  [InlineData("ssr_not-a-guid")]
  [InlineData("")]
  public async Task A_foreign_or_malformed_request_id_is_ignored(string requestId)
  {
    var h = new Harness();
    await h.Requested();

    (await h.Svc.OnEvent(requestId, "rf_1", "SETTLED")).Should().Be(RefundEventResult.Ignored);
    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Requested);
  }

  [Theory]
  [InlineData("int_other", 18, "SGD", null)]
  [InlineData("int_1", 17, "SGD", null)]
  [InlineData("int_1", 18, "USD", null)]
  [InlineData("int_1", 18, "SGD", "ssr_somebodyelse")]
  public async Task A_webhook_whose_refund_is_not_ours_moves_nothing(string intent, int amount, string currency, string? request)
  {
    var h = new Harness();
    var r = await h.Requested();
    await h.Svc.Send(r with { Status = CardRefundStatus.Requested });
    var row = h.Repo.Rows.Single();
    h.Repo.Rows[0] = row with { Status = CardRefundStatus.Requested };
    var gid = row.AirwallexRefundId!;
    h.Gw.GetRefundAnswer = id => h.Gw.Seen(id, RefundKind.Created, CardRefundStatus.Settled) with { PaymentIntentId = intent, Amount = amount, Currency = currency, RequestId = request ?? r.RequestId };

    (await h.Svc.OnEvent(r.RequestId, gid, "SETTLED")).Should().Be(RefundEventResult.Ignored);

    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Requested);
  }

  [Fact]
  public async Task A_webhook_for_another_gateway_refund_id_than_the_recorded_one_is_ignored()
  {
    var h = new Harness();
    var r = await h.Requested();
    await h.Svc.Send(r);
    h.Repo.Rows[0] = h.Repo.Rows[0] with { Status = CardRefundStatus.Requested };

    (await h.Svc.OnEvent(r.RequestId, "rf_someone_else", "SETTLED")).Should().Be(RefundEventResult.Ignored);

    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Requested);
  }

  [Fact]
  public async Task A_create_answer_for_another_amount_is_never_taken_as_our_refund()
  {
    var h = new Harness();
    var r = await h.Requested();
    h.Gw.RefundAnswer = x => h.Gw.Seen("rf_x", RefundKind.Created, CardRefundStatus.Accepted) with { Amount = x.Amount + 1, PaymentIntentId = x.IntentId, RequestId = x.RequestId };

    await h.Svc.Send(r);

    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Requested, "not ours: retried, not recorded");
    h.Repo.Rows.Single().AirwallexRefundId.Should().BeNull();
    h.Mail.RefundSent.Should().BeEmpty();
  }

  [Fact]
  public async Task A_failed_event_parks_the_refund_for_the_admin()
  {
    var h = new Harness();
    var r = await h.Requested();
    await h.Svc.Send(r);

    h.Gw.GetRefundAnswer = id => h.Gw.Seen(id, RefundKind.Refused);
    await h.Svc.OnEvent(r.RequestId, h.Repo.Rows.Single().AirwallexRefundId, "FAILED");

    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Failed);
    (await h.Svc.List(CardRefundStatus.Failed, 10)).SuccessOrDefault()!.Should().ContainSingle();
  }

  [Fact]
  public async Task The_worker_resends_a_refund_without_a_gateway_id_with_the_SAME_request_id()
  {
    var h = new Harness();
    var r = await h.Requested();
    h.Gw.RefundAnswer = _ => new RefundOutcome { Kind = RefundKind.Unknown };
    await h.Svc.Send(r);
    h.Repo.Backoffs.Clear();
    h.Gw.RefundAnswer = x =>
    {
      h.Gw.Known = x;
      return h.Gw.Seen("rf_9", RefundKind.Created, CardRefundStatus.Accepted);
    };

    (await h.Svc.RetryOpen(DateTime.UtcNow)).Should().Be(1);

    h.Gw.Refunds.Distinct().Should().ContainSingle("a retry must reuse ssr_{id} so the gateway cannot refund twice");
    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Accepted);
  }

  [Fact]
  public async Task The_worker_asks_the_gateway_about_a_refund_it_already_has()
  {
    var h = new Harness();
    await h.Requested();
    h.Repo.Rows[0] = h.Repo.Rows[0] with { AirwallexRefundId = "rf_1" };
    h.Gw.Known = h.Repo.Rows[0];

    (await h.Svc.RetryOpen(DateTime.UtcNow)).Should().Be(1);

    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Settled);
    h.Gw.Refunds.Should().BeEmpty("no second create");
  }

  [Fact]
  public async Task Admin_retry_reopens_only_a_Failed_refund_and_sends_it_again()
  {
    var h = new Harness();
    var r = await h.Requested();
    (await h.Svc.AdminRetry(r.Id)).SuccessOrDefault().Should().BeNull("it is not Failed: nothing was sent");

    h.Repo.Rows[0] = h.Repo.Rows[0] with { Status = CardRefundStatus.Failed, FailureReason = "gateway_unreachable" };
    (await h.Svc.AdminRetry(r.Id)).SuccessOrDefault().Should().Be(CardRefundStatus.Accepted, "the real outcome is returned");

    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Accepted);
    h.Gw.Refunds.Should().Contain(r.RequestId);
  }

  // ---- review round: webhooks, polling, admin retry ----

  [Fact]
  public async Task A_webhook_the_gateway_cannot_confirm_now_is_not_acknowledged()
  {
    var h = new Harness();
    var r = await h.Requested();
    await h.Svc.Send(r);
    var gid = h.Repo.Rows.Single().AirwallexRefundId!;
    h.Gw.GetRefundAnswer = _ => new RefundOutcome { Kind = RefundKind.Unknown };

    (await h.Svc.OnEvent(r.RequestId, gid, "FAILED")).Should().Be(RefundEventResult.Retry, "the gateway redelivers it; nothing is forgotten");
    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Accepted);
  }

  [Theory]
  [InlineData("ssr_0123456789abcdef0123456789abcdef", true, 0)]
  [InlineData("ssr_0123456789abcdef0123456789abcdef_3", true, 3)]
  [InlineData("ssr_0123456789abcdef0123456789abcdef_0", false, 0)]
  [InlineData("ssr_0123456789abcdef0123456789abcdef_x", false, 0)]
  [InlineData("ssr_0123456789abcdef0123456789abcdefZ", false, 0)]
  [InlineData("ssr_short", false, 0)]
  public void Request_ids_carry_the_generation(string requestId, bool ok, int generation)
  {
    CardRefundService.TryParseRequestId(requestId, out _, out var g).Should().Be(ok);
    if (ok)
      g.Should().Be(generation);
  }

  [Fact]
  public async Task A_later_generation_has_its_own_request_id_and_an_event_of_the_old_one_is_ignored()
  {
    var h = new Harness();
    var r = await h.Requested();
    await h.Svc.Send(r);
    var gid = h.Repo.Rows.Single().AirwallexRefundId!;
    h.Repo.Rows[0] = h.Repo.Rows[0] with { Generation = 1, AirwallexRefundId = null, Status = CardRefundStatus.Requested };

    h.Repo.Rows[0].RequestId.Should().Be(r.RequestId + "_1");
    (await h.Svc.OnEvent(r.RequestId, gid, "SETTLED")).Should().Be(RefundEventResult.Ignored, "the old generation's refund proves nothing about the new one");
    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Requested);
  }

  [Fact]
  public async Task A_create_answer_without_our_request_id_is_not_taken_as_our_refund()
  {
    var h = new Harness();
    var r = await h.Requested();
    h.Gw.RefundAnswer = x => h.Gw.Seen("rf_x", RefundKind.Created, CardRefundStatus.Accepted) with { PaymentIntentId = x.IntentId, Amount = x.Amount, RequestId = null };

    await h.Svc.Send(r);

    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Requested);
    h.Repo.Rows.Single().AirwallexRefundId.Should().BeNull();
  }

  [Fact]
  public async Task The_worker_polls_an_accepted_refund_until_the_gateway_settles_it()
  {
    var h = new Harness();
    var r = await h.Requested();
    await h.Svc.Send(r);
    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Accepted);
    h.Gw.GetRefundAnswer = id => h.Gw.Seen(id, RefundKind.Created, CardRefundStatus.Accepted);

    (await h.Svc.RetryOpen(DateTime.UtcNow.AddMinutes(1))).Should().Be(0, "still RECEIVED: not final");
    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Accepted);
    h.Repo.Backoffs.Should().ContainKey(r.Id, "it is looked at again later, not hammered");

    h.Repo.Backoffs.Clear();
    h.Gw.GetRefundAnswer = id => h.Gw.Seen(id, RefundKind.Created, CardRefundStatus.Settled) with { Arn = "ARN9" };
    (await h.Svc.RetryOpen(DateTime.UtcNow.AddMinutes(1))).Should().Be(1);
    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Settled);
    h.Repo.Rows.Single().Arn.Should().Be("ARN9");
  }

  [Fact]
  public async Task A_refund_the_gateway_later_fails_reaches_the_failed_worklist_even_if_the_webhook_never_came()
  {
    var h = new Harness();
    var r = await h.Requested();
    await h.Svc.Send(r);
    h.Gw.GetRefundAnswer = id => h.Gw.Seen(id, RefundKind.Refused);

    (await h.Svc.RetryOpen(DateTime.UtcNow.AddMinutes(1))).Should().Be(1);

    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Failed);
    (await h.Svc.List(CardRefundStatus.Failed, 10)).SuccessOrDefault()!.Should().ContainSingle();
  }

  private static async Task<(Harness H, CardRefund R)> ProviderFailed(Harness h)
  {
    var r = await h.Requested();
    await h.Svc.Send(r);
    h.Gw.GetRefundAnswer = id => h.Gw.Seen(id, RefundKind.Refused);
    await h.Svc.OnEvent(r.RequestId, h.Repo.Rows.Single().AirwallexRefundId, "FAILED");
    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Failed);
    return (h, r);
  }

  [Fact]
  public async Task Admin_retry_after_the_gateway_failed_the_refund_uses_a_NEW_request_id_once_the_amount_is_reconciled()
  {
    var (h, r) = await ProviderFailed(new Harness());
    h.Gw.RefundedTotal = 0m; // the failed refund does not count: nothing was paid out
    h.Gw.GetRefundAnswer = id => h.Gw.Seen(id, RefundKind.Created, CardRefundStatus.Settled);

    var outcome = await h.Svc.AdminRetry(r.Id);

    outcome.SuccessOrDefault().Should().Be(CardRefundStatus.Accepted, "the real outcome is returned");
    h.Repo.LastReopenNewKey.Should().BeTrue();
    h.Gw.Refunds.Should().Equal(r.RequestId, r.RequestId + "_1");
    h.Repo.Rows.Single().Generation.Should().Be(1);
  }

  [Fact]
  public async Task Admin_retry_is_refused_when_the_payments_refunds_already_cover_the_amount()
  {
    var (h, r) = await ProviderFailed(new Harness());
    h.Gw.RefundedTotal = 90m; // captured 100: only 10 is still outstanding, 18 is owed
    h.Gw.Refunds.Clear();

    var outcome = await h.Svc.AdminRetry(r.Id);

    outcome.FailureOrDefault().Should().BeOfType<CardOperationException>().Which.Code.Should().Be(CardCodes.RefundOutstanding);
    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Failed, "nothing was reopened or sent");
    h.Gw.Refunds.Should().BeEmpty();
  }

  [Fact]
  public async Task Admin_retry_waits_when_the_gateways_refunds_cannot_be_read()
  {
    var (h, r) = await ProviderFailed(new Harness());
    h.Gw.RefundedTotal = null;
    h.Gw.Refunds.Clear();

    var outcome = await h.Svc.AdminRetry(r.Id);

    outcome.FailureOrDefault().Should().BeOfType<CardOperationException>().Which.Kind.Should().Be(CardFailureKind.Unavailable);
    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Failed);
    h.Gw.Refunds.Should().BeEmpty();
  }

  [Fact]
  public async Task Admin_retry_of_an_ambiguous_failure_keeps_the_same_request_id()
  {
    var h = new Harness();
    var r = await h.Requested();
    h.Repo.Rows[0] = h.Repo.Rows[0] with { Status = CardRefundStatus.Failed, FailureReason = "gateway_unreachable" };

    (await h.Svc.AdminRetry(r.Id)).IsSuccess().Should().BeTrue();

    h.Repo.LastReopenNewKey.Should().BeFalse();
    h.Gw.Refunds.Should().Equal(r.RequestId);
    h.Repo.Rows.Single().Generation.Should().Be(0);
  }

  // ---- round 2: provider id on immediate failure, entitlement, generations ----

  [Fact]
  public async Task An_immediate_provider_failure_keeps_the_verified_refund_id_and_the_retry_rotates_the_request_id()
  {
    var h = new Harness();
    var r = await h.Requested();
    h.Gw.RefundAnswer = x =>
    {
      h.Gw.Known = x;
      return h.Gw.Seen("rf_failed_1", RefundKind.Refused);
    };

    await h.Svc.Send(r);

    var failed = h.Repo.Rows.Single();
    failed.Status.Should().Be(CardRefundStatus.Failed);
    failed.AirwallexRefundId.Should().Be("rf_failed_1", "the id proves the request id is consumed");
    h.Gw.RefundAnswer = x =>
    {
      h.Gw.Known = x;
      return h.Gw.Seen("rf_ok", RefundKind.Created, CardRefundStatus.Accepted);
    };

    (await h.Svc.AdminRetry(r.Id)).SuccessOrDefault().Should().Be(CardRefundStatus.Accepted);

    h.Repo.LastReopenNewKey.Should().BeTrue();
    h.Gw.Refunds.Should().Equal(r.RequestId, r.RequestId + "_1");
  }

  [Theory]
  [InlineData(20, 10, 10, false)] // the 50% termination fee: owed 10 of 20 captured, 10 already refunded by hand
  [InlineData(20, 10, 4, false)] // part of it already refunded: a person reconciles
  [InlineData(20, 10, 0, true)]
  [InlineData(20, 18, 3, false)]
  public async Task Admin_retry_checks_what_is_still_owed_not_the_payments_headroom(int captured, int owed, int refunded, bool allowed)
  {
    var h = new Harness();
    var r = await h.Requested();
    h.Repo.Rows[0] = h.Repo.Rows[0] with { CapturedAmount = captured, Amount = owed, Status = CardRefundStatus.Failed, AirwallexRefundId = "rf_failed", FailureReason = "gateway_failed" };
    h.Gw.RefundedTotal = refunded;
    h.Gw.Refunds.Clear();
    h.Gw.RefundAnswer = x =>
    {
      h.Gw.Known = x;
      return h.Gw.Seen("rf_new", RefundKind.Created, CardRefundStatus.Accepted);
    };

    var outcome = await h.Svc.AdminRetry(r.Id);

    if (allowed)
      outcome.IsSuccess().Should().BeTrue();
    else
    {
      outcome.FailureOrDefault().Should().BeOfType<CardOperationException>().Which.Code.Should().Be(CardCodes.RefundOutstanding);
      h.Gw.Refunds.Should().BeEmpty("a satisfied refund is never paid twice");
      h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Failed);
    }
  }

  [Fact]
  public async Task An_event_that_resumes_after_the_admin_reopened_cannot_touch_the_newer_attempt()
  {
    var h = new Harness();
    var r = await h.Requested();
    await h.Svc.Send(r);
    var gid = h.Repo.Rows.Single().AirwallexRefundId!;
    // the gateway lookup is slow: while it runs, the admin reopens the refund under a new request id
    h.Gw.GetRefundAnswer = id =>
    {
      h.Repo.Rows[0] = h.Repo.Rows[0] with { Generation = 1, Status = CardRefundStatus.Requested, AirwallexRefundId = null, Attempts = 0 };
      return h.Gw.Seen(id, RefundKind.Refused);
    };

    var result = await h.Svc.OnEvent(r.RequestId, gid, "FAILED");

    result.Should().Be(RefundEventResult.Ignored);
    var row = h.Repo.Rows.Single();
    row.Status.Should().Be(CardRefundStatus.Requested);
    row.Generation.Should().Be(1);
    row.AirwallexRefundId.Should().BeNull("the old attempt's id is not written onto the new one");
  }

  [Fact]
  public async Task A_send_that_resumes_after_the_admin_reopened_cannot_touch_the_newer_attempt()
  {
    var h = new Harness();
    var r = await h.Requested();
    h.Gw.RefundAnswer = x =>
    {
      h.Gw.Known = x;
      h.Repo.Rows[0] = h.Repo.Rows[0] with { Generation = 1 };
      return h.Gw.Seen("rf_old", RefundKind.Created, CardRefundStatus.Accepted);
    };

    await h.Svc.Send(r);

    var row = h.Repo.Rows.Single();
    row.Status.Should().Be(CardRefundStatus.Requested);
    row.AirwallexRefundId.Should().BeNull();
  }

  // ---- round 3: a refund the provider already holds (a dashboard refund) is subtracted before ANY create ----

  private static ProviderRefund Dashboard(decimal amount, string id = "rf_dash") => new(id, "dashboard-" + id, amount, "SGD", false, true);

  [Fact]
  public async Task A_dashboard_refund_that_already_covers_the_entitlement_is_never_paid_again()
  {
    var h = new Harness();
    var r = await h.Requested(10m);
    h.Gw.Listed = [Dashboard(10m)];

    await h.Svc.Send(r);

    var row = h.Repo.Rows.Single();
    row.Status.Should().Be(CardRefundStatus.Settled);
    row.FailureReason.Should().Be("settled_externally");
    h.Gw.Refunds.Should().BeEmpty("nothing is created");
    h.Mail.RefundSent.Should().BeEmpty("we sent the customer nothing");
  }

  [Fact]
  public async Task Only_the_remaining_entitlement_is_created_and_the_amount_is_fixed_for_the_request_id()
  {
    var h = new Harness();
    var r = await h.Requested(18m);
    h.Gw.Listed = [Dashboard(5m), new ProviderRefund("rf_failed", "x", 9m, "SGD", true, true)];

    await h.Svc.Send(r);

    var row = h.Repo.Rows.Single();
    row.RequestedAmount.Should().Be(13m, "owed 18 minus the 5 the provider already refunded; the failed one pays nothing");
    row.Status.Should().Be(CardRefundStatus.Accepted);
    h.Gw.Refunds.Should().ContainSingle();
    h.Mail.RefundSent.Should().ContainSingle().Which.Amount.Should().Be(13m, "the customer is told what was actually sent");
  }

  [Fact]
  public async Task When_the_send_amount_cannot_be_stored_nothing_is_created_not_even_the_full_amount()
  {
    var h = new Harness();
    var r = await h.Requested(10m);
    h.Repo.FailSetSendAmount = true;
    h.Gw.Listed = [Dashboard(5m)];

    await h.Svc.Send(r);

    h.Gw.Refunds.Should().BeEmpty("the create must use the persisted amount; a failed write sends nothing");
    h.Repo.Rows.Single().RequestedAmount.Should().BeNull();
    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Requested);

    // the database recovers: the next pass sends only the remaining 5
    h.Repo.FailSetSendAmount = false;
    await h.Svc.Send(h.Repo.Rows.Single());
    h.Repo.Rows.Single().RequestedAmount.Should().Be(5m);
    h.Mail.RefundSent.Should().ContainSingle().Which.Amount.Should().Be(5m);
  }

  [Fact]
  public async Task A_stored_amount_that_exceeds_the_remaining_entitlement_is_never_created()
  {
    var h = new Harness();
    _ = await h.Requested(10m);
    h.Gw.Listed = [Dashboard(5m)];
    // another worker stored 8 meanwhile (it no longer fits the 5 that remain)
    h.Repo.Rows[0] = h.Repo.Rows[0] with { RequestedAmount = 8m };

    await h.Svc.Send(h.Repo.Rows.Single());

    h.Gw.Refunds.Should().BeEmpty();
  }

  [Fact]
  public async Task A_provider_refund_in_another_or_no_currency_makes_the_listing_unusable_nothing_is_created()
  {
    var h = new Harness();
    var r = await h.Requested(10m);
    h.Gw.Listed = [new ProviderRefund("rf_x", "dash", 5m, "", false, true)];

    await h.Svc.Send(r);

    h.Gw.Refunds.Should().BeEmpty();
    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Requested);
  }

  // ---- follow-up: pending provider refunds, entitlement_changed recompute, honest emails ----

  private static ProviderRefund Pending(decimal amount, string id = "rf_pending") => new(id, "dashboard-" + id, amount, "SGD", false, false);

  [Fact]
  public async Task A_pending_provider_refund_that_would_cover_the_entitlement_is_not_final_so_nothing_is_settled_or_created()
  {
    var h = new Harness();
    var r = await h.Requested(10m);
    h.Gw.Listed = [Pending(10m)];

    await h.Svc.Send(r);

    h.Gw.Refunds.Should().BeEmpty();
    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Requested, "never Settled on a refund that can still fail");
    h.Repo.Deferred.Should().ContainKey(r.Id);
    h.Repo.Backoffs.Should().NotContainKey(r.Id, "waiting on somebody else is not an attempt");

    // it finishes: now it is final and the entitlement is settled externally
    h.Gw.Listed = [Dashboard(10m)];
    await h.Svc.Send(h.Repo.Rows.Single());
    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Settled);
  }

  [Fact]
  public async Task A_pending_provider_refund_that_later_fails_leaves_the_refund_underpaid_not_settled()
  {
    var h = new Harness();
    var r = await h.Requested(18m);
    h.Gw.Listed = [Pending(5m)];
    await h.Svc.Send(r); // sends the remaining 13
    var row = h.Repo.Rows.Single();
    row.RequestedAmount.Should().Be(13m);
    row.Status.Should().Be(CardRefundStatus.Accepted);

    // our refund settles while the dashboard one is STILL pending: not final yet, stays open
    h.Gw.Listed = [Pending(5m), new ProviderRefund("rf_ours", row.RequestId, 13m, "SGD", false, true)];
    await h.Svc.RetryOpen(DateTime.UtcNow.AddMinutes(1));
    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Accepted);

    h.Repo.Backoffs.Clear();
    // the dashboard refund fails: 13 of 18 was paid -> an admin must see it
    h.Gw.Listed = [new ProviderRefund("rf_pending", "dashboard-rf_pending", 5m, "SGD", true, false), new ProviderRefund("rf_ours", row.RequestId, 13m, "SGD", false, true)];
    await h.Svc.RetryOpen(DateTime.UtcNow.AddDays(2));
    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Failed);
    h.Repo.Rows.Single().FailureReason.Should().Be("underpaid");
  }

  [Fact]
  public async Task A_pending_provider_refund_that_finishes_lets_the_refund_settle()
  {
    var h = new Harness();
    var r = await h.Requested(18m);
    h.Gw.Listed = [Pending(5m)];
    await h.Svc.Send(r);
    var row = h.Repo.Rows.Single();

    h.Gw.Listed = [Dashboard(5m), new ProviderRefund("rf_ours", row.RequestId, 13m, "SGD", false, true)];
    await h.Svc.RetryOpen(DateTime.UtcNow.AddMinutes(1));

    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Settled);
  }

  [Fact]
  public async Task An_entitlement_changed_retry_recomputes_the_amount_instead_of_reusing_the_fixed_one()
  {
    var h = new Harness();
    var r = await h.Requested(18m);
    h.Repo.Rows[0] = h.Repo.Rows[0] with { RequestedAmount = 13m };
    h.Gw.Listed = [Dashboard(8m)]; // owed 18 - 8 = 10 < the fixed 13
    await h.Svc.Send(h.Repo.Rows[0]);
    h.Repo.Rows.Single().FailureReason.Should().Be("entitlement_changed");
    h.Gw.Refunds.Should().BeEmpty();

    var outcome = await h.Svc.AdminRetry(r.Id);

    outcome.SuccessOrDefault().Should().Be(CardRefundStatus.Accepted);
    h.Repo.Rows.Single().RequestedAmount.Should().Be(10m, "recomputed from what the provider holds now");
    h.Gw.Refunds.Should().ContainSingle("the same key: nothing was ever created under it");
  }

  [Fact]
  public async Task A_counted_provider_refund_that_failed_before_our_create_parks_the_refund_instead_of_sending_the_smaller_amount()
  {
    var h = new Harness();
    _ = await h.Requested(10m);
    h.Repo.Rows[0] = h.Repo.Rows[0] with { RequestedAmount = 7m }; // fixed when a dashboard 3 was pending
    h.Gw.Listed = [new ProviderRefund("rf_dash", "d", 3m, "SGD", true, true)]; // it failed: 10 is owed again

    await h.Svc.Send(h.Repo.Rows[0]);

    h.Gw.Refunds.Should().BeEmpty("sending 7 would leave the customer 3 short");
    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Failed);
    h.Repo.Rows.Single().FailureReason.Should().Be("entitlement_changed");
  }

  [Fact]
  public async Task An_underpaid_refund_is_retried_by_an_admin_for_the_shortfall_under_a_fresh_key()
  {
    var h = new Harness();
    var r = await h.Requested(18m);
    h.Gw.Listed = [Pending(5m)];
    await h.Svc.Send(r);
    var row = h.Repo.Rows.Single(); // sent 13, Accepted
    h.Gw.Listed = [new ProviderRefund("rf_pending", "d", 5m, "SGD", true, true), new ProviderRefund("rf_ours", row.RequestId, 13m, "SGD", false, true)];
    h.Repo.Backoffs.Clear();
    await h.Svc.RetryOpen(DateTime.UtcNow.AddDays(2));
    h.Repo.Rows.Single().FailureReason.Should().Be("underpaid");

    var outcome = await h.Svc.AdminRetry(r.Id);

    outcome.IsSuccess().Should().BeTrue(outcome.FailureOrDefault()?.ToString());
    h.Repo.LastReopenNewKey.Should().BeTrue();
    h.Repo.Rows.Single().Generation.Should().Be(1);
    h.Repo.Rows.Single().RequestedAmount.Should().Be(5m, "only the shortfall: the 13 that was paid is on the payment");
    h.Gw.Refunds.Should().Equal(row.RequestId, row.RequestId + "_1");
    h.Mail.RefundSent.Select(n => n.Amount).Should().Equal([13m, 5m], "the customer is told about the shortfall payout too: the amount actually sent");
  }

  [Fact]
  public async Task An_underpaid_refund_whose_shortfall_was_paid_by_hand_settles_on_admin_retry_without_a_create()
  {
    var h = new Harness();
    var r = await h.Requested(18m);
    h.Repo.Rows[0] = h.Repo.Rows[0] with { Status = CardRefundStatus.Failed, FailureReason = "underpaid", AirwallexRefundId = "rf_ours", RequestedAmount = 13m };
    h.Gw.Listed = [new ProviderRefund("rf_ours", r.RequestId, 13m, "SGD", false, true), Dashboard(5m)];

    var outcome = await h.Svc.AdminRetry(r.Id);

    outcome.SuccessOrDefault().Should().Be(CardRefundStatus.Settled);
    h.Gw.Refunds.Should().BeEmpty();
  }

  [Fact]
  public async Task After_a_reopen_the_adopt_never_sends_the_full_amount_under_a_key_the_gateway_holds_for_less()
  {
    var h = new Harness();
    var r = await h.Requested(18m); // RequestedAmount was cleared by the reopen
    h.Gw.Listed = [new ProviderRefund("rf_held", r.RequestId, 13m, "SGD", false, true)]; // another worker's create took effect at 13

    await h.Svc.Send(r);

    h.Repo.Rows.Single().RequestedAmount.Should().Be(13m, "the key's amount is the gateway's");
    h.Gw.Refunds.Should().ContainSingle();
    h.Gw.Known!.SendAmount.Should().Be(13m);
  }

  [Fact]
  public async Task A_refund_stuck_behind_a_non_final_provider_refund_for_days_raises_an_alert()
  {
    var h = new Harness();
    var r = await h.Requested(10m);
    h.Repo.AlertDue = true; // the repository says this wait has lasted past the bound and is due an alert
    h.Gw.Listed = [Pending(10m)];

    await h.Svc.Send(h.Repo.Rows[0]);

    h.Logs.Errors.Should().Contain(e => e.StartsWith("ALERT refund"));
  }

  [Fact]
  public async Task A_fresh_wait_behind_a_provider_refund_raises_no_alert()
  {
    var h = new Harness();
    _ = await h.Requested(10m);
    // an OLD refund (created long ago) whose wait only just began: the repository answers "no alert yet"
    h.Repo.Rows[0] = h.Repo.Rows[0] with { CreatedAt = DateTime.UtcNow.AddDays(-30) };
    h.Gw.Listed = [Pending(10m)];

    await h.Svc.Send(h.Repo.Rows[0]);

    h.Logs.Errors.Should().BeEmpty();
  }

  [Fact]
  public async Task The_termination_email_states_the_amount_that_will_actually_be_sent()
  {
    var h = new Harness();
    var r = await h.Requested(18m);
    var partial = r with { RequestedAmount = 13m };

    await h.Svc.NotifyTerminated(BuyingHarness.MakeBooking(BookStatus.Terminated, 20m, null), partial);

    h.Mail.Terminated.Should().ContainSingle().Which.Amount.Should().Be(13m);
  }

  [Fact]
  public async Task When_the_providers_refunds_cannot_be_listed_nothing_is_created()
  {
    var h = new Harness();
    var r = await h.Requested(18m);
    h.Gw.Listed = null;

    await h.Svc.Send(r);

    h.Gw.Refunds.Should().BeEmpty();
    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Requested, "retried later by the worker");
    h.Repo.Backoffs.Should().ContainKey(r.Id);
  }

  [Fact]
  public async Task An_ambiguous_admin_retry_also_reconciles_before_it_creates()
  {
    var h = new Harness();
    var r = await h.Requested(10m);
    h.Repo.Rows[0] = h.Repo.Rows[0] with { Status = CardRefundStatus.Failed, FailureReason = "gateway_unreachable", CapturedAmount = 20m };
    h.Gw.Listed = [Dashboard(10m)];

    var outcome = await h.Svc.AdminRetry(r.Id);

    outcome.SuccessOrDefault().Should().Be(CardRefundStatus.Settled);
    h.Gw.Refunds.Should().BeEmpty("the dashboard already paid the 10 that is owed");
    h.Repo.LastReopenNewKey.Should().BeFalse("the failure was ambiguous: same request id");
  }

  [Fact]
  public async Task Our_own_request_id_in_the_listing_is_a_create_that_took_effect_not_an_external_refund()
  {
    var h = new Harness();
    var r = await h.Requested(18m);
    h.Gw.Listed = [new ProviderRefund("rf_ours", r.RequestId, 18m, "SGD", false, true)];

    await h.Svc.Send(r);

    h.Repo.Rows.Single().RequestedAmount.Should().BeNull();
    h.Gw.Refunds.Should().Equal([r.RequestId], "the idempotent create replays and the answer is adopted");
    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Accepted);
  }

  [Fact]
  public async Task A_fixed_amount_that_no_longer_fits_is_parked_for_the_admin_never_created()
  {
    var h = new Harness();
    _ = await h.Requested(18m);
    h.Repo.Rows[0] = h.Repo.Rows[0] with { RequestedAmount = 13m };
    h.Gw.Listed = [Dashboard(8m)]; // owed 18 - 8 = 10 < the 13 the key was fixed to

    await h.Svc.Send(h.Repo.Rows[0]);

    h.Gw.Refunds.Should().BeEmpty();
    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Failed);
    h.Repo.Rows.Single().FailureReason.Should().Be("entitlement_changed");
  }
}
