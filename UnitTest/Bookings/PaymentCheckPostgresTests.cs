using System.Text.Json;
using App.Modules.Bookings.Data;
using App.Modules.Cards.Data;
using CSharp_Result;
using Domain.Booking;
using Domain.Card;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using L = UnitTest.Bookings.MultiSlotLifecyclePostgresTests;
using P = UnitTest.Bookings.MultiSlotPaymentLifecyclePostgresTests;

namespace UnitTest.Bookings;

// The payment-check audit trail and the proven not-paid resolution through the REAL BookingService, repository, card
// settlement and database (opt in with ZINC_TEST_PG). Every test asserts the booking, the audit rows AND the card
// charge / gateway calls: the safety property is "never reopen a row KTMB may have charged".
[Collection("MultiSlotSafety")]
public class PaymentCheckPostgresTests
{
  private static readonly string? Conn = Environment.GetEnvironmentVariable("ZINC_TEST_PG");

  private static readonly TimeSpan Buf = TimeSpan.FromMinutes(15);
  private static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);

  private static string? Code<T>(Result<T> r) => (r.FailureOrDefault() as BookingSubmitException)?.Code;

  // a feature row the card buyer took to Buying, fenced, parked in Recovering, whose fence started two hours ago
  private static async Task<P.Bought> Unclear(P.World w)
  {
    var b = await P.Fenced(w);
    var parked = await w.Svc.Recovering(b.Booking.Id, b.Attempt, true);
    parked.IsSuccess().Should().BeTrue(parked.FailureOrDefault()?.ToString());
    await using var db = L.NewDb();
    await db.Bookings.Where(x => x.Id == b.Booking.Id)
      .ExecuteUpdateAsync(s => s.SetProperty(x => x.PayStartedAt, DateTime.UtcNow.AddHours(-2)));
    return b;
  }

  private static KtmbNotPaidProof Proof()
  {
    var now = DateTimeOffset.UtcNow;
    return new KtmbNotPaidProof
    {
      WalletBeforeCents = 10_000, WalletAfterCents = 10_000, FareCents = 3_500, OtherDebitsCents = 0,
      ReadingAt = now.AddMinutes(-5), HoldExpiresAt = now.AddMinutes(-60), CleanScans = 3,
      FirstCleanScanAt = now.AddMinutes(-40), LastCleanScanAt = now.AddMinutes(-10),
    };
  }

  private static async Task<BookingData> Row(Guid id)
  {
    await using var db = L.NewDb();
    return await db.Bookings.AsNoTracking().SingleAsync(x => x.Id == id);
  }

  private static async Task<BookingPaymentCheckData[]> Checks(Guid bookingId)
  {
    await using var db = L.NewDb();
    return await db.BookingPaymentChecks.AsNoTracking().Where(x => x.BookingId == bookingId)
      .OrderBy(x => x.CheckedAt).ThenBy(x => x.Id).ToArrayAsync();
  }

  private static async Task<CardChargeData> Charge(Guid id)
  {
    await using var db = L.NewDb();
    return await db.CardCharges.AsNoTracking().SingleAsync(x => x.Id == id);
  }

  private static async Task<int> OutboxRows(Guid bookingId)
  {
    await using var db = L.NewDb();
    return await db.BookingCdcOutbox.AsNoTracking().CountAsync(x => x.BookingId == bookingId);
  }

  // nothing about the row, the audit trail, the card or the gateway moved
  private static async Task Untouched(P.World w, P.Bought b, BookStatus status = BookStatus.Recovering)
  {
    var row = await Row(b.Booking.Id);
    row.Status.Should().Be((byte)status);
    row.PayToken.Should().Be(b.Token);
    row.PayStartedAt.Should().NotBeNull();
    (await Checks(b.Booking.Id)).Should().BeEmpty();
    (await Charge(b.Attempt)).State.Should().Be((byte)CardChargeState.Authorized);
    w.Gateway.Voids.Should().BeEmpty();
    w.Gateway.Captures.Should().BeEmpty();
  }

  // ------------------------------------------------------------------ the resolution

  [Fact]
  public async Task AProvenNotPaidResolutionReopensTheRowVoidsThatAttemptAndWritesTheAuditLine()
  {
    if (Conn == null)
      return;
    var w = await P.NewWorld();
    var b = await Unclear(w);
    var outboxBefore = await OutboxRows(b.Booking.Id);
    var proof = Proof();

    var result = await w.Svc.KtmbNotPaid(b.Booking.Id, b.Attempt, b.Token, proof, Buf, MaxAge);

    result.IsSuccess().Should().BeTrue(result.FailureOrDefault()?.ToString());
    result.Get()!.Status.Status.Should().Be(BookStatus.Pending);
    var row = await Row(b.Booking.Id);
    row.Status.Should().Be((byte)BookStatus.Pending);
    row.CompletedAt.Should().BeNull();
    row.PayStartedAt.Should().BeNull("the fence is cleared");
    row.PayToken.Should().BeNull();
    row.BookingNo.Should().BeNull();
    (await OutboxRows(b.Booking.Id)).Should().BeGreaterThan(outboxBefore,
      "the feature row's status write commits the CDC outbox row tin learns Pending from");

    var checks = await Checks(b.Booking.Id);
    var line = checks.Should().ContainSingle().Subject;
    line.AttemptId.Should().Be(b.Attempt);
    line.Outcome.Should().Be("not_paid");
    line.Reason.Should().Be("ktmb_wallet_unchanged");
    line.CheckedAt.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1));
    var detail = JsonDocument.Parse(line.Detail).RootElement;
    detail.GetProperty("walletBeforeCents").GetInt64().Should().Be(proof.WalletBeforeCents);
    detail.GetProperty("walletAfterCents").GetInt64().Should().Be(proof.WalletAfterCents);
    detail.GetProperty("fareCents").GetInt64().Should().Be(proof.FareCents);
    detail.GetProperty("otherDebitsCents").GetInt64().Should().Be(proof.OtherDebitsCents);
    detail.GetProperty("cleanScans").GetInt32().Should().Be(3);
    detail.GetProperty("readingAt").GetDateTimeOffset().Should().BeCloseTo(proof.ReadingAt, TimeSpan.FromMilliseconds(1));
    detail.GetProperty("holdExpiresAt").GetDateTimeOffset().Should().BeCloseTo(proof.HoldExpiresAt, TimeSpan.FromMilliseconds(1));
    detail.GetProperty("firstCleanScanAt").GetDateTimeOffset().Should().BeCloseTo(proof.FirstCleanScanAt, TimeSpan.FromMilliseconds(1));
    detail.GetProperty("lastCleanScanAt").GetDateTimeOffset().Should().BeCloseTo(proof.LastCleanScanAt, TimeSpan.FromMilliseconds(1));

    var charge = await Charge(b.Attempt);
    charge.State.Should().Be((byte)CardChargeState.Voided, "exactly this attempt's authorisation is voided");
    w.Gateway.Voids.Should().Equal(charge.IntentId);
    w.Gateway.Captures.Should().BeEmpty();

    // a repeat is stale (the row is no longer Recovering) and changes nothing
    var again = await w.Svc.KtmbNotPaid(b.Booking.Id, b.Attempt, b.Token, proof, Buf, MaxAge);
    Code(again).Should().Be("stale");
    (await Checks(b.Booking.Id)).Should().ContainSingle();
    w.Gateway.Voids.Should().ContainSingle();

    // the booking is buyable again, as a new attempt
    var bought = await L.Buy(b.Booking.Id, L.Late, w.Gateway);
    bought.IsSuccess().Should().BeTrue(bought.FailureOrDefault()?.ToString());
    bought.Get()!.PaymentAttemptId.Should().NotBe(b.Attempt);
  }

  public static TheoryData<string> StaleCases => new() { "token", "attempt", "no_booking_row_fence", "booking_no", "buying", "ordinary" };

  [Theory]
  [MemberData(nameof(StaleCases))]
  public async Task AnyRowThatIsNotTheUnclearFencedAttemptIsStaleAndNothingMoves(string how)
  {
    if (Conn == null)
      return;
    var w = await P.NewWorld();
    var attemptArg = (Guid?)null;
    var tokenArg = (Guid?)null;
    P.Bought b;
    var status = BookStatus.Recovering;
    if (how == "buying")
    {
      b = await P.Fenced(w);
      status = BookStatus.Buying;
    }
    else if (how == "ordinary")
    {
      var ordinary = await L.Seed(w.Db, feature: false, status: BookStatus.Recovering);
      b = new P.Bought(ordinary, Guid.NewGuid(), Guid.NewGuid());
      await using var setup = L.NewDb();
      await setup.Bookings.Where(x => x.Id == ordinary.Id).ExecuteUpdateAsync(s => s
        .SetProperty(x => x.BuyAttemptId, b.Attempt).SetProperty(x => x.PayToken, b.Token)
        .SetProperty(x => x.PayStartedAt, DateTime.UtcNow.AddHours(-2)));
    }
    else
    {
      b = await Unclear(w);
      await using var setup = L.NewDb();
      if (how == "booking_no")
        await setup.Bookings.Where(x => x.Id == b.Booking.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.BookingNo, "BK-SEEN"));
      if (how == "no_booking_row_fence")
        await setup.Bookings.Where(x => x.Id == b.Booking.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.PayStartedAt, (DateTime?)null));
      if (how == "token")
        tokenArg = Guid.NewGuid();
      if (how == "attempt")
        attemptArg = Guid.NewGuid();
    }

    var result = await w.Svc.KtmbNotPaid(b.Booking.Id, attemptArg ?? b.Attempt, tokenArg ?? b.Token, Proof(), Buf, MaxAge);

    Code(result).Should().Be("stale");
    var row = await Row(b.Booking.Id);
    row.Status.Should().Be((byte)status);
    (await Checks(b.Booking.Id)).Should().BeEmpty();
    w.Gateway.Voids.Should().BeEmpty();
    w.Gateway.Captures.Should().BeEmpty();
    if (how == "ordinary" || how == "booking_no" || how == "no_booking_row_fence")
      return;
    row.PayToken.Should().Be(b.Token);
    row.PayStartedAt.Should().NotBeNull();
    (await Charge(b.Attempt)).State.Should().Be((byte)CardChargeState.Authorized);
  }

  [Fact]
  public async Task AnUnknownBookingIsNotFound()
  {
    if (Conn == null)
      return;
    var w = await P.NewWorld();
    var result = await w.Svc.KtmbNotPaid(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Proof(), Buf, MaxAge);
    result.IsFailure().Should().BeTrue();
    result.FailureOrDefault().Should().BeOfType<Domain.Exceptions.NotFoundException>();
  }

  [Theory]
  [InlineData("observed")]
  [InlineData("verified")]
  public async Task TicketEvidenceOfAnyKindForTheAttemptMeansHumansDecide(string wanted)
  {
    if (Conn == null)
      return;
    var w = await P.NewWorld();
    var b = await Unclear(w);
    var seen = await w.Svc.RecordAttemptEvidence(b.Booking.Id, b.Attempt, wanted == "verified" ? b.Token : null,
      new BookingAttemptEvidenceRequest(L.Early, "bk_" + Guid.NewGuid().ToString("N")[..10],
        "tk_" + Guid.NewGuid().ToString("N")[..10], wanted));
    seen.Get().Kind.Should().Be(wanted);

    var result = await w.Svc.KtmbNotPaid(b.Booking.Id, b.Attempt, b.Token, Proof(), Buf, MaxAge);

    Code(result).Should().Be("evidence_exists");
    (result.FailureOrDefault() as BookingSubmitException)!.Status.Should().Be(409);
    await Untouched(w, b);
  }

  [Theory]
  [InlineData("paid", true)]
  [InlineData("money_taken", true)]
  [InlineData("waiting", false)]
  [InlineData("unclear", false)]
  [InlineData("limit_reached", false)]
  [InlineData("not_paid", false)]
  public async Task OnlyACheckThatReportedTheMoneyPaidOrTakenBlocksTheResolution(string outcome, bool blocks)
  {
    if (Conn == null)
      return;
    var w = await P.NewWorld();
    var b = await Unclear(w);
    (await w.Svc.RecordPaymentCheck(b.Booking.Id, b.Attempt, Check(outcome))).IsSuccess().Should().BeTrue();
    // a check of ANOTHER attempt never blocks this one
    (await w.Svc.RecordPaymentCheck(b.Booking.Id, Guid.NewGuid(), Check("money_taken"))).IsSuccess().Should().BeTrue();

    var result = await w.Svc.KtmbNotPaid(b.Booking.Id, b.Attempt, b.Token, Proof(), Buf, MaxAge);

    if (blocks)
    {
      Code(result).Should().Be("evidence_exists");
      var row = await Row(b.Booking.Id);
      row.Status.Should().Be((byte)BookStatus.Recovering);
      row.PayToken.Should().Be(b.Token);
      (await Charge(b.Attempt)).State.Should().Be((byte)CardChargeState.Authorized);
      w.Gateway.Voids.Should().BeEmpty();
      (await Checks(b.Booking.Id)).Should().HaveCount(2, "no not_paid line was added");
    }
    else
    {
      result.IsSuccess().Should().BeTrue(result.FailureOrDefault()?.ToString());
      (await Row(b.Booking.Id)).Status.Should().Be((byte)BookStatus.Pending);
    }
  }

  [Fact]
  public async Task APaidReportAndTheResolutionRacingNeverBothWinTheRow()
  {
    if (Conn == null)
      return;
    for (var i = 0; i < 5; i++)
    {
      var resolver = await P.NewWorld();
      var reporter = await P.NewWorld();
      var b = await Unclear(resolver);

      var both = await Task.WhenAll(
        Task.Run(async () => (object)await resolver.Svc.KtmbNotPaid(b.Booking.Id, b.Attempt, b.Token, Proof(), Buf, MaxAge)),
        Task.Run(async () => (object)await reporter.Svc.RecordPaymentCheck(b.Booking.Id, b.Attempt, Check("paid"))));
      var resolved = (Result<BookingPrincipal?>)both[0];
      ((Result<BookingPaymentCheck>)both[1]).IsSuccess().Should().BeTrue();

      var lines = await Checks(b.Booking.Id);
      var paid = lines.Single(l => l.Outcome == "paid");
      if (resolved.IsSuccess())
      {
        // the row lock made the report wait: it was written after the resolution, never before it
        var notPaid = lines.Single(l => l.Outcome == "not_paid");
        paid.CheckedAt.Should().BeOnOrAfter(notPaid.CheckedAt);
        (await Row(b.Booking.Id)).Status.Should().Be((byte)BookStatus.Pending);
      }
      else
      {
        Code(resolved).Should().Be("evidence_exists");
        lines.Should().ContainSingle();
        await using var db = L.NewDb();
        (await Row(b.Booking.Id)).Status.Should().Be((byte)BookStatus.Recovering);
        resolver.Gateway.Voids.Should().BeEmpty();
      }
    }
  }

  [Fact]
  public async Task ALateTicketOfTheReopenedAttemptKeepsTheBookingFromBeingBoughtAgain()
  {
    if (Conn == null)
      return;
    var w = await P.NewWorld();
    var b = await Unclear(w);
    (await w.Svc.KtmbNotPaid(b.Booking.Id, b.Attempt, b.Token, Proof(), Buf, MaxAge)).IsSuccess().Should().BeTrue();

    // a delayed report of the old attempt's ticket lands after the row reopened, before anything bought it again
    var late = await w.Svc.RecordAttemptEvidence(b.Booking.Id, b.Attempt, b.Token,
      new BookingAttemptEvidenceRequest(L.Early, "bk_late_" + Guid.NewGuid().ToString("N")[..10],
        "tk_late_" + Guid.NewGuid().ToString("N")[..10], "verified"));
    late.Get().Kind.Should().Be("observed", "the pay grant went with the fence");
    late.Get().Unreconciled.Should().BeTrue();

    // the booking cannot even be claimed again (let alone granted a pay fence) over that unreconciled ticket
    var bought = await L.Buy(b.Booking.Id, L.Late, w.Gateway);
    Code(bought).Should().Be("passenger_busy");
    var row = await Row(b.Booking.Id);
    row.Status.Should().Be((byte)BookStatus.Pending);
    row.PayStartedAt.Should().BeNull();
  }

  // moves the attempt's train (Date + Time, Singapore time) to this many minutes from now
  private static async Task TrainIn(Guid bookingId, double minutes)
  {
    var sgt = DateTime.UtcNow.AddHours(8).AddMinutes(minutes);
    var date = DateOnly.FromDateTime(sgt);
    var time = TimeOnly.FromDateTime(sgt);
    await using var db = L.NewDb();
    await db.Bookings.Where(x => x.Id == bookingId)
      .ExecuteUpdateAsync(s => s.SetProperty(x => x.Date, date).SetProperty(x => x.Time, time));
  }

  [Theory]
  [InlineData(10)]
  [InlineData(1)]
  [InlineData(-30)]
  [InlineData(-600)]
  public async Task ATrainDepartingWithinTheBufferOrGoneIsPastCutoffAndNothingMoves(double minutes)
  {
    if (Conn == null)
      return;
    var w = await P.NewWorld();
    var b = await Unclear(w);
    await TrainIn(b.Booking.Id, minutes);

    var result = await w.Svc.KtmbNotPaid(b.Booking.Id, b.Attempt, b.Token, Proof(), Buf, MaxAge);

    Code(result).Should().Be("past_cutoff");
    (result.FailureOrDefault() as BookingSubmitException)!.Status.Should().Be(409);
    await Untouched(w, b);
  }

  [Fact]
  public async Task TheBufferIsTheCallersAndATrainBeyondItIsReopened()
  {
    if (Conn == null)
      return;
    var w = await P.NewWorld();
    var b = await Unclear(w);
    await TrainIn(b.Booking.Id, 30);

    Code(await w.Svc.KtmbNotPaid(b.Booking.Id, b.Attempt, b.Token, Proof(), TimeSpan.FromMinutes(45), MaxAge)).Should().Be("past_cutoff");
    await Untouched(w, b);

    var result = await w.Svc.KtmbNotPaid(b.Booking.Id, b.Attempt, b.Token, Proof(), Buf, MaxAge);

    result.IsSuccess().Should().BeTrue(result.FailureOrDefault()?.ToString());
    (await Row(b.Booking.Id)).Status.Should().Be((byte)BookStatus.Pending);
  }

  [Fact]
  public async Task AFenceOlderThanTheMaximumAgeIsPastCutoffAndNothingMoves()
  {
    if (Conn == null)
      return;
    var w = await P.NewWorld();
    var b = await Unclear(w);
    await using (var db = L.NewDb())
      await db.Bookings.Where(x => x.Id == b.Booking.Id)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.PayStartedAt, DateTime.UtcNow.AddHours(-25)));
    // a proof that would otherwise hold (the scans are after the fence start)
    var p = Proof() with { HoldExpiresAt = DateTimeOffset.UtcNow.AddHours(-24), FirstCleanScanAt = DateTimeOffset.UtcNow.AddHours(-23.5) };

    var result = await w.Svc.KtmbNotPaid(b.Booking.Id, b.Attempt, b.Token, p, Buf, MaxAge);

    Code(result).Should().Be("past_cutoff");
    (result.FailureOrDefault() as BookingSubmitException)!.Status.Should().Be(409);
    await Untouched(w, b);

    // within the limit, or a longer limit, the same proof is accepted (the fence is 25 h old)
    var longer = await w.Svc.KtmbNotPaid(b.Booking.Id, b.Attempt, b.Token, p, Buf, TimeSpan.FromHours(26));
    longer.IsSuccess().Should().BeTrue(longer.FailureOrDefault()?.ToString());
  }

  [Fact]
  public async Task StaleAndEvidenceAreReportedBeforeTheCutoffAndTheCutoffBeforeTheProof()
  {
    if (Conn == null)
      return;
    var w = await P.NewWorld();
    var b = await Unclear(w);
    await TrainIn(b.Booking.Id, 5);
    var broken = Proof() with { FareCents = 0 };

    Code(await w.Svc.KtmbNotPaid(b.Booking.Id, b.Attempt, Guid.NewGuid(), Proof(), Buf, MaxAge)).Should().Be("stale");
    Code(await w.Svc.KtmbNotPaid(b.Booking.Id, b.Attempt, b.Token, broken, Buf, MaxAge)).Should().Be("past_cutoff");
    (await w.Svc.RecordAttemptEvidence(b.Booking.Id, b.Attempt, null,
      new BookingAttemptEvidenceRequest(L.Early, "bk_cut_" + Guid.NewGuid().ToString("N")[..10],
        "tk_cut_" + Guid.NewGuid().ToString("N")[..10], "observed"))).IsSuccess().Should().BeTrue();
    Code(await w.Svc.KtmbNotPaid(b.Booking.Id, b.Attempt, b.Token, Proof(), Buf, MaxAge)).Should().Be("evidence_exists");
    var row = await Row(b.Booking.Id);
    row.Status.Should().Be((byte)BookStatus.Recovering);
    row.PayToken.Should().Be(b.Token);
    (await Checks(b.Booking.Id)).Should().BeEmpty();
    w.Gateway.Voids.Should().BeEmpty();
  }

  [Fact]
  public async Task EvidenceOfAnotherAttemptDoesNotBlockThisOne()
  {
    if (Conn == null)
      return;
    var w = await P.NewWorld();
    var b = await Unclear(w);
    var old = Guid.NewGuid();
    (await w.Svc.RecordAttemptEvidence(b.Booking.Id, old, null,
      new BookingAttemptEvidenceRequest(L.Early, "bk_old_" + Guid.NewGuid().ToString("N")[..10],
        "tk_old_" + Guid.NewGuid().ToString("N")[..10], "observed"))).IsSuccess().Should().BeTrue();

    var result = await w.Svc.KtmbNotPaid(b.Booking.Id, b.Attempt, b.Token, Proof(), Buf, MaxAge);

    result.IsSuccess().Should().BeTrue(result.FailureOrDefault()?.ToString());
    (await Row(b.Booking.Id)).Status.Should().Be((byte)BookStatus.Pending);
  }

  public static TheoryData<string> BrokenProofs => new()
  {
    "zero_fare", "wallet_moved", "other_debits", "one_scan", "short_scan_span", "hold_before_pay_start", "reading_in_future",
  };

  [Theory]
  [MemberData(nameof(BrokenProofs))]
  public async Task ABrokenProofIsRefusedWithoutChangingAnything(string how)
  {
    if (Conn == null)
      return;
    var w = await P.NewWorld();
    var b = await Unclear(w);
    var p = Proof();
    p = how switch
    {
      "zero_fare" => p with { FareCents = 0 },
      "wallet_moved" => p with { WalletAfterCents = p.WalletBeforeCents - p.FareCents },
      "other_debits" => p with { OtherDebitsCents = 1_000, WalletAfterCents = 9_000 },
      "one_scan" => p with { CleanScans = 1 },
      "short_scan_span" => p with { LastCleanScanAt = p.FirstCleanScanAt.AddMinutes(9) },
      "hold_before_pay_start" => p with { HoldExpiresAt = DateTimeOffset.UtcNow.AddHours(-3), FirstCleanScanAt = DateTimeOffset.UtcNow.AddHours(-3) },
      _ => p with { ReadingAt = DateTimeOffset.UtcNow.AddMinutes(5) },
    };

    var result = await w.Svc.KtmbNotPaid(b.Booking.Id, b.Attempt, b.Token, p, Buf, MaxAge);

    Code(result).Should().Be("invalid_proof");
    (result.FailureOrDefault() as BookingSubmitException)!.Status.Should().Be(400);
    await Untouched(w, b);
  }

  [Theory]
  [InlineData(CardChargeState.Capturing)]
  [InlineData(CardChargeState.Captured)]
  [InlineData(CardChargeState.CaptureFailed)]
  public async Task ACardThatWasCapturedOrIsBeingCapturedIsNeverReopenedOver(CardChargeState state)
  {
    if (Conn == null)
      return;
    var w = await P.NewWorld();
    var b = await Unclear(w);
    await using (var db = L.NewDb())
      await db.CardCharges.Where(x => x.Id == b.Attempt).ExecuteUpdateAsync(s => s.SetProperty(x => x.State, (byte)state));

    var result = await w.Svc.KtmbNotPaid(b.Booking.Id, b.Attempt, b.Token, Proof(), Buf, MaxAge);

    Code(result).Should().Be("stale");
    var row = await Row(b.Booking.Id);
    row.Status.Should().Be((byte)BookStatus.Recovering);
    row.PayToken.Should().Be(b.Token);
    (await Checks(b.Booking.Id)).Should().BeEmpty();
    w.Gateway.Voids.Should().BeEmpty();
  }

  [Fact]
  public async Task TwoConcurrentResolutionsReopenOnceAndVoidOnce()
  {
    if (Conn == null)
      return;
    var first = await P.NewWorld();
    var second = await P.NewWorld();
    var b = await Unclear(first);
    var proof = Proof();

    var results = await Task.WhenAll(
      Task.Run(() => first.Svc.KtmbNotPaid(b.Booking.Id, b.Attempt, b.Token, proof, Buf, MaxAge)),
      Task.Run(() => second.Svc.KtmbNotPaid(b.Booking.Id, b.Attempt, b.Token, proof, Buf, MaxAge)));

    results.Count(r => r.IsSuccess()).Should().Be(1);
    Code(results.Single(r => r.IsFailure())).Should().Be("stale");
    (await Checks(b.Booking.Id)).Should().ContainSingle();
    (await Row(b.Booking.Id)).Status.Should().Be((byte)BookStatus.Pending);
    (first.Gateway.Voids.Count + second.Gateway.Voids.Count).Should().Be(1);
  }

  [Fact]
  public async Task ATicketRecordedAtTheSameTimeEitherBlocksTheResolutionOrLandsAfterItAsAnUnreconciledObservation()
  {
    if (Conn == null)
      return;
    for (var i = 0; i < 5; i++)
    {
      var resolver = await P.NewWorld();
      var reporter = await P.NewWorld();
      var b = await Unclear(resolver);
      var ticket = new BookingAttemptEvidenceRequest(L.Early, "bk_race_" + Guid.NewGuid().ToString("N")[..10],
        "tk_race_" + Guid.NewGuid().ToString("N")[..10], "verified");

      var both = await Task.WhenAll(
        Task.Run(async () => (object)await resolver.Svc.KtmbNotPaid(b.Booking.Id, b.Attempt, b.Token, Proof(), Buf, MaxAge)),
        Task.Run(async () => (object)await reporter.Svc.RecordAttemptEvidence(b.Booking.Id, b.Attempt, b.Token, ticket)));
      var resolved = (Result<BookingPrincipal?>)both[0];
      var evidence = (Result<BookingAttemptEvidence>)both[1];
      evidence.IsSuccess().Should().BeTrue(evidence.FailureOrDefault()?.ToString());

      if (resolved.IsSuccess())
      {
        // the resolution won the row lock: the late ticket is an observation (the pay grant is gone) that holds
        // the passenger until staff look, never a proof that was ignored
        evidence.Get().Kind.Should().Be("observed");
        evidence.Get().Unreconciled.Should().BeTrue();
        (await Checks(b.Booking.Id)).Should().ContainSingle();
      }
      else
      {
        Code(resolved).Should().Be("evidence_exists");
        evidence.Get().Kind.Should().Be("verified");
        await Untouched(resolver, b);
      }
    }
  }

  // ------------------------------------------------------------------ the audit trail

  private static BookingPaymentCheckRequest Check(string outcome = "waiting", string reason = "ktmb_wallet_polled",
    string detail = """{"walletCents":1000}""") =>
    new(outcome, reason, JsonDocument.Parse(detail).RootElement.Clone());

  [Fact]
  public async Task EveryCheckOfEveryAttemptAndStatusIsAppendedAndReadBackOrdered()
  {
    if (Conn == null)
      return;
    var w = await P.NewWorld();
    var b = await P.Buy(w);
    var other = Guid.NewGuid();
    var before = DateTimeOffset.UtcNow;

    var recorded = new List<BookingPaymentCheck>();
    foreach (var (attempt, outcome) in new[] { (b.Attempt, "waiting"), (other, "unclear"), (b.Attempt, "paid"), (b.Attempt, "limit_reached") })
    {
      var r = await w.Svc.RecordPaymentCheck(b.Booking.Id, attempt, Check(outcome));
      r.IsSuccess().Should().BeTrue(r.FailureOrDefault()?.ToString());
      recorded.Add(r.Get());
    }
    // a terminal row still takes a record: the audit never depends on the status
    await using (var db = L.NewDb())
      await db.Bookings.Where(x => x.Id == b.Booking.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, (byte)BookStatus.Refunded));
    var late = (await w.Svc.RecordPaymentCheck(b.Booking.Id, b.Attempt, Check("money_taken", "ktmb_wallet_debited"))).Get();
    recorded.Add(late);

    recorded.Should().OnlyContain(r => r.BookingId == b.Booking.Id);
    recorded.Should().OnlyContain(r => r.CheckedAt >= before.AddSeconds(-1) && r.CheckedAt <= DateTimeOffset.UtcNow.AddSeconds(1),
      "CheckedAt is the server clock");
    late.Detail.GetProperty("walletCents").GetInt32().Should().Be(1000);

    var all = (await w.Svc.PaymentChecks(b.Booking.Id, null)).Get();
    all.Select(c => c.Id).Should().BeEquivalentTo(recorded.Select(c => c.Id));
    all.Should().BeInAscendingOrder(c => c.CheckedAt).And.HaveCount(5);
    all.Zip(all.Skip(1)).Where(p => p.First.CheckedAt == p.Second.CheckedAt)
      .Should().OnlyContain(p => p.First.Id.CompareTo(p.Second.Id) < 0, "ties are ordered by id");

    var mine = (await w.Svc.PaymentChecks(b.Booking.Id, b.Attempt)).Get();
    mine.Should().HaveCount(4).And.OnlyContain(c => c.AttemptId == b.Attempt);
    (await w.Svc.PaymentChecks(b.Booking.Id, other)).Get().Should().ContainSingle().Which.Outcome.Should().Be("unclear");
    (await w.Svc.PaymentChecks(b.Booking.Id, Guid.NewGuid())).Get().Should().BeEmpty();
  }

  [Fact]
  public async Task ARefusedCheckAppendsNothing()
  {
    if (Conn == null)
      return;
    var w = await P.NewWorld();
    var b = await P.Buy(w);
    var ordinary = await L.Seed(w.Db, feature: false);

    Code(await w.Svc.RecordPaymentCheck(ordinary.Id, b.Attempt, Check())).Should().Be("feature_required");
    (await w.Svc.RecordPaymentCheck(Guid.NewGuid(), b.Attempt, Check())).FailureOrDefault()
      .Should().BeOfType<Domain.Exceptions.NotFoundException>();
    Code(await w.Svc.RecordPaymentCheck(b.Booking.Id, Guid.Empty, Check())).Should().Be("invalid_payment_check");
    Code(await w.Svc.RecordPaymentCheck(b.Booking.Id, b.Attempt, Check("done"))).Should().Be("invalid_payment_check");
    Code(await w.Svc.RecordPaymentCheck(b.Booking.Id, b.Attempt, Check(reason: "Not Valid"))).Should().Be("invalid_payment_check");
    Code(await w.Svc.RecordPaymentCheck(b.Booking.Id, b.Attempt, Check(detail: "[]"))).Should().Be("invalid_payment_check");
    Code(await w.Svc.RecordPaymentCheck(b.Booking.Id, b.Attempt, Check(detail: $$"""{"k":"{{new string('a', 4100)}}"}"""))).Should().Be("invalid_payment_check");
    Code(await w.Svc.RecordPaymentCheck(b.Booking.Id, b.Attempt, Check(detail: """{"k":"a\u0000b"}"""))).Should().Be("invalid_payment_check");
    Code(await w.Svc.RecordPaymentCheck(b.Booking.Id, b.Attempt, Check(detail: """{"n":1e400}"""))).Should().Be("invalid_payment_check");
    Code(await w.Svc.RecordPaymentCheck(b.Booking.Id, b.Attempt, Check(detail: """{"n":1e-300}"""))).Should().Be("invalid_payment_check");
    Code(await w.Svc.RecordPaymentCheck(b.Booking.Id, b.Attempt, new BookingPaymentCheckRequest("waiting", "x", default))).Should().Be("invalid_payment_check");
    (await Checks(b.Booking.Id)).Should().BeEmpty();
    (await Checks(ordinary.Id)).Should().BeEmpty();
    (await w.Svc.PaymentChecks(ordinary.Id, null)).Get().Should().BeEmpty("an ordinary row has no trail");
    (await w.Svc.PaymentChecks(Guid.NewGuid(), null)).FailureOrDefault().Should().BeOfType<Domain.Exceptions.NotFoundException>();
  }

  [Fact]
  public async Task ADetailAtTheSizeBoundIsStoredIntact()
  {
    if (Conn == null)
      return;
    var w = await P.NewWorld();
    var b = await P.Buy(w);
    var detail = """{"k":"CJK","n":[1,2.5,null,true],"o":{"a":"b"}}""".Replace("CJK", new string('\u4e2d', 1300));
    var stored = await w.Svc.RecordPaymentCheck(b.Booking.Id, b.Attempt, Check(detail: detail));
    stored.IsSuccess().Should().BeTrue(stored.FailureOrDefault()?.ToString());
    var back = (await w.Svc.PaymentChecks(b.Booking.Id, b.Attempt)).Get().Single();
    back.Detail.GetProperty("k").GetString().Should().Be(new string('\u4e2d', 1300));
    back.Detail.GetProperty("n").GetArrayLength().Should().Be(4);
    back.Detail.GetProperty("o").GetProperty("a").GetString().Should().Be("b");
  }

  [Fact]
  public async Task TheDatabaseRefusesToChangeOrRemoveAnAuditLine()
  {
    if (Conn == null)
      return;
    var w = await P.NewWorld();
    var b = await P.Buy(w);
    var line = (await w.Svc.RecordPaymentCheck(b.Booking.Id, b.Attempt, Check())).Get();
    await using var db = L.NewDb();

    var update = async () => await db.Database.ExecuteSqlRawAsync(
      "UPDATE \"BookingPaymentChecks\" SET \"Outcome\" = 'paid' WHERE \"Id\" = {0}", line.Id);
    var delete = async () => await db.Database.ExecuteSqlRawAsync(
      "DELETE FROM \"BookingPaymentChecks\" WHERE \"Id\" = {0}", line.Id);
    var truncate = async () => await db.Database.ExecuteSqlRawAsync("TRUNCATE \"BookingPaymentChecks\"");
    // a booking with no card charge, so the audit line is the only row that holds it
    var bare = await L.Seed(w.Db);
    (await w.Svc.RecordPaymentCheck(bare.Id, Guid.NewGuid(), Check())).IsSuccess().Should().BeTrue();
    var booking = async () => await db.Database.ExecuteSqlRawAsync(
      "DELETE FROM \"Bookings\" WHERE \"Id\" = {0}", bare.Id);
    (await update.Should().ThrowAsync<Exception>()).Which.ToString().Should().Contain("append-only");
    (await delete.Should().ThrowAsync<Exception>()).Which.ToString().Should().Contain("append-only");
    (await truncate.Should().ThrowAsync<Exception>()).Which.ToString().Should().Contain("append-only");
    (await booking.Should().ThrowAsync<Exception>()).Which.Should().BeOfType<PostgresException>()
      .Which.Should().Match<PostgresException>(e => e.SqlState == PostgresErrorCodes.ForeignKeyViolation && e.ConstraintName == "FK_BookingPaymentChecks_Bookings_BookingId", "the booking is kept while it has an audit line");
    var kept = await Checks(b.Booking.Id);
    kept.Should().ContainSingle().Which.Outcome.Should().Be("waiting");
  }
}
