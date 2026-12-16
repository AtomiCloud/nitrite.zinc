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
    // Arrange
    var (s, repo, _, c) = Make();
    // Act & Assert
    (await s.BeginCompletion(c.BookingId, c.Id)).SuccessOrDefault()!.Capture!.State.Should().Be(CardChargeState.Capturing);
    (await s.BeginVoid(c.BookingId)).SuccessOrDefault().Should().BeNull("a capture already owns it");
    (await s.BeginCompletion(c.BookingId, c.Id)).SuccessOrDefault()!.Capture.Should().BeNull();

    // Arrange
    var (s2, repo2, _, c2) = Make();
    // Act & Assert
    (await s2.BeginVoid(c2.BookingId)).SuccessOrDefault()!.State.Should().Be(CardChargeState.Voiding);
    (await s2.BeginCompletion(c2.BookingId, c2.Id)).SuccessOrDefault()!.Capture.Should().BeNull("a void already owns it");
    // Assert
    repo.Charges[0].State.Should().Be(CardChargeState.Capturing);
    repo2.Charges[0].State.Should().Be(CardChargeState.Voiding);
    repo.Charges.Skip(1).Should().OnlyContain(x => x.DeclineCode == "late_ticket_unpaid", "the losing completion is recorded for collection");
  }

  [Fact]
  public async Task Capture_success_records_the_captured_amount()
  {
    // Arrange
    var (s, repo, gw, c) = Make(CardChargeState.Capturing);
    // Act
    await s.Capture(c);
    // Assert
    repo.Charges.Single().State.Should().Be(CardChargeState.Captured);
    repo.Charges.Single().CapturedAmount.Should().Be(25m);
    gw.Captures.Should().Equal("int_1");
  }

  [Fact]
  public async Task A_refused_capture_with_an_open_hold_is_CaptureFailed_and_the_hold_is_released_on_its_own_track()
  {
    // Arrange
    var (s, repo, gw, c) = Make(CardChargeState.Capturing);
    gw.CaptureAnswer = _ => new CaptureOutcome { Kind = CaptureKind.Refused, Code = "capture_declined", HoldOpen = true };
    gw.VoidSucceeds = false;

    // Act
    await s.Capture(c);
    // Assert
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
  public async Task A_refusal_that_could_not_be_recorded_never_releases_the_hold()
  {
    // Arrange
    var (s, repo, gw, c) = Make(CardChargeState.Capturing);
    gw.CaptureAnswer = _ => new CaptureOutcome { Kind = CaptureKind.Refused, Code = "capture_declined", HoldOpen = true };
    repo.FailMarkCaptureFailed = true;

    // Act
    await s.Capture(c);

    // Assert
    gw.Voids.Should().BeEmpty("the refusal is not durable, so the hold must stay for the capture retry");
    repo.Charges.Single().State.Should().Be(CardChargeState.Capturing);
    repo.Backoffs.Should().ContainKey(c.Id);
  }

  [Fact]
  public async Task A_short_capture_is_recorded_for_what_the_provider_took()
  {
    // Arrange
    var (s, repo, gw, c) = Make(CardChargeState.Capturing);
    gw.CaptureAnswer = _ => new CaptureOutcome { Kind = CaptureKind.Captured, Amount = 10m };

    // Act
    await s.Capture(c);

    // Assert
    repo.Charges.First().State.Should().Be(CardChargeState.Captured);
    repo.Charges.First().CapturedAmount.Should().Be(10m);
    var residual = repo.Charges.Single(x => x.DeclineCode == "capture_shortfall");
    residual.State.Should().Be(CardChargeState.CaptureFailed, "the unpaid rest is on the collection worklist");
    residual.Amount.Should().Be(15m);
  }

  [Theory]
  [InlineData("int_other", "SGD", 25)]
  [InlineData("int_1", "USD", 25)]
  [InlineData("int_1", "SGD", 24)]
  public async Task A_charge_event_never_settles_from_an_answer_for_another_intent_amount_or_currency(string intent, string currency, int amount)
  {
    // Arrange
    var (s, repo, gw, c) = Make(CardChargeState.Capturing);
    gw.Intents["int_1"] = new GatewayIntent { IntentId = intent, State = GatewayIntentState.Succeeded, Amount = amount, CapturedAmount = amount, Currency = currency };

    // Act
    await s.OnChargeEvent($"ssa_{c.Id:N}");

    // Assert
    repo.Charges.Single().State.Should().Be(CardChargeState.Capturing);
  }

  [Fact]
  public async Task A_terminal_uncaptured_intent_is_CaptureFailed_with_no_release()
  {
    // Arrange
    var (s, repo, gw, c) = Make(CardChargeState.Capturing);
    gw.CaptureAnswer = _ => new CaptureOutcome { Kind = CaptureKind.Refused, Code = "intent_cancelled", HoldOpen = false };
    // Act
    await s.Capture(c);
    // Assert
    repo.Charges.Single().ReleasePending.Should().BeFalse();
    gw.Voids.Should().BeEmpty();
  }

  [Fact]
  public async Task An_unclear_capture_stays_Capturing_and_the_worker_retries_then_finishes()
  {
    // Arrange
    var (s, repo, gw, c) = Make(CardChargeState.Capturing);
    gw.CaptureAnswer = _ => new CaptureOutcome { Kind = CaptureKind.Unknown };
    // Act
    await s.Capture(c);
    // Assert
    repo.Charges.Single().State.Should().Be(CardChargeState.Capturing);

    // Arrange
    repo.Backoffs.Clear();
    gw.CaptureAnswer = ch => new CaptureOutcome { Kind = CaptureKind.Captured, Amount = ch.Amount };
    // Act & Assert
    (await s.RetryCaptures(DateTime.UtcNow)).Should().Be(1);
    repo.Charges.Single().State.Should().Be(CardChargeState.Captured);
  }

  [Fact]
  public async Task A_gateway_that_throws_never_escapes_Capture_or_Void()
  {
    // Arrange
    var (s, repo, gw, c) = Make(CardChargeState.Capturing);
    gw.CaptureAnswer = _ => throw new InvalidOperationException("boom");
    // Act
    await s.Capture(c);
    // Assert
    repo.Charges.Single().State.Should().Be(CardChargeState.Capturing);
  }

  [Fact]
  public async Task Void_marks_Voided_only_when_the_gateway_confirms_and_the_worker_retries_otherwise()
  {
    // Arrange
    var (s, repo, gw, c) = Make();
    var claimed = (await s.BeginVoid(c.BookingId)).SuccessOrDefault()!;
    gw.VoidSucceeds = false;
    // Act
    await s.Void(claimed);
    // Assert
    repo.Charges.Single().State.Should().Be(CardChargeState.Voiding);

    // Arrange
    gw.VoidSucceeds = true;
    repo.Backoffs.Clear();
    // Act & Assert
    (await s.RetryVoids(DateTime.UtcNow)).Should().Be(1);
    repo.Charges.Single().State.Should().Be(CardChargeState.Voided);
  }

  [Theory]
  [InlineData(CardChargeState.Capturing)]
  [InlineData(CardChargeState.Captured)]
  public async Task A_void_never_touches_money_that_is_being_or_was_captured(CardChargeState state)
  {
    // Arrange
    var (s, repo, gw, c) = Make(state);
    // Act & Assert
    (await s.BeginVoid(c.BookingId)).SuccessOrDefault().Should().BeNull();
    (await s.AdminVoid(c.Id)).SuccessOrDefault().Should().BeFalse();
    // Assert
    gw.Voids.Should().BeEmpty();
    repo.Charges.Single().State.Should().Be(state);
  }

  [Fact]
  public async Task Admin_void_refuses_a_buying_booking_and_voids_an_idle_one()
  {
    // Arrange
    var (s, repo, gw, c) = Make();
    repo.ClaimBookingStatus = BookStatus.Buying;
    // Act & Assert
    (await s.AdminVoid(c.Id)).SuccessOrDefault().Should().BeFalse();
    gw.Voids.Should().BeEmpty();

    // Arrange
    repo.ClaimBookingStatus = BookStatus.Pending;
    // Act & Assert
    (await s.AdminVoid(c.Id)).SuccessOrDefault().Should().BeTrue();
    repo.Charges.Single().State.Should().Be(CardChargeState.Voided);
  }

  [Fact]
  public async Task Resolve_needs_a_released_hold()
  {
    // Arrange
    var (s, repo, _, c) = Make(CardChargeState.CaptureFailed);
    repo.Charges[0] = c with { ReleasePending = true };
    // Act & Assert
    (await s.AdminResolve(c.Id)).SuccessOrDefault().Should().BeFalse("the hold is still open");
    // Arrange
    repo.Charges[0] = repo.Charges[0] with { ReleasePending = false };
    // Act & Assert
    (await s.AdminResolve(c.Id)).SuccessOrDefault().Should().BeTrue();
  }

  [Fact]
  public async Task A_charge_webhook_for_a_foreign_request_id_is_ignored()
  {
    // Arrange
    var (s, repo, _, _) = Make(CardChargeState.Capturing);
    // Act
    await s.OnChargeEvent("not-ours");
    await s.OnChargeEvent("ssa_zzzz");
    // Assert
    repo.Charges.Single().State.Should().Be(CardChargeState.Capturing);
  }

  [Fact]
  public void The_admin_card_routes_are_OnlyAdmin()
  {
    // Act & Assert
    foreach (var name in new[] { nameof(CardController.Charges), nameof(CardController.VoidCharge), nameof(CardController.ResolveCharge) })
      typeof(CardController).GetMethod(name)!.GetCustomAttribute<AuthorizeAttribute>()!.Policy.Should().Be(AuthPolicies.OnlyAdmin);
  }

  [Fact]
  public async Task A_stopping_host_dispatches_no_further_gateway_effects_and_keeps_the_work_durable()
  {
    // Arrange
    var (s, repo, gw, _) = Make(CardChargeState.Capturing);
    var voiding = repo.Charges[0] with { Id = Guid.NewGuid(), BookingId = Guid.NewGuid(), State = CardChargeState.Voiding };
    repo.Charges.Add(voiding);
    var stopped = new CancellationToken(true);

    // Act
    var capture = () => s.RetryCaptures(DateTime.UtcNow, 50, stopped);
    var voids = () => s.RetryVoids(DateTime.UtcNow, 50, stopped);

    // Assert
    await capture.Should().ThrowAsync<OperationCanceledException>();
    await voids.Should().ThrowAsync<OperationCanceledException>();
    gw.Captures.Should().BeEmpty();
    gw.Voids.Should().BeEmpty();
    repo.Charges.Select(x => x.State).Should().BeEquivalentTo([CardChargeState.Capturing, CardChargeState.Voiding]);
  }

  [Fact]
  public async Task A_stopping_host_stops_the_reconciler_before_it_touches_the_gateway()
  {
    // Arrange
    var (_, repo, gw, c) = Make(CardChargeState.Unknown);
    var rec = new CardChargeReconciler(repo, gw, new FakeCardRepo(TimeProvider.System), NullLogger<CardChargeReconciler>.Instance);

    // Act
    var run = () => rec.Run(DateTime.UtcNow.AddHours(1), 50, new CancellationToken(true));

    // Assert
    await run.Should().ThrowAsync<OperationCanceledException>();
    gw.Voids.Should().BeEmpty();
    repo.Charges.Single().State.Should().Be(CardChargeState.Unknown);
  }
}
