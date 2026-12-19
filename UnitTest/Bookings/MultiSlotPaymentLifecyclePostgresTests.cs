using App.Modules.Bookings;
using App.Modules.Bookings.Data;
using App.Modules.Cards.Data;
using App.StartUp.Database;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Booking;
using Domain.Card;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UnitTest.Cards;
using L = UnitTest.Bookings.MultiSlotLifecyclePostgresTests;

namespace UnitTest.Bookings;

// The money boundary of a multi-slot / party card booking, through the REAL BookingService, the REAL card settlement
// (real CardChargeRepository, fake gateway) and the real cancellation outbox, against a real Postgres (opt-in with
// ZINC_TEST_PG). Every test asserts BOTH the booking and the exact card charge / gateway calls, because the safety
// property is "which authorisation was captured or voided".
[Collection("MultiSlotSafety")]
public class MultiSlotPaymentLifecyclePostgresTests
{
  private static readonly string? Conn = Environment.GetEnvironmentVariable("ZINC_TEST_PG");
  private static readonly TimeOnly Early = L.Early;
  private static readonly TimeOnly Late = L.Late;

  // ------------------------------------------------------------------ fixture

  private sealed class Mail : IBookingNotificationService
  {
    private static Task<Result<Unit>> Ok() => Task.FromResult(new Unit().ToResult());

    public Task<Result<Unit>> NotifyBookingCompleted(Booking booking) => Ok();

    public Task<Result<Unit>> NotifyBookingCancelled(Booking booking) => Ok();

    public Task<Result<Unit>> NotifyBookingTerminated(Booking booking) => Ok();

    public Task<Result<Unit>> NotifyBookingRefunded(Booking booking) => Ok();

    public Task<Result<Unit>> NotifyBookingDuplicate(Booking booking) => Ok();

    public Task<Result<Unit>> NotifyBookingManualIntervention(Booking booking) => Ok();
  }

  private sealed class Store : IBookingStorage
  {
    public Task<Result<Unit>> Remove(string key) => Task.FromResult((Result<Unit>)new Unit());

    public Task<Result<string>> Save(Stream stream) => Task.FromResult((Result<string>)("file-" + Guid.NewGuid().ToString("N")));

    public Task<Result<string>> Get(string key) => Task.FromResult((Result<string>)"file-url");

    public Task<Result<bool>> Exists(string key) => Task.FromResult((Result<bool>)true);
  }

  internal sealed record World(MainDbContext Db, BookingService Svc, FakePayGateway Gateway, L.Events Events);

  private sealed class ThrowingCdc(bool persistent) : IBookingCdcRepository
  {
    public int Calls;
    public Task<Result<Unit>> Add(string action)
    {
      this.Calls++;
      System.Transactions.Transaction.Current.Should().BeNull();
      if (persistent || this.Calls == 1)
        throw new InvalidOperationException("Injected Redis failure after commit");
      return Task.FromResult(new Unit().ToResult());
    }
  }

  private sealed class PublisherClock : TimeProvider
  {
    public DateTimeOffset Now = DateTimeOffset.UtcNow.AddSeconds(1);
    public override DateTimeOffset GetUtcNow() => this.Now;
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task AFailedPinNotificationCannotUndoOrMisreportACommittedAdoption(bool persistent)
  {
    if (Conn == null) return;
    await using var db = L.NewDb();
    await L.GuardOn(db);
    var booking = await L.Seed(db);
    var party = new BookingPartyData { Id = Guid.NewGuid(), UserId = booking.UserId, CreatedAt = DateTime.UtcNow };
    db.BookingParties.Add(party);
    booking.PartyId = party.Id;
    await db.SaveChangesAsync();
    var cdc = new ThrowingCdc(persistent);
    var charges = new CardChargeRepository(db, TimeProvider.System, NullLogger<CardChargeRepository>.Instance);
    var card = await db.SavedCards.AsNoTracking().SingleAsync(x => x.UserId == booking.UserId && x.Status == 1);
    CardCharge charge;
    await using (var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted))
    {
      charge = (await charges.OpenAuthorizing(booking.Id, card.Id, booking.UserId, 10m)).Get()!;
      await tx.CommitAsync();
    }
    var intent = "intent_committed_" + charge.Id.ToString("N");
    var result = await charges.AuthorizeAndStartBuying(charge.Id, booking.Id, intent, Early);
    result.IsSuccess().Should().BeTrue(result.FailureOrDefault()?.ToString());
    result.Get().Should().BeTrue();
    cdc.Calls.Should().Be(0, "buying only commits the invalidation; Redis is never called on its response path");
    var queued = await db.BookingCdcOutbox.AsNoTracking().SingleAsync(x => x.BookingId == booking.Id);
    queued.Action.Should().Be("pin");
    var clock = new PublisherClock();
    var publisher = new BookingCdcOutboxPublisher(db, cdc, clock, NullLogger<BookingCdcOutboxPublisher>.Instance);
    (await publisher.PublishOne(eventId: queued.Id)).Should().BeTrue();
    (await db.BookingCdcOutbox.AsNoTracking().SingleAsync(x => x.Id == queued.Id)).Attempts.Should().Be(1);
    clock.Now = clock.Now.AddSeconds(3);
    (await publisher.PublishOne(eventId: queued.Id)).Should().BeTrue();
    cdc.Calls.Should().Be(2, "the background publisher retries a retained event after its backoff");
    (await db.BookingCdcOutbox.AsNoTracking().AnyAsync(x => x.Id == queued.Id)).Should().Be(persistent);
    (await Row(booking.Id)).Status.Should().Be((byte)BookStatus.Buying);
    (await Charge(charge.Id)).State.Should().Be((byte)CardChargeState.Authorized);
    (await Charge(charge.Id)).IntentId.Should().Be(intent);
    (await Party(party.Id)).PinnedTime.Should().Be(Early);
  }

