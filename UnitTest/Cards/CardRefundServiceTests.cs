using System.Reflection;
using App.Modules.Cards.API.V1;
using App.StartUp.Registry;
using CSharp_Result;
using Domain.Booking;
using Domain.Card;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace UnitTest.Cards;

public sealed class FakeRefundRepo : ICardRefundRepository
{
  public readonly List<CardRefund> Rows = [];
  public readonly Dictionary<Guid, int> Backoffs = [];
  public bool ChargeCaptured = true;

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
      Status = CardRefundStatus.Due,
      IntentId = "int_1",
      SavedCardId = Guid.NewGuid(),
      CreatedAt = DateTime.UtcNow.AddHours(-1),
      UpdatedAt = DateTime.UtcNow.AddHours(-1),
    };
    this.Rows.Add(r);
    return Task.FromResult(((CardRefund?)r).ToResult());
  }

  public Task<Result<CardRefund?>> StartRequest(Guid bookingId)
  {
    var r = this.Rows.FirstOrDefault(x => x.BookingId == bookingId && x.Status == CardRefundStatus.Due);
    if (r == null)
      return Task.FromResult(((CardRefund?)null).ToResult());
    var moved = r with { Status = CardRefundStatus.Requested };
    this.Put(moved);
    return Task.FromResult(((CardRefund?)moved).ToResult());
  }

  public Task<Result<CardRefund?>> Get(Guid id) => Task.FromResult(this.Rows.FirstOrDefault(x => x.Id == id).ToResult());

  public Task<Result<CardRefund?>> GetForBooking(Guid bookingId) => Task.FromResult(this.Rows.FirstOrDefault(x => x.BookingId == bookingId).ToResult());

  public Task<Result<CardRefund?>> Apply(Guid id, CardRefundStatus to, string? gatewayRefundId, string? arn, string? reason)
  {
    var r = this.Rows.FirstOrDefault(x => x.Id == id);
    var ok = r != null && (
      (to == CardRefundStatus.Accepted && r.Status == CardRefundStatus.Requested)
      || (to == CardRefundStatus.Settled && r.Status is CardRefundStatus.Requested or CardRefundStatus.Accepted)
      || (to == CardRefundStatus.Failed && r.Status is CardRefundStatus.Requested or CardRefundStatus.Accepted));
    if (!ok)
      return Task.FromResult(((CardRefund?)null).ToResult());
    var moved = r! with { Status = to, AirwallexRefundId = gatewayRefundId ?? r.AirwallexRefundId, Arn = arn ?? r.Arn, FailureReason = to == CardRefundStatus.Failed ? reason : r.FailureReason };
    this.Put(moved);
    return Task.FromResult(((CardRefund?)moved).ToResult());
  }

  public Task<Result<bool>> Reopen(Guid id)
  {
    var r = this.Rows.FirstOrDefault(x => x.Id == id && x.Status == CardRefundStatus.Failed);
    if (r == null)
      return Task.FromResult(false.ToResult());
    this.Put(r with { Status = CardRefundStatus.Requested, Attempts = 0 });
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
    IReadOnlyList<CardRefund> l = this.Rows.Where(r => r.Status == CardRefundStatus.Requested && r.UpdatedAt < olderThan && !this.Backoffs.ContainsKey(r.Id)).Take(limit).ToList();
    return Task.FromResult(l.ToResult());
  }

  public Task<Result<IReadOnlyList<CardRefund>>> ListByStatus(CardRefundStatus status, int limit)
  {
    IReadOnlyList<CardRefund> l = this.Rows.Where(r => r.Status == status).Take(limit).ToList();
    return Task.FromResult(l.ToResult());
  }

  public Task<Result<int>> Backoff(Guid id)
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
  private sealed class Harness
  {
    public readonly FakeRefundRepo Repo = new();
    public readonly FakePayGateway Gw = new();
    public readonly FakeNotifications Mail = new();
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
        NullLogger<CardRefundService>.Instance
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
      return (await this.Repo.StartRequest(this.BookingId)).SuccessOrDefault()!;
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

    (await h.Svc.OnEvent(r.RequestId, "rf_1", "SETTLED", "ARN123")).Should().BeTrue();
    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Settled);
    h.Repo.Rows.Single().Arn.Should().Be("ARN123");

    (await h.Svc.OnEvent(r.RequestId, "rf_1", "ACCEPTED", null)).Should().BeFalse("backwards");
    (await h.Svc.OnEvent(r.RequestId, "rf_1", "FAILED", null)).Should().BeFalse("a settled refund never fails");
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

    (await h.Svc.OnEvent(requestId, "rf_1", "SETTLED", null)).Should().BeFalse();
    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Requested);
  }

  [Fact]
  public async Task A_failed_event_parks_the_refund_for_the_admin()
  {
    var h = new Harness();
    var r = await h.Requested();
    await h.Svc.Send(r);

    await h.Svc.OnEvent(r.RequestId, "rf_1", "FAILED", null);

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
    h.Gw.RefundAnswer = x => new RefundOutcome { Kind = RefundKind.Created, RefundId = "rf_9" };

    (await h.Svc.RetryOpen(DateTime.UtcNow)).Should().Be(1);

    h.Gw.Refunds.Distinct().Should().ContainSingle("a retry must reuse ssr_{id} so the gateway cannot refund twice");
    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Accepted);
  }

  [Fact]
  public async Task The_worker_asks_the_gateway_about_a_refund_it_already_has()
  {
    var h = new Harness();
    var r = await h.Requested();
    h.Repo.Rows[0] = h.Repo.Rows[0] with { AirwallexRefundId = "rf_1" };

    (await h.Svc.RetryOpen(DateTime.UtcNow)).Should().Be(1);

    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Settled);
    h.Gw.Refunds.Should().BeEmpty("no second create");
  }

  [Fact]
  public async Task Admin_retry_reopens_only_a_Failed_refund_and_sends_it_again()
  {
    var h = new Harness();
    var r = await h.Requested();
    (await h.Svc.AdminRetry(r.Id)).SuccessOrDefault().Should().BeFalse("it is not Failed");

    h.Repo.Rows[0] = h.Repo.Rows[0] with { Status = CardRefundStatus.Failed };
    (await h.Svc.AdminRetry(r.Id)).SuccessOrDefault().Should().BeTrue();

    h.Repo.Rows.Single().Status.Should().Be(CardRefundStatus.Accepted);
    h.Gw.Refunds.Should().Contain(r.RequestId);
  }
}
