using CSharp_Result;
using Domain.Booking;
using Microsoft.Extensions.Logging.Abstractions;
using UnitTest.Cards;

namespace UnitTest.Bookings;

public class MultiSlotTransitionTests
{
  private sealed class Events : IBookingCdcRepository
  {
    public readonly List<string> Actions = [];
    public Task<Result<Unit>> Add(string action)
    {
      this.Actions.Add(action);
      return Task.FromResult(new Unit().ToResult());
    }
  }

  private sealed class Notices : IBookingNotificationService
  {
    private static Task<Result<Unit>> Ok() => Task.FromResult(new Unit().ToResult());
    public Task<Result<Unit>> NotifyBookingCompleted(Booking b) => Ok();
    public Task<Result<Unit>> NotifyBookingCancelled(Booking b) => Ok();
    public Task<Result<Unit>> NotifyBookingTerminated(Booking b) => Ok();
    public Task<Result<Unit>> NotifyBookingRefunded(Booking b) => Ok();
    public Task<Result<Unit>> NotifyBookingDuplicate(Booking b) => Ok();
    public Task<Result<Unit>> NotifyBookingManualIntervention(Booking b) => Ok();
  }

  private static (BookingService Service, BookingRepoProxy Repo, Events Events, Guid Attempt) Rig(
    bool fenced, BookStatus status = BookStatus.Buying, bool feature = true)
  {
    var original = BuyingHarness.MakeBooking(status, 10, null);
    var attempt = Guid.NewGuid();
    var booking = original with
    {
      Principal = original.Principal with
      {
        SlotOptions = feature ? [new TimeOnly(8, 30), new TimeOnly(9, 0)] : null,
        BuyAttemptId = feature ? attempt : null,
        LastSlotTime = feature ? new TimeOnly(9, 0) : null,
        PayStartedAt = fenced ? DateTimeOffset.UtcNow.AddMinutes(-6) : null,
        Status = original.Principal.Status with { LastBuyingAt = DateTimeOffset.UtcNow.AddMinutes(-10) },
      },
    };
    var proxy = BookingRepoProxy.Make(booking, out var repo);
    var events = new Events();
    var service = new BookingService(repo, null!, null!, null!, new PassThroughTx(), null!, null!, null!, events,
      new Notices(), null!, null!, null!, NullLogger<BookingService>.Instance);
    return (service, proxy, events, attempt);
  }

  [Theory]
  [InlineData(false, BookStatus.Buying)]
  [InlineData(true, BookStatus.Buying)]
  [InlineData(true, BookStatus.RequireManualIntervention)]
  public async Task EveryRevertOfAFencedFeatureIsRefusedWithoutWriting(bool force, BookStatus status)
  {
    var rig = Rig(true, status);
    var result = await rig.Service.Revert(rig.Repo.Booking!.Principal.Id, force, rig.Attempt, true);
    result.FailureOrDefault().Should().BeOfType<BookingSubmitException>().Which.Code.Should().Be("pay_started");
    rig.Repo.UpdateCalls.Should().Be(0);
    rig.Events.Actions.Should().BeEmpty();
  }

  [Fact]
  public async Task FencedRecoverRevertCannotRecycleTheBooking()
  {
    var rig = Rig(true, BookStatus.Recovering);
    var result = await rig.Service.RecoverRevert(rig.Repo.Booking!.Principal.Id, null!, rig.Attempt, true);
    result.FailureOrDefault().Should().BeOfType<BookingSubmitException>().Which.Code.Should().Be("pay_started");
    rig.Repo.UpdateCalls.Should().Be(0);
  }

  [Fact]
  public async Task FencedDuplicateCannotReleaseThePassenger()
  {
    var rig = Rig(true, BookStatus.Recovering);
    var result = await rig.Service.Duplicate(rig.Repo.Booking!.Principal.Id, rig.Attempt, true);
    result.FailureOrDefault().Should().BeOfType<BookingSubmitException>().Which.Code.Should().Be("pay_started");
    rig.Repo.UpdateCalls.Should().Be(0);
  }

  [Fact]
  public async Task FencedCancelNeedsExplicitStaffLossAcknowledgement()
  {
    var rig = Rig(true, BookStatus.RequireManualIntervention);
    var result = await rig.Service.Cancel(null, rig.Repo.Booking!.Principal.Id);
    result.FailureOrDefault().Should().BeOfType<BookingSubmitException>().Which.Code.Should().Be("pay_started");
    rig.Repo.UpdateCalls.Should().Be(0);
  }

  [Fact]
  public async Task FencedRefundNeedsExplicitStaffLossAcknowledgement()
  {
    var rig = Rig(true, BookStatus.RequireManualIntervention);
    var result = await rig.Service.Refund(rig.Repo.Booking!.Principal.Id);
    result.FailureOrDefault().Should().BeOfType<BookingSubmitException>().Which.Code.Should().Be("pay_started");
    rig.Repo.UpdateCalls.Should().Be(0);
  }

  [Fact]
  public async Task OnlyAnUnfencedStuckBuyingFeatureAllowsHeliumsMissingAttemptId()
  {
    var rig = Rig(false);
    var result = await rig.Service.Revert(rig.Repo.Booking!.Principal.Id, false);
    result.IsSuccess().Should().BeTrue();
    rig.Repo.LastStatus.Should().Be(BookStatus.Pending);
    rig.Events.Actions.Should().BeEmpty("feature writes queue CDC atomically and never publish Redis on the response path");
  }

  [Fact]
  public async Task AnOrdinaryRevertKeepsItsNoCdcBehaviour()
  {
    var rig = Rig(false, feature: false);
    (await rig.Service.Revert(rig.Repo.Booking!.Principal.Id, false)).IsSuccess().Should().BeTrue();
    rig.Repo.LastStatus.Should().Be(BookStatus.Pending);
    rig.Events.Actions.Should().BeEmpty();
  }

  [Fact]
  public async Task MissingOrStaleAttemptNeverMovesAFeatureIntoRecovery()
  {
    foreach (var missing in new[] { true, false })
    {
      var rig = Rig(false);
      var result = await rig.Service.Recovering(rig.Repo.Booking!.Principal.Id,
        missing ? null : Guid.NewGuid(), true);
      result.FailureOrDefault().Should().BeOfType<BookingSubmitException>().Which.Code.Should().Be("stale");
      rig.Repo.UpdateCalls.Should().Be(0);
    }
  }

  [Fact]
  public void DeadlineUsesLatestRequestedTimeInsteadOfPartyPin()
  {
    var b = Rig(false).Repo.Booking!.Principal with
    { PartyId = Guid.NewGuid(), PartyPinnedTime = new TimeOnly(8, 30), LastSlotTime = new TimeOnly(10, 0) };
    MultiSlotBooking.Deadline(b).Should().Be(new TimeOnly(10, 0));
  }
}