  private static async Task<HashSet<Guid>> PinEvents(Guid bookingId)
  {
    await using var db = L.NewDb();
    return [.. (await db.BookingCdcOutbox.AsNoTracking().Where(x => x.BookingId == bookingId && x.Action == "pin")
      .Select(x => x.Id).ToListAsync())];
  }

  private static async Task PublishNewPin(World w, Guid bookingId, HashSet<Guid> before)
  {
    var added = (await PinEvents(bookingId)).Except(before).ToArray();
    added.Should().ContainSingle();
    await using var db = L.NewDb();
    var publisher = new BookingCdcOutboxPublisher(db, w.Events, TimeProvider.System, NullLogger<BookingCdcOutboxPublisher>.Instance);
    (await publisher.PublishOne(eventId: added[0])).Should().BeTrue();
  }

  internal static async Task<World> NewWorld()
  {
    var db = L.NewDb();
    await L.GuardOn(db);
    var gateway = new FakePayGateway();
    var events = new L.Events();
    var charges = new CardChargeRepository(db, TimeProvider.System, NullLogger<CardChargeRepository>.Instance);
    var settlement = new CardSettlement(charges, gateway, null!, NullLogger<CardSettlement>.Instance);
    var svc = new BookingService(
      L.Repo(db, events),
      new Store(),
      null!,
      null!,
      L.Tx(),
      null!,
      null!,
      null!,
      events,
      new Mail(),
      null!,
      null!,
      null!,
      NullLogger<BookingService>.Instance,
      settlement: settlement,
      cancellations: new BookingCancellationRepository(db, TimeProvider.System, NullLogger<BookingCancellationRepository>.Instance)
    );
    return new World(db, svc, gateway, events);
  }

  internal sealed record Bought(BookingData Booking, Guid Attempt, Guid Token);

  // a feature booking taken to Buying by the real card buyer (the attempt id is the charge id)
  internal static async Task<Bought> Buy(
    World w,
    TimeOnly? time = null,
    string? passport = null,
    DateOnly? date = null,
    bool party = false
  )
  {
    var b = await L.Seed(w.Db, passport, date, true);
    if (party)
    {
      var p = new BookingPartyData { Id = Guid.NewGuid(), UserId = b.UserId, CreatedAt = DateTime.UtcNow };
      w.Db.BookingParties.Add(p);
      b.PartyId = p.Id;
      await w.Db.SaveChangesAsync();
    }
    var bought = await L.Buy(b.Id, time ?? Early, w.Gateway);
    bought.IsSuccess().Should().BeTrue(bought.FailureOrDefault()?.ToString());
    return new Bought(b, bought.Get()!.PaymentAttemptId!.Value, Guid.NewGuid());
  }

  internal static async Task<Bought> Fenced(World w, TimeOnly? time = null, string? passport = null, bool party = false)
  {
    var b = await Buy(w, time, passport, party: party);
    var granted = await w.Svc.Paying(b.Booking.Id, b.Attempt, b.Token);
    granted.IsSuccess().Should().BeTrue(granted.FailureOrDefault()?.ToString());
    return b;
  }

  private static BookingAttemptEvidenceRequest Proof(string tag, TimeOnly? train = null, string kind = "verified") =>
    new(train ?? Early, "bk_" + tag + "_" + Guid.NewGuid().ToString("N")[..10], "tk_" + tag + "_" + Guid.NewGuid().ToString("N")[..10], kind);

