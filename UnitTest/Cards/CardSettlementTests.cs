using System.Reflection;
using App.Modules.Cards.API.V1;
using App.StartUp.Registry;
using Domain.Booking;
using Domain.Card;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace UnitTest.Cards;

public class CardSettlementTests
{
  private static (CardSettlement S, FakeChargeRepo Repo, FakePayGateway Gw, CardCharge C) Make(
    CardChargeState state = CardChargeState.Authorized
  )
  {
    var repo = new FakeChargeRepo(TimeProvider.System);
    var gw = new FakePayGateway();
    var c = new CardCharge
    {
      Id = Guid.NewGuid(),
      BookingId = Guid.NewGuid(),
      SavedCardId = Guid.NewGuid(),
      UserId = "u1",
      Amount = 25m,
      State = state,
      IntentId = "int_1",
      CreatedAt = DateTime.UtcNow.AddHours(-1),
      UpdatedAt = DateTime.UtcNow.AddHours(-1),
    };
    repo.Charges.Add(c);
    var rec = new CardChargeReconciler(repo, gw, new FakeCardRepo(TimeProvider.System), NullLogger<CardChargeReconciler>.Instance);
    return (new CardSettlement(repo, gw, rec, NullLogger<CardSettlement>.Instance), repo, gw, c);
  }

  [Fact]
  public async Task BeginCapture_and_BeginVoid_are_mutually_exclusive_claims_on_the_same_charge()
  {
    var (s, repo, _, c) = Make();
    (await s.BeginCompletion(c.BookingId, c.Id)).SuccessOrDefault()!.Capture!.State.Should().Be(CardChargeState.Capturing);
    (await s.BeginVoid(c.BookingId)).SuccessOrDefault().Should().BeNull("a capture already owns it");
    (await s.BeginCompletion(c.BookingId, c.Id)).SuccessOrDefault()!.Capture.Should().BeNull();

    var (s2, repo2, _, c2) = Make();
    (await s2.BeginVoid(c2.BookingId)).SuccessOrDefault()!.State.Should().Be(CardChargeState.Voiding);
    (await s2.BeginCompletion(c2.BookingId, c2.Id)).SuccessOrDefault()!.Capture.Should().BeNull("a void already owns it");
    repo.Charges[0].State.Should().Be(CardChargeState.Capturing);
    repo2.Charges[0].State.Should().Be(CardChargeState.Voiding);
    repo.Charges.Skip(1).Should().OnlyContain(x => x.DeclineCode == "late_ticket_unpaid", "the losing completion is recorded for collection");
  }

  [Fact]
  public async Task Capture_success_records_the_captured_amount()
  {
    var (s, repo, gw, c) = Make(CardChargeState.Capturing);
    await s.Capture(c);
    repo.Charges.Single().State.Should().Be(CardChargeState.Captured);
    repo.Charges.Single().CapturedAmount.Should().Be(25m);
    gw.Captures.Should().Equal("int_1");
  }

  [Fact]
  public async Task A_refused_capture_with_an_open_hold_is_CaptureFailed_and_the_hold_is_released_on_its_own_track()
  {
    var (s, repo, gw, c) = Make(CardChargeState.Capturing);
    gw.CaptureAnswer = _ => new CaptureOutcome { Kind = CaptureKind.Refused, Code = "capture_declined", HoldOpen = true };
    gw.VoidSucceeds = false;

    await s.Capture(c);
    repo.Charges.Single().State.Should().Be(CardChargeState.CaptureFailed);
    repo.Charges.Single().ReleasePending.Should().BeTrue("the void was not confirmed");
    (await s.RetryCaptures(DateTime.UtcNow)).Should().Be(0, "no capture retry for a refusal");

    gw.VoidSucceeds = true;
    repo.Backoffs.Clear();
    (await s.RetryReleases(DateTime.UtcNow)).Should().Be(1);
    repo.Charges.Single().ReleasePending.Should().BeFalse();
    repo.Charges.Single().State.Should().Be(CardChargeState.CaptureFailed, "the D4 worklist keeps it");
  }

  [Fact]
  public async Task A_terminal_uncaptured_intent_is_CaptureFailed_with_no_release()
  {
    var (s, repo, gw, c) = Make(CardChargeState.Capturing);
    gw.CaptureAnswer = _ => new CaptureOutcome { Kind = CaptureKind.Refused, Code = "intent_cancelled", HoldOpen = false };
    await s.Capture(c);
    repo.Charges.Single().ReleasePending.Should().BeFalse();
    gw.Voids.Should().BeEmpty();
  }

