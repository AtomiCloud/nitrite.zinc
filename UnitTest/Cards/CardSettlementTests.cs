using System.Reflection;
using App.Modules.Cards.API.V1;
using App.StartUp.Registry;
using Domain.Card;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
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
    return (new CardSettlement(repo, null!, gw, NullLogger<CardSettlement>.Instance), repo, gw, c);
  }

  [Fact]
  public async Task BeginCapture_moves_only_an_authorized_charge_and_a_second_call_finds_nothing()
  {
    var (s, repo, _, c) = Make();
    var first = await s.BeginCapture(c.BookingId);
    first.SuccessOrDefault()!.State.Should().Be(CardChargeState.Capturing);
    (await s.BeginCapture(c.BookingId)).SuccessOrDefault().Should().BeNull();
    repo.Charges.Single().State.Should().Be(CardChargeState.Capturing);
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
  public async Task A_refused_capture_is_CaptureFailed_with_no_retry()
  {
    var (s, repo, gw, c) = Make(CardChargeState.Capturing);
    gw.CaptureAnswer = _ => new CaptureOutcome { Kind = CaptureKind.Refused, Code = "capture_declined" };
    await s.Capture(c);
    repo.Charges.Single().State.Should().Be(CardChargeState.CaptureFailed);
    (await s.RetryCaptures(DateTime.UtcNow)).Should().Be(0);
    gw.Captures.Should().HaveCount(1);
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
  public async Task A_gateway_that_throws_never_escapes_Capture()
  {
    var (s, repo, gw, c) = Make(CardChargeState.Capturing);
    gw.CaptureAnswer = _ => throw new InvalidOperationException("boom");
    await s.Capture(c);
    repo.Charges.Single().State.Should().Be(CardChargeState.Capturing);
  }

  [Fact]
  public async Task ReleaseHold_voids_an_authorized_hold_only_when_the_gateway_confirms()
  {
    var (s, repo, gw, c) = Make();
    gw.VoidSucceeds = false;
    await s.ReleaseHold(c.BookingId);
    repo.Charges.Single().State.Should().Be(CardChargeState.Authorized, "the reconciler finishes an unconfirmed void");

    gw.VoidSucceeds = true;
    await s.ReleaseHold(c.BookingId);
    repo.Charges.Single().State.Should().Be(CardChargeState.Voided);
  }

  [Theory]
  [InlineData(CardChargeState.Capturing)]
  [InlineData(CardChargeState.Captured)]
  public async Task ReleaseHold_never_voids_money_that_is_being_or_was_captured(CardChargeState state)
  {
    var (s, repo, gw, c) = Make(state);
    await s.ReleaseHold(c.BookingId);
    gw.Voids.Should().BeEmpty();
    repo.Charges.Single().State.Should().Be(state);
  }

  [Fact]
  public void The_admin_card_routes_are_OnlyAdmin()
  {
    foreach (var name in new[] { nameof(CardController.Charges), nameof(CardController.VoidCharge) })
    {
      var a = typeof(CardController).GetMethod(name)!.GetCustomAttribute<AuthorizeAttribute>();
      a!.Policy.Should().Be(AuthPolicies.OnlyAdmin);
    }
  }
}