  [Theory]
  [InlineData(BookStatus.Completed)]
  [InlineData(BookStatus.Terminated)]
  [InlineData(BookStatus.Refunded)]
  [InlineData(BookStatus.Cancelled)]
  [InlineData(BookStatus.Duplicate)]
  public async Task AnEndedGrantOnlyVerifiesItsRecordedTicketAndNeverTakesOwnershipOfAnother(BookStatus ended)
  {
    if (Conn == null) return;
    var w = await NewWorld();
    var b = await Fenced(w);
    var original = Proof("recorded");
    (await Complete(w, b, original, b.Attempt, machine: true, token: b.Token)).IsSuccess().Should().BeTrue();
    await w.Db.Bookings.Where(x => x.Id == b.Booking.Id)
      .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, (byte)ended));
    var unrelated = Proof("unrelated");
    var observed = (await w.Svc.RecordAttemptEvidence(b.Booking.Id, b.Attempt, b.Token, unrelated)).Get();
    observed.Kind.Should().Be("observed");
    observed.Unreconciled.Should().BeTrue();
    (await w.Db.KtmbTickets.AsNoTracking().AnyAsync(x => x.BookingNumber == unrelated.BookingNumber
      && x.TicketNumber == unrelated.TicketNumber)).Should().BeFalse();
    var replay = (await w.Svc.RecordAttemptEvidence(b.Booking.Id, b.Attempt, b.Token, original)).Get();
    replay.Kind.Should().Be("verified");
    replay.Unreconciled.Should().BeFalse();
    (await w.Svc.RecordAttemptEvidence(b.Booking.Id, b.Attempt, b.Token, original)).Get().Id.Should().Be(replay.Id);
    var other = await Fenced(w);
    (await Complete(w, other, unrelated, other.Attempt, machine: true, token: other.Token))
      .IsSuccess().Should().BeTrue("the late report did not poison ownership of the other booking's ticket");
  }

  private static async Task<BookingData> Row(Guid id)
  {
    await using var db = L.NewDb();
    return await db.Bookings.AsNoTracking().SingleAsync(x => x.Id == id);
  }

  private static async Task<CardChargeData[]> Charges(Guid bookingId)
  {
    await using var db = L.NewDb();
    return await db.CardCharges.AsNoTracking().Where(x => x.BookingId == bookingId).ToArrayAsync();
  }

  private static async Task<CardChargeData> Charge(Guid chargeId)
  {
    await using var db = L.NewDb();
    return await db.CardCharges.AsNoTracking().SingleAsync(x => x.Id == chargeId);
  }

  private static async Task<BookingAttemptEvidenceData[]> Evidence(Guid bookingId)
  {
    await using var db = L.NewDb();
    return await db.BookingAttemptEvidence.AsNoTracking().Where(x => x.BookingId == bookingId).ToArrayAsync();
  }

  private static async Task<BookingPartyData> Party(Guid id)
  {
    await using var db = L.NewDb();
    return await db.BookingParties.AsNoTracking().SingleAsync(x => x.Id == id);
  }

  private static string? Code(Result<BookingPrincipal?> r) => (r.FailureOrDefault() as BookingSubmitException)?.Code;

  private static Task<Result<BookingPrincipal?>> Complete(
    World w,
    Bought b,
    BookingAttemptEvidenceRequest proof,
    Guid? attempt,
    bool machine,
    Guid? token
  ) =>
    w.Svc.CompleteForAttempt(
      b.Booking.Id,
      proof.BookingNumber,
      proof.TicketNumber,
      new MemoryStream([1, 2, 3]),
      null,
      attempt,
      machine,
      proof.Train,
      token
    );

  private static void NothingTouchedAtTheGateway(World w)
  {
    w.Gateway.Captures.Should().BeEmpty("no authorisation may be captured");
    w.Gateway.Voids.Should().BeEmpty("no authorisation may be voided");
  }

  // ------------------------------------------------------------------ completion and capture

  [Fact]
  public async Task Admin_completion_with_current_verified_evidence_captures_exactly_the_attempts_charge()
  {
    if (Conn == null)
      return;
    var w = await NewWorld();
    var b = await Fenced(w, Late);
    var proof = Proof("admin-ok", Late);
    (await w.Svc.RecordAttemptEvidence(b.Booking.Id, b.Attempt, b.Token, proof)).Get().Kind.Should().Be("verified");

    var done = await Complete(w, b, proof, attempt: null, machine: false, token: null);

    done.IsSuccess().Should().BeTrue(done.FailureOrDefault()?.ToString());
    var row = await Row(b.Booking.Id);
    row.Status.Should().Be((byte)BookStatus.Completed);
    row.Time.Should().Be(Late, "completion writes the train that was bought");
    row.BookingNo.Should().Be(proof.BookingNumber);
    var charge = await Charge(b.Attempt);
    charge.State.Should().Be((byte)CardChargeState.Captured);
    w.Gateway.Captures.Should().Equal(charge.IntentId);
    w.Gateway.Voids.Should().BeEmpty();
    (await Charges(b.Booking.Id)).Should().ContainSingle();
  }

  [Fact]
  public async Task Machine_completion_by_the_grant_holder_captures_the_attempts_charge_and_stores_verified_evidence()
  {
    if (Conn == null)
      return;
    var w = await NewWorld();
    var b = await Fenced(w);
    var proof = Proof("machine-ok");

    var done = await Complete(w, b, proof, b.Attempt, machine: true, token: b.Token);

    done.IsSuccess().Should().BeTrue(done.FailureOrDefault()?.ToString());
    (await Row(b.Booking.Id)).Status.Should().Be((byte)BookStatus.Completed);
    (await Charge(b.Attempt)).State.Should().Be((byte)CardChargeState.Captured);
    w.Gateway.Captures.Should().ContainSingle();
    (await Evidence(b.Booking.Id)).Should().ContainSingle(e => e.Kind == "verified" && e.AttemptId == b.Attempt);
  }

  [Fact]
  public async Task Admin_completion_naming_a_stale_attempt_is_denied_even_when_the_current_attempt_has_verified_evidence()
  {
    if (Conn == null)
      return;
    var w = await NewWorld();
    var b = await Fenced(w);
    var proof = Proof("stale-admin");
    (await w.Svc.RecordAttemptEvidence(b.Booking.Id, b.Attempt, b.Token, proof)).Get().Kind.Should().Be("verified");

    // the admin names an older attempt: the completion cannot be attributed, so nothing may move
    var done = await Complete(w, b, proof, attempt: Guid.NewGuid(), machine: false, token: null);

    done.IsFailure().Should().BeTrue("a ticket bound to another attempt must not capture this attempt's hold");
    var row = await Row(b.Booking.Id);
    row.Status.Should().Be((byte)BookStatus.Buying);
    row.BookingNo.Should().BeNull();
    (await Charge(b.Attempt)).State.Should().Be((byte)CardChargeState.Authorized);
    NothingTouchedAtTheGateway(w);
  }

  [Fact]
  public async Task Admin_completion_with_only_observed_evidence_is_denied_and_nothing_is_captured()
  {
    if (Conn == null)
      return;
    var w = await NewWorld();
    var b = await Fenced(w);
    var proof = Proof("observed");
    // a worker without the grant token can only ever observe
    (await w.Svc.RecordAttemptEvidence(b.Booking.Id, b.Attempt, Guid.NewGuid(), proof)).Get().Kind.Should().Be("observed");

    var done = await Complete(w, b, proof, attempt: null, machine: false, token: null);

    Code(done).Should().Be("evidence_required");
    (await Row(b.Booking.Id)).Status.Should().Be((byte)BookStatus.Buying);
    (await Charge(b.Attempt)).State.Should().Be((byte)CardChargeState.Authorized);
    NothingTouchedAtTheGateway(w);
  }

  [Theory]
  [InlineData(BookStatus.Completed)]
  [InlineData(BookStatus.Terminated)]
  public async Task A_stale_machine_completion_after_the_booking_ended_keeps_the_evidence_and_changes_no_charge(BookStatus ended)
  {
    if (Conn == null)
      return;
    var w = await NewWorld();
    var b = await Fenced(w);
    var good = Proof("good");
    var first = await Complete(w, b, good, b.Attempt, machine: true, token: b.Token);
    first.IsSuccess().Should().BeTrue(first.FailureOrDefault()?.ToString());
    if (ended == BookStatus.Terminated)
      await w.Db.Bookings.Where(x => x.Id == b.Booking.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, (byte)ended));
    var capturesBefore = w.Gateway.Captures.Count;
    var chargeBefore = await Charge(b.Attempt);

    var oldAttempt = Guid.NewGuid();
    var late = Proof("late-ticket");
    var stale = await Complete(w, b, late, oldAttempt, machine: true, token: Guid.NewGuid());

    Code(stale).Should().Be("stale", "a proof of an older attempt is never a completion");
    var row = await Row(b.Booking.Id);
    row.Status.Should().Be((byte)ended);
    row.BookingNo.Should().Be(good.BookingNumber, "the recorded ticket is not replaced");
    (await Evidence(b.Booking.Id)).Should().Contain(e =>
      e.AttemptId == oldAttempt && e.BookingNumber == late.BookingNumber && e.Kind == "observed" && e.Unreconciled);
    var chargeAfter = await Charge(b.Attempt);
    chargeAfter.State.Should().Be(chargeBefore.State);
    w.Gateway.Captures.Count.Should().Be(capturesBefore, "no second capture");
    w.Gateway.Voids.Should().BeEmpty("a stale proof never voids anything");
    (await Charges(b.Booking.Id)).Should().ContainSingle();
  }

  // ------------------------------------------------------------------ pay-not-sent (the compare-and-set abort)

  [Fact]
  public async Task Pay_not_sent_before_the_fence_write_reopens_the_booking_and_voids_exactly_that_attempt()
  {
    if (Conn == null)
      return;
    var w = await NewWorld();
    var b = await Buy(w);

    var aborted = await w.Svc.PayNotSent(b.Booking.Id, b.Attempt, b.Token);

    aborted.IsSuccess().Should().BeTrue(aborted.FailureOrDefault()?.ToString());
    var row = await Row(b.Booking.Id);
    row.Status.Should().Be((byte)BookStatus.Pending);
    row.PayStartedAt.Should().BeNull();
    var charge = await Charge(b.Attempt);
    charge.State.Should().Be((byte)CardChargeState.Voided);
    w.Gateway.Voids.Should().Equal(charge.IntentId);
    w.Gateway.Captures.Should().BeEmpty();

    // the booking can be bought again, on another time, with a NEW attempt
    var again = await L.Buy(b.Booking.Id, Late, w.Gateway);
    again.IsSuccess().Should().BeTrue(again.FailureOrDefault()?.ToString());
    again.Get()!.PaymentAttemptId.Should().NotBe(b.Attempt);
    (await Charge(b.Attempt)).State.Should().Be((byte)CardChargeState.Voided);
  }

  [Fact]
  public async Task Pay_not_sent_after_the_fence_write_needs_the_same_token_and_then_voids_exactly_that_attempt()
  {
    if (Conn == null)
      return;
    var w = await NewWorld();
    var b = await Fenced(w);

    var other = await w.Svc.PayNotSent(b.Booking.Id, b.Attempt, Guid.NewGuid());
    Code(other).Should().Be("stale", "another token never owned this fence");
    (await Row(b.Booking.Id)).Status.Should().Be((byte)BookStatus.Buying);
    (await Row(b.Booking.Id)).PayStartedAt.Should().NotBeNull();
    (await Charge(b.Attempt)).State.Should().Be((byte)CardChargeState.Authorized);
    NothingTouchedAtTheGateway(w);

    var mine = await w.Svc.PayNotSent(b.Booking.Id, b.Attempt, b.Token);

    mine.IsSuccess().Should().BeTrue(mine.FailureOrDefault()?.ToString());
    var row = await Row(b.Booking.Id);
    row.Status.Should().Be((byte)BookStatus.Pending);
    row.PayStartedAt.Should().BeNull("the abort clears the fence it owned");
    row.PayToken.Should().BeNull();
    var charge = await Charge(b.Attempt);
    charge.State.Should().Be((byte)CardChargeState.Voided);
    w.Gateway.Voids.Should().Equal(charge.IntentId);
  }

  [Fact]
  public async Task Verified_proof_for_the_attempt_blocks_the_abort()
  {
    if (Conn == null)
      return;
    var w = await NewWorld();
    var b = await Fenced(w);
    (await w.Svc.RecordAttemptEvidence(b.Booking.Id, b.Attempt, b.Token, Proof("issued"))).Get().Kind.Should().Be("verified");

    // KTMB already returned a ticket for this attempt: "Pay was not sent" is no longer true
    var aborted = await w.Svc.PayNotSent(b.Booking.Id, b.Attempt, b.Token);

    aborted.IsFailure().Should().BeTrue("an issued ticket must never be re-opened for another train");
    var row = await Row(b.Booking.Id);
    row.Status.Should().Be((byte)BookStatus.Buying);
    row.PayStartedAt.Should().NotBeNull();
    (await Charge(b.Attempt)).State.Should().Be((byte)CardChargeState.Authorized);
    NothingTouchedAtTheGateway(w);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task Observed_evidence_does_not_strand_the_grant_holders_authorisation_or_party_pin(bool fenced)
  {
    if (Conn == null)
      return;
    var w = await NewWorld();
    var b = await Buy(w, party: true);
    if (fenced)
      (await w.Svc.Paying(b.Booking.Id, b.Attempt, b.Token)).IsSuccess().Should().BeTrue();
    // An unauthenticated observation is not proof that this token sent Pay.
    (await w.Svc.RecordAttemptEvidence(b.Booking.Id, b.Attempt, Guid.NewGuid(), Proof("seen"))).Get().Kind.Should().Be("observed");

    var aborted = await w.Svc.PayNotSent(b.Booking.Id, b.Attempt, b.Token);

    aborted.IsSuccess().Should().BeTrue(aborted.FailureOrDefault()?.ToString());
    (await Row(b.Booking.Id)).Status.Should().Be((byte)BookStatus.Pending);
    (await Charge(b.Attempt)).State.Should().Be((byte)CardChargeState.Voided);
    w.Gateway.Voids.Should().Equal((await Charge(b.Attempt)).IntentId);
    (await Party(b.Booking.PartyId!.Value)).PinnedTime.Should().BeNull();
  }

  [Fact]
  public async Task ParkingARevertedPendingMemberRecreatesThePinAndPublishesCdcAfterCommit()
  {
    if (Conn == null) return;
    var w = await NewWorld();
    var b = await Buy(w, party: true);
    (await w.Svc.PayNotSent(b.Booking.Id, b.Attempt, b.Token)).IsSuccess().Should().BeTrue();
    (await Party(b.Booking.PartyId!.Value)).PinnedTime.Should().BeNull();
    w.Events.Actions.Clear();
    var before = await PinEvents(b.Booking.Id);
    (await w.Svc.ManualIntervention(b.Booking.Id, b.Attempt, true, BookStatus.Pending)).IsSuccess().Should().BeTrue();
    (await Party(b.Booking.PartyId.Value)).PinnedTime.Should().Be(Early);
    w.Events.Actions.Should().BeEmpty("the committed pin event waits in the outbox, not in the request");
    await PublishNewPin(w, b.Booking.Id, before);
    w.Events.Actions.Should().Equal("pin");
    var persistedBeforeReplay = await PinEvents(b.Booking.Id);
    (await w.Svc.ManualIntervention(b.Booking.Id, b.Attempt, true, BookStatus.RequireManualIntervention)).IsSuccess().Should().BeTrue();
    (await PinEvents(b.Booking.Id)).Should().BeEquivalentTo(persistedBeforeReplay, "an unchanged pin must not enqueue another event");
    w.Events.Actions.Should().ContainSingle("an unchanged pin needs no second CDC event").Which.Should().Be("pin");
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task RecoveryExpiryNeverEndsAFencedRecycledRowWhetherOrNotItIsExcluded(bool excluded)
  {
    if (Conn == null) return;
    var w = await NewWorld();
    var b = await Fenced(w, party: true);
    await w.Db.Bookings.Where(x => x.Id == b.Booking.Id).ExecuteUpdateAsync(s => s
      .SetProperty(x => x.Status, (byte)BookStatus.Pending)
      .SetProperty(x => x.FirstRecoveringAt, DateTime.UtcNow.AddHours(-4)));
    var policy = new RecoveryPolicy
    { MaxRetries = 10, MaxWindow = TimeSpan.FromHours(1), MinDepartureLead = TimeSpan.FromHours(2) };
    var result = await w.Svc.ExpireRecovery(policy, excluded ? new HashSet<Guid> { b.Booking.Id } : null);
    result.IsSuccess().Should().BeTrue();
    result.Get().Should().NotContain(x => x.Id == b.Booking.Id);
    (await Row(b.Booking.Id)).Status.Should().Be((byte)BookStatus.Pending);
    (await Row(b.Booking.Id)).PayToken.Should().Be(b.Token);
    (await Charge(b.Attempt)).State.Should().Be((byte)CardChargeState.Authorized);
    (await Party(b.Booking.PartyId!.Value)).PinnedTime.Should().Be(Early);
    NothingTouchedAtTheGateway(w);
  }

  [Fact]
  public async Task A_machine_refund_of_a_pending_feature_booking_after_its_deadline_needs_no_attempt_id_but_an_explicit_one_is_checked()
  {
    if (Conn == null)
      return;
    var w = await NewWorld();
    var b = await Buy(w);
    (await w.Svc.PayNotSent(b.Booking.Id, b.Attempt, b.Token)).IsSuccess().Should().BeTrue();
    // the latest requested departure has passed (helium's refunder lists it)
    await w.Db.Bookings.Where(x => x.Id == b.Booking.Id)
      .ExecuteUpdateAsync(s => s.SetProperty(x => x.Date, new DateOnly(2020, 1, 1)));

    (await w.Svc.Refund(b.Booking.Id, false, Guid.NewGuid(), true)).FailureOrDefault()
      .Should().BeOfType<BookingSubmitException>().Which.Code.Should().Be("stale");
    (await Row(b.Booking.Id)).Status.Should().Be((byte)BookStatus.Pending);

    var refunded = await w.Svc.Refund(b.Booking.Id, acceptLoss: false, attemptId: null, attemptRequired: true);

    refunded.IsSuccess().Should().BeTrue(refunded.FailureOrDefault()?.ToString());
    (await Row(b.Booking.Id)).Status.Should().Be((byte)BookStatus.Refunded);
    w.Gateway.Captures.Should().BeEmpty();
  }

  [Fact]
  public async Task A_fenced_attempt_cannot_be_reopened_refunded_cancelled_or_marked_duplicate_by_automation()
  {
    if (Conn == null)
      return;
    var w = await NewWorld();
    var b = await Fenced(w);
    await w.Db.Bookings.Where(x => x.Id == b.Booking.Id)
      .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastBuyingAt, DateTime.UtcNow.AddMinutes(-30)));

    Code(await w.Svc.Revert(b.Booking.Id, false, null, false)).Should().Be("pay_started", "helium's cron");
    Code(await w.Svc.Revert(b.Booking.Id, true, b.Attempt, true)).Should().Be("pay_started", "even an admin force");
    Code(await w.Svc.Duplicate(b.Booking.Id, b.Attempt, true)).Should().Be("pay_started");
    Code(await w.Svc.Cancel(null, b.Booking.Id)).Should().Be("pay_started");
    (await w.Svc.Refund(b.Booking.Id)).FailureOrDefault().Should().BeOfType<BookingSubmitException>()
      .Which.Code.Should().Be("pay_started");

    (await Row(b.Booking.Id)).Status.Should().Be((byte)BookStatus.Buying);
    (await Charge(b.Attempt)).State.Should().Be((byte)CardChargeState.Authorized);
    NothingTouchedAtTheGateway(w);
  }

  [Fact]
  public async Task The_helium_revert_exception_covers_only_an_unfenced_row_without_an_attempt_id_on_the_admin_route()
  {
    if (Conn == null)
      return;
    var w = await NewWorld();
    var b = await Buy(w);
    await w.Db.Bookings.Where(x => x.Id == b.Booking.Id)
      .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastBuyingAt, DateTime.UtcNow.AddMinutes(-30)));

    // the machine route always carries the attempt id: omitting it is refused
    (await w.Svc.Revert(b.Booking.Id, false, null, true)).IsFailure().Should().BeTrue();
    (await Row(b.Booking.Id)).Status.Should().Be((byte)BookStatus.Buying);
    (await Charge(b.Attempt)).State.Should().Be((byte)CardChargeState.Authorized);

    // helium's cron (admin route, no attempt id, stuck > 5 min, unfenced) is accepted, and voids exactly this hold
    var reverted = await w.Svc.Revert(b.Booking.Id, false, null, false);

    reverted.IsSuccess().Should().BeTrue(reverted.FailureOrDefault()?.ToString());
    (await Row(b.Booking.Id)).Status.Should().Be((byte)BookStatus.Pending);
    (await Charge(b.Attempt)).State.Should().Be((byte)CardChargeState.Voided);
    w.Gateway.Voids.Should().ContainSingle();
  }

  // ------------------------------------------------------------------ cancel racing a new authorisation

  internal sealed class HeldGateway(FakePayGateway inner, CardAuthKind kind) : ICardPaymentGateway
  {
    public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Guid? ChargeId;

    public async Task<CardAuthOutcome> Authorize(CardAuthRequest request)
    {
      this.ChargeId = request.ChargeId;
      this.Started.TrySetResult();
      await this.Release.Task.WaitAsync(TimeSpan.FromSeconds(30));
      return new CardAuthOutcome
      {
        Kind = kind,
        IntentId = kind == CardAuthKind.Authorized ? "held_" + request.ChargeId.ToString("N") : null,
      };
    }

    public Task<bool> Void(Guid id, string intent) => inner.Void(id, intent);

    public Task<CaptureOutcome> Capture(CardCharge c) => inner.Capture(c);

    public Task<RefundOutcome> Refund(CardRefund r) => inner.Refund(r);

    public Task<RefundOutcome> GetRefund(string id) => inner.GetRefund(id);

    public Task<decimal?> RefundedSoFar(string id) => inner.RefundedSoFar(id);

    public Task<IReadOnlyList<ProviderRefund>?> RefundsOf(string id) => inner.RefundsOf(id);

    public Task<Result<GatewayIntent?>> Inspect(string id) => inner.Inspect(id);

    public Task<Result<GatewayIntent?>> FindByOrder(string id) => inner.FindByOrder(id);

    public Task<bool> SettleOrder(CardCharge c, string user) => inner.SettleOrder(c, user);
  }

  [Fact]
  public async Task A_pending_cancel_that_wins_while_the_authorisation_is_in_flight_voids_the_late_hold_exactly()
  {
    if (Conn == null)
      return;
    var w = await NewWorld();
    var b = await L.Seed(w.Db);
    var held = new HeldGateway(w.Gateway, CardAuthKind.Authorized);

    var buying = Task.Run(() => L.Buy(b.Id, Early, held));
    await held.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));
    var cancelled = await w.Svc.Cancel(b.UserId, b.Id);
    cancelled.IsSuccess().Should().BeTrue(cancelled.FailureOrDefault()?.ToString());
    held.Release.SetResult();
    var late = await buying;

    late.IsFailure().Should().BeTrue("the booking was cancelled while the card authorised");
    var row = await Row(b.Id);
    row.Status.Should().Be((byte)BookStatus.Cancelled, "the cancel won; the late authorisation never adopts a closed booking");
    row.BuyAttemptId.Should().BeNull();
    var charges = await Charges(b.Id);
    charges.Should().ContainSingle();
    charges[0].Id.Should().Be(held.ChargeId!.Value);
    charges[0].State.Should().Be((byte)CardChargeState.Voided, "the late hold is cancelled at the gateway");
    w.Gateway.Voids.Should().Equal("held_" + held.ChargeId!.Value.ToString("N"));
    w.Gateway.Captures.Should().BeEmpty();
  }

  [Fact]
  public async Task A_pending_cancel_wins_over_an_authorisation_whose_outcome_is_unknown_and_nothing_is_adopted()
  {
    if (Conn == null)
      return;
    var w = await NewWorld();
    var b = await L.Seed(w.Db);
    var held = new HeldGateway(w.Gateway, CardAuthKind.Unknown);

    var buying = Task.Run(() => L.Buy(b.Id, Late, held));
    await held.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));
    var cancelled = await w.Svc.Cancel(b.UserId, b.Id);
    cancelled.IsSuccess().Should().BeTrue(cancelled.FailureOrDefault()?.ToString());
    held.Release.SetResult();
    var late = await buying;

    late.IsFailure().Should().BeTrue();
    (await Row(b.Id)).Status.Should().Be((byte)BookStatus.Cancelled);
    (await Row(b.Id)).BuyAttemptId.Should().BeNull();
    (await Charges(b.Id)).Should().NotContain(c => c.State == (byte)CardChargeState.Authorized || c.State == (byte)CardChargeState.Captured,
      "an unknown hold is never adopted by, or captured for, a cancelled booking");
    w.Gateway.Captures.Should().BeEmpty();
  }

  // ------------------------------------------------------------------ ending a fenced row keeps the fence and the pin

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task An_accept_loss_refund_keeps_the_fence_and_the_pin_until_the_latest_departure_sweep_in_either_order(bool sweepFirst)
  {
    if (Conn == null)
      return;
    var w = await NewWorld();
    var passport = "fence_" + Guid.NewGuid().ToString("N");
    var b = await Fenced(w, Early, passport, party: true);
    var partyId = b.Booking.PartyId!.Value;
    (await Party(partyId)).PinnedTime.Should().Be(Early);

    var parked = await w.Svc.ManualIntervention(b.Booking.Id, b.Attempt, true, BookStatus.Buying);
    parked.IsSuccess().Should().BeTrue(parked.FailureOrDefault()?.ToString());

    // an automatic exit is still refused; staff end it with an explicit acceptance of the loss
    Code(await w.Svc.Revert(b.Booking.Id, true, b.Attempt, true)).Should().Be("pay_started");
    var departed = BookingPurchaseTiming.DepartureUtc(b.Booking.Date, Late).AddMinutes(1);
    var sweeper = new MultiSlotSafetyService(
      L.NewDb(),
      L.Keyer, NullLogger<MultiSlotSafetyService>.Instance
    );

    if (sweepFirst)
      await sweeper.Sweep(departed);
    var refunded = await w.Svc.Refund(b.Booking.Id, true, b.Attempt, true);
    refunded.IsSuccess().Should().BeTrue(refunded.FailureOrDefault()?.ToString());
    (await Row(b.Booking.Id)).Status.Should().Be((byte)BookStatus.Refunded);
    (await Charge(b.Attempt)).State.Should().Be((byte)CardChargeState.Voided, "the customer gets the money back");

    if (!sweepFirst)
    {
      // refunded but not departed: the possible ticket still counts
      var held = await Row(b.Booking.Id);
      held.PayStartedAt.Should().NotBeNull();
      held.FenceResolvedAt.Should().BeNull("only the sweep resolves a fence");
      (await Party(partyId)).PinnedTime.Should().Be(Early, "the pin outlives the refund");
      var other = await L.Seed(w.Db, passport, b.Booking.Date);
      var blocked = await L.Buy(other.Id, Late, w.Gateway);
      (blocked.FailureOrDefault() as BookingSubmitException)?.Code.Should().Be("passenger_busy");

      // the sweep is global (other tests' older rows may resolve); only THIS booking must be untouched
      await sweeper.Sweep(departed.AddHours(-12));
      (await Row(b.Booking.Id)).FenceResolvedAt.Should().BeNull();
      (await Party(partyId)).PinnedTime.Should().Be(Early);

      await sweeper.Sweep(departed);
    }

    (await Row(b.Booking.Id)).FenceResolvedAt.Should().NotBeNull("the latest requested departure passed");
    (await Party(partyId)).PinnedTime.Should().BeNull("nothing is left to protect");
    (await Party(partyId)).PinnedByBookingId.Should().BeNull();
    (await Charge(b.Attempt)).State.Should().Be((byte)CardChargeState.Voided);
    w.Gateway.Captures.Should().BeEmpty();
  }

  // ------------------------------------------------------------------ KTMB cancellation confirmation

  [Fact]
  public async Task Ktmb_cancellation_confirmed_lifts_the_pin_and_emits_the_pin_event_only_after_the_commit()
  {
    if (Conn == null)
      return;
    var w = await NewWorld();
    var b = await Fenced(w, Early, party: true);
    var partyId = b.Booking.PartyId!.Value;
    (await Complete(w, b, Proof("to-terminate"), b.Attempt, machine: true, token: b.Token)).IsSuccess().Should().BeTrue();
    // the ticket was terminated; KTMB has not confirmed the cancellation yet
    await w.Db.Bookings.Where(x => x.Id == b.Booking.Id)
      .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, (byte)BookStatus.Terminated));
    (await new BookingCancellationRepository(w.Db, TimeProvider.System, NullLogger<BookingCancellationRepository>.Instance)
      .Record(b.Booking.Id)).IsSuccess().Should().BeTrue();
    (await Party(partyId)).PinnedTime.Should().Be(Early);
    var pinEventsBefore = w.Events.Actions.Count(a => a == "pin");
    var before = await PinEvents(b.Booking.Id);

    var confirmed = await w.Svc.ConfirmKtmbCancellation(b.Booking.Id, "run-1");

    confirmed.IsSuccess().Should().BeTrue(confirmed.FailureOrDefault()?.ToString());
    (await Party(partyId)).PinnedTime.Should().BeNull("the cancellation is confirmed: no seat is held any more");
    w.Events.Actions.Count(a => a == "pin").Should().Be(pinEventsBefore);
    await PublishNewPin(w, b.Booking.Id, before);
    w.Events.Actions.Count(a => a == "pin").Should().Be(pinEventsBefore + 1, "one pin event, emitted after the commit");

    // idempotent: confirming again changes nothing and emits nothing
    var persistedBeforeReplay = await PinEvents(b.Booking.Id);
    (await w.Svc.ConfirmKtmbCancellation(b.Booking.Id, "run-2")).IsSuccess().Should().BeTrue();
    (await PinEvents(b.Booking.Id)).Should().BeEquivalentTo(persistedBeforeReplay, "an unchanged pin must not enqueue another event");
    w.Events.Actions.Count(a => a == "pin").Should().Be(pinEventsBefore + 1);
  }

  // ------------------------------------------------------------------ ticket ownership, both arrival orders

  [Fact]
  public async Task A_ticket_owned_by_an_ordinary_booking_cannot_be_claimed_by_a_feature_booking_and_nothing_is_captured()
  {
    if (Conn == null)
      return;
    var w = await NewWorld();
    var ordinary = await L.Seed(w.Db, feature: false, status: BookStatus.Completed);
    var theirs = new BookingAttemptEvidenceRequest(Early, "bk_shared_" + Guid.NewGuid().ToString("N")[..10], "tk_shared_" + Guid.NewGuid().ToString("N")[..10]);
    var attached = await w.Svc.AttachTicket(ordinary.Id, theirs.BookingNumber, theirs.TicketNumber, new MemoryStream([9]));
    attached.IsSuccess().Should().BeTrue(attached.FailureOrDefault()?.ToString());

    var b = await Fenced(w);
    // the grant holder presents the same KTMB ticket: contested, so it is only an observation (kept, flagged)
    var seen = await w.Svc.RecordAttemptEvidence(b.Booking.Id, b.Attempt, b.Token, theirs with { Kind = "verified" });
    seen.IsSuccess().Should().BeTrue(seen.FailureOrDefault()?.ToString(), "evidence is never lost");
    seen.Get().Kind.Should().Be("observed");
    seen.Get().Unreconciled.Should().BeTrue();

    var done = await Complete(w, b, theirs, b.Attempt, machine: true, token: b.Token);

    done.IsFailure().Should().BeTrue();
    (await Row(b.Booking.Id)).Status.Should().Be((byte)BookStatus.Buying);
    (await Row(b.Booking.Id)).BookingNo.Should().BeNull();
    (await Charge(b.Attempt)).State.Should().Be((byte)CardChargeState.Authorized);
    w.Gateway.Captures.Should().BeEmpty("no capture for a ticket that belongs to someone else");
    (await Row(ordinary.Id)).BookingNo.Should().Be(theirs.BookingNumber);
  }

  [Fact]
  public async Task A_ticket_owned_by_a_feature_booking_cannot_be_attached_to_an_ordinary_booking()
  {
    if (Conn == null)
      return;
    var w = await NewWorld();
    var b = await Fenced(w);
    var ticket = Proof("owned-first");
    (await Complete(w, b, ticket, b.Attempt, machine: true, token: b.Token)).IsSuccess().Should().BeTrue();
    w.Gateway.Captures.Should().ContainSingle();

    var ordinary = await L.Seed(w.Db, feature: false, status: BookStatus.Completed);
    var attached = await w.Svc.AttachTicket(ordinary.Id, ticket.BookingNumber, ticket.TicketNumber, new MemoryStream([9]));

    attached.IsFailure().Should().BeTrue("the ticket is the feature booking's");
    (await Row(ordinary.Id)).BookingNo.Should().BeNull();
    (await Row(b.Booking.Id)).BookingNo.Should().Be(ticket.BookingNumber);
    w.Gateway.Captures.Should().ContainSingle("attaching a ticket never captures anything");
    w.Gateway.Voids.Should().BeEmpty();
    (await Charge(b.Attempt)).State.Should().Be((byte)CardChargeState.Captured);
  }
}