  [Fact]
  public async Task An_unclear_capture_stays_Capturing_and_the_worker_retries_then_finishes()
  {
    var (s, repo, gw, c) = Make(CardChargeState.Capturing);
    gw.CaptureAnswer = _ => new CaptureOutcome { Kind = CaptureKind.Unknown };
    await s.Capture(c);
    repo.Charges.Single().State.Should().Be(CardChargeState.Capturing);

    repo.Backoffs.Clear();
    gw.CaptureAnswer = ch => new CaptureOutcome { Kind = CaptureKind.Captured, Amount = ch.Amount };
    (await s.RetryCaptures(DateTime.UtcNow)).Should().Be(1);
    repo.Charges.Single().State.Should().Be(CardChargeState.Captured);
  }

  [Fact]
  public async Task A_gateway_that_throws_never_escapes_Capture_or_Void()
  {
    var (s, repo, gw, c) = Make(CardChargeState.Capturing);
    gw.CaptureAnswer = _ => throw new InvalidOperationException("boom");
    await s.Capture(c);
    repo.Charges.Single().State.Should().Be(CardChargeState.Capturing);
  }

  [Fact]
  public async Task Void_marks_Voided_only_when_the_gateway_confirms_and_the_worker_retries_otherwise()
  {
    var (s, repo, gw, c) = Make();
    var claimed = (await s.BeginVoid(c.BookingId)).SuccessOrDefault()!;
    gw.VoidSucceeds = false;
    await s.Void(claimed);
    repo.Charges.Single().State.Should().Be(CardChargeState.Voiding);

    gw.VoidSucceeds = true;
    repo.Backoffs.Clear();
    (await s.RetryVoids(DateTime.UtcNow)).Should().Be(1);
    repo.Charges.Single().State.Should().Be(CardChargeState.Voided);
  }

  [Theory]
  [InlineData(CardChargeState.Capturing)]
  [InlineData(CardChargeState.Captured)]
  public async Task A_void_never_touches_money_that_is_being_or_was_captured(CardChargeState state)
  {
    var (s, repo, gw, c) = Make(state);
    (await s.BeginVoid(c.BookingId)).SuccessOrDefault().Should().BeNull();
    (await s.AdminVoid(c.Id)).SuccessOrDefault().Should().BeFalse();
    gw.Voids.Should().BeEmpty();
    repo.Charges.Single().State.Should().Be(state);
  }

  [Fact]
  public async Task Admin_void_refuses_a_buying_booking_and_voids_an_idle_one()
  {
    var (s, repo, gw, c) = Make();
    repo.ClaimBookingStatus = BookStatus.Buying;
    (await s.AdminVoid(c.Id)).SuccessOrDefault().Should().BeFalse();
    gw.Voids.Should().BeEmpty();

    repo.ClaimBookingStatus = BookStatus.Pending;
    (await s.AdminVoid(c.Id)).SuccessOrDefault().Should().BeTrue();
    repo.Charges.Single().State.Should().Be(CardChargeState.Voided);
  }

  [Fact]
  public async Task Resolve_needs_a_released_hold()
  {
    var (s, repo, _, c) = Make(CardChargeState.CaptureFailed);
    repo.Charges[0] = c with { ReleasePending = true };
    (await s.AdminResolve(c.Id)).SuccessOrDefault().Should().BeFalse("the hold is still open");
    repo.Charges[0] = repo.Charges[0] with { ReleasePending = false };
    (await s.AdminResolve(c.Id)).SuccessOrDefault().Should().BeTrue();
  }

  [Fact]
  public async Task A_charge_webhook_for_a_foreign_request_id_is_ignored()
  {
    var (s, repo, gw, c) = Make(CardChargeState.Capturing);
    await s.OnChargeEvent("not-ours");
    await s.OnChargeEvent("ssa_zzzz");
    repo.Charges.Single().State.Should().Be(CardChargeState.Capturing);
  }

  [Fact]
  public void The_admin_card_routes_are_OnlyAdmin()
  {
    foreach (var name in new[] { nameof(CardController.Charges), nameof(CardController.VoidCharge), nameof(CardController.ResolveCharge) })
      typeof(CardController).GetMethod(name)!.GetCustomAttribute<AuthorizeAttribute>()!.Policy.Should().Be(AuthPolicies.OnlyAdmin);
  }
}
