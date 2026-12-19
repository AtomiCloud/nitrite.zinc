using System.Security.Cryptography;
using System.Text.Json;
using App.Modules.Bookings.Data;
using App.Modules.Cards.Data;
using App.Modules.PayNow.Data;
using App.Modules.Transactions.Data;
using App.Modules.Users.Data;
using App.Modules.Wallets.Data;
using App.StartUp.Database;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Booking;
using Domain.PayNow;
using Domain.Transaction;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using UnitTest.Bookings;
using UnitTest.Cards;
using TransactionManager = App.Modules.System.TransactionManager;

namespace UnitTest.PayNow;

// PayNow orders against a REAL Postgres (opt in with ZINC_TEST_PG, like the card tests): the database half of an
// order, the queue-invisibility of unpaid bookings, activation / cancellation and the refund ledger.
public class PayNowPostgresTests
{
  private static readonly string? Conn = Environment.GetEnvironmentVariable("ZINC_TEST_PG");

  private sealed class Monitor(Dictionary<string, DatabaseOption> value) : IOptionsMonitor<Dictionary<string, DatabaseOption>>
  {
    public Dictionary<string, DatabaseOption> CurrentValue => value;
    public Dictionary<string, DatabaseOption> Get(string? name) => value;
    public IDisposable? OnChange(Action<Dictionary<string, DatabaseOption>, string?> listener) => null;
  }

  private static MainDbContext NewDb()
  {
    var conn = new NpgsqlConnectionStringBuilder(Conn!);
    return new MainDbContext(new Monitor(new()
    {
      [MainDbContext.Key] = new DatabaseOption
      {
        Host = conn.Host!,
        Port = conn.Port,
        Database = conn.Database!,
        User = conn.Username!,
        Password = conn.Password!,
      },
    }), NullLoggerFactory.Instance);
  }

  private static async Task<string> NewUser(MainDbContext db)
  {
    await PgMigrate.Once(db);
    var id = "paynow_" + Guid.NewGuid().ToString("N");
    db.Users.Add(new UserData { Id = id, Username = id });
    db.Wallets.Add(new WalletData { Id = Guid.NewGuid(), UserId = id, Usable = 25 });
    await db.SaveChangesAsync();
    return id;
  }

  private static DateOnly Slot() => new DateOnly(2100, 1, 1).AddDays(Random.Shared.Next(0, 1_000_000));

  private static BookingSubmitLine Line(DateOnly date, string passport = "PN123", bool priority = false) =>
    BookingSubmitTests.Line(passport, priority, priority ? "12" : "10") with
    { Booking = BookingSubmitTests.Line(passport).Booking with { Date = date } };

  private static string Hash(BookingSubmitRequest r) =>
    "paynow:" + Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(r)));

  private static readonly PayNowPayee Payee = new("Tan Wei Ming", "+6591234567");

  private static Task<Result<PayNowPayee?>> Ok(PayNowPayee? p) => Task.FromResult((Result<PayNowPayee?>)p);

  private sealed class Cdc : IBookingCdcRepository
  {
    public int Count;

    public Task<Result<Unit>> Add(string action)
    {
      Interlocked.Increment(ref this.Count);
      return Task.FromResult(new Unit().ToResult());
    }
  }

  private static IBookingNotificationService Notifier()
  {
    var n = Stub<IBookingNotificationService>.Make(out var ns);
    foreach (var m in typeof(IBookingNotificationService).GetMethods())
      ns.Handlers[m.Name] = _ => Task.FromResult(new Unit().ToResult());
    return n;
  }

  private static (SubmitService Submit, PayNowOrderRepository Orders, BookingService Bookings) Wire(MainDbContext db, Cdc cdc)
  {
    var rig = new BookingSubmitTests.Rig
    {
      Policies = new PrioritySettingsRecord
      {
        Policies = [new PriorityPolicyRecord { Name = "p", Allow = true, FeeValue = 2, SlotCap = 3 }],
      },
    };
    var orders = new PayNowOrderRepository(db, TimeProvider.System, NullLogger<PayNowOrderRepository>.Instance);
    var repository = new BookingRepository(db, NullLogger<BookingRepository>.Instance, cdc);
    var users = new UserRepository(db, NullLogger<UserRepository>.Instance);
    var transaction = new TransactionManager(NullLogger<TransactionManager>.Instance);
    var bookings = new BookingService(repository, null!,
      new WalletRepository(db, NullLogger<WalletRepository>.Instance),
      new TransactionRepository(db, NullLogger<TransactionRepository>.Instance), transaction,
      new TransactionGenerator(), null!, null!, cdc, Notifier(), rig.Settings, null!, users,
      NullLogger<BookingService>.Instance, rig.Time, payNowRefunds: orders);
    var submit = new SubmitService(new BookingSubmissionRepository(db), bookings, repository,
      new CardRepository(db, TimeProvider.System, NullLogger<CardRepository>.Instance), users,
      rig.Costs, rig.Timings, rig.Schedules, rig.Settings, transaction, cdc, rig.Time, orders);
    return (submit, orders, bookings);
  }

  [Fact]
  public async Task An_order_creates_unpaid_bookings_outside_the_queue_and_moves_no_wallet_money()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var cdc = new Cdc();
    var (submit, orders, _) = Wire(db, cdc);
    var date = Slot();
    var request = new BookingSubmitRequest([Line(date), Line(date, "PN456", true)], "22");

    var made = (await submit.SubmitPayNow(user, "k1", Hash(request), request, null, 10, () => Ok(Payee), TimeSpan.FromMinutes(10), "SGD")).Get();
    var again = (await submit.SubmitPayNow(user, "k1", Hash(request), request, null, 10, () => Ok(Payee), TimeSpan.FromMinutes(10), "SGD")).Get();

    made.Created.Should().BeTrue();
    again.Should().Be(made with { Created = false }, "the same key and body replays the same order");
    await using var check = NewDb();
    var rows = await check.Bookings.Where(b => b.UserId == user).Include(b => b.Transaction).ToListAsync();
    rows.Should().HaveCount(2).And.OnlyContain(b =>
      b.SubmissionId == made.OrderId && b.PaymentMethod == (byte)PaymentMethod.PayNow
      && b.Status == (byte)BookStatus.AwaitingPayment);
    rows.Select(b => b.Transaction.TransactionType).Should().OnlyContain(t => t == (int)TransactionType.PayNowBookingRequest);
    (await check.Wallets.SingleAsync(w => w.UserId == user)).Usable.Should().Be(25);
    var order = (await orders.Get(made.OrderId)).Get()!;
    order.Amount.Should().Be(22m);
    order.Status.Should().Be(PayNowOrderStatus.AwaitingPayment);
    order.BookingIds.Should().HaveCount(2);
    order.PayeePhone.Should().Be("+6591234567");
    cdc.Count.Should().Be(0, "tin hears of the bookings only once they are paid");
    var repo = new BookingRepository(check, NullLogger<BookingRepository>.Instance, cdc);
    (await repo.Reserve(BookingSubmitTests.Line().Booking.Direction, date, rows[0].Time)).Get().Should().BeNull("an unpaid booking is never bought");
  }

  [Fact]
  public async Task An_unpaid_booking_holds_its_passenger_on_the_train()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var (submit, _, _) = Wire(db, new Cdc());
    var date = Slot();
    var first = new BookingSubmitRequest([Line(date)], "10");
    (await submit.SubmitPayNow(user, "a", Hash(first), first, null, 10, () => Ok(Payee), TimeSpan.FromMinutes(10), "SGD"))
      .IsSuccess().Should().BeTrue();

    var second = new BookingSubmitRequest([Line(date)], "10");
    var r = await submit.SubmitPayNow(user, "b", Hash(second) + "x", second, null, 10, () => Ok(Payee), TimeSpan.FromMinutes(10), "SGD");

    r.FailureOrDefault().Should().BeOfType<BookingSubmitException>()
      .Which.Lines.Single().Problems.Should().Contain("already_booked");
  }

  [Fact]
  public async Task Paying_queues_every_booking_and_a_cancel_after_that_owes_the_full_amount_once()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var (submit, orders, bookings) = Wire(db, new Cdc());
    var date = Slot();
    var request = new BookingSubmitRequest([Line(date), Line(date, "PN456", true)], "22");
    var made = (await submit.SubmitPayNow(user, "k", Hash(request), request, null, 10, () => Ok(Payee), TimeSpan.FromMinutes(10), "SGD")).Get();

    var moved = (await orders.ActivateBookings(made.OrderId)).Get();
    moved.Should().HaveCount(2);
    (await orders.ActivateBookings(made.OrderId)).Get().Should().BeEmpty("a second activation moves nothing");
    db.ChangeTracker.Clear();

    var boosted = await db.Bookings.AsNoTracking().SingleAsync(b => b.SubmissionId == made.OrderId && b.Priority);
    (await bookings.Cancel(user, boosted.Id)).IsSuccess().Should().BeTrue();

    var refund = (await orders.ForBooking(boosted.Id)).Get()!;
    refund.Amount.Should().Be(12m, "ticket 10 + priority 2: everything the order paid for this booking");
    refund.Reason.Should().Be(PayNowRefundReason.Cancelled);
    refund.Status.Should().Be(PayNowRefundStatus.Due);
    refund.PayeePhone.Should().Be("+6591234567");
    refund.RequestId.Should().StartWith("ssp_");
    (await orders.Owe(boosted.Id, null, PayNowRefundReason.Refunded)).Get()!.Id.Should().Be(refund.Id, "one refund per booking");
    (await db.Wallets.AsNoTracking().SingleAsync(w => w.UserId == user)).Usable.Should().Be(25);
  }

  [Fact]
  public async Task Closing_an_order_cancels_only_its_unpaid_bookings()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var (submit, orders, _) = Wire(db, new Cdc());
    var date = Slot();
    var request = new BookingSubmitRequest([Line(date)], "10");
    var made = (await submit.SubmitPayNow(user, "k", Hash(request), request, null, 10, () => Ok(Payee), TimeSpan.FromMinutes(10), "SGD")).Get();

    (await orders.CancelBookings(made.OrderId, DateTime.UtcNow)).Get().Should().Be(1);
    (await orders.SetStatus(made.OrderId, PayNowOrderStatus.Expired, DateTime.UtcNow)).IsSuccess().Should().BeTrue();

    db.ChangeTracker.Clear();
    (await db.Bookings.AsNoTracking().SingleAsync(b => b.SubmissionId == made.OrderId)).Status
      .Should().Be((byte)BookStatus.Cancelled);
    (await orders.Get(made.OrderId)).Get()!.Status.Should().Be(PayNowOrderStatus.Expired);
    (await orders.ListOpen(DateTime.UtcNow, DateTime.UtcNow, 10)).Get().Should().NotContain(o => o.Id == made.OrderId);
  }

  [Fact]
  public async Task A_paid_PayNow_booking_is_offered_to_the_buyer_without_any_saved_card()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var (submit, orders, _) = Wire(db, new Cdc());
    var date = Slot();
    var request = new BookingSubmitRequest([Line(date)], "10");
    var made = (await submit.SubmitPayNow(user, "k", Hash(request), request, null, 10, () => Ok(Payee), TimeSpan.FromMinutes(10), "SGD")).Get();
    (await orders.ActivateBookings(made.OrderId)).Get().Should().HaveCount(1);

    await using var check = NewDb();
    (await check.SavedCards.AnyAsync(c => c.UserId == user)).Should().BeFalse();
    var row = await check.Bookings.AsNoTracking().SingleAsync(b => b.SubmissionId == made.OrderId);
    var repo = new BookingRepository(check, NullLogger<BookingRepository>.Instance, new Cdc());
    (await repo.Reserve(BookingSubmitTests.Line().Booking.Direction, date, row.Time)).Get()!.Id.Should().Be(row.Id);
  }

  [Fact]
  public async Task A_new_order_needs_a_payee_but_a_replay_does_not()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var (submit, _, _) = Wire(db, new Cdc());
    var request = new BookingSubmitRequest([Line(Slot())], "10");

    (await submit.SubmitPayNow(user, "new", Hash(request), request, null, 10, () => Ok(null), TimeSpan.FromMinutes(10), "SGD"))
      .FailureOrDefault().Should().BeOfType<BookingSubmitException>().Which.Code.Should().Be("paynow_profile_required");

    var made = (await submit.SubmitPayNow(user, "k", Hash(request), request, null, 10, () => Ok(Payee), TimeSpan.FromMinutes(10), "SGD")).Get();
    // the profile was deleted since, or cannot even be read: the same key + body still answers the same order
    var again = (await submit.SubmitPayNow(user, "k", Hash(request), request, null, 10, () => Ok(null), TimeSpan.FromMinutes(10), "SGD")).Get();
    again.OrderId.Should().Be(made.OrderId);
    var unreadable = await submit.SubmitPayNow(user, "k", Hash(request), request, null, 10,
      () => Task.FromResult((Result<PayNowPayee?>)new InvalidOperationException("profile store down")), TimeSpan.FromMinutes(10), "SGD");
    unreadable.Get().OrderId.Should().Be(made.OrderId);
  }

  [Fact]
  public async Task A_part_refund_is_whole_cents_and_never_more_than_what_the_booking_paid()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var (submit, orders, _) = Wire(db, new Cdc());
    var request = new BookingSubmitRequest([Line(Slot())], "10");
    var made = (await submit.SubmitPayNow(user, "k", Hash(request), request, null, 10, () => Ok(Payee), TimeSpan.FromMinutes(10), "SGD")).Get();
    var id = (await db.Bookings.AsNoTracking().SingleAsync(b => b.SubmissionId == made.OrderId)).Id;

    (await orders.Owe(id, 7.4567m, PayNowRefundReason.Terminated)).Get()!.Amount.Should().Be(7.45m);

    var other = new BookingSubmitRequest([Line(Slot())], "10");
    var second = (await submit.SubmitPayNow(user, "k2", Hash(other), other, null, 10, () => Ok(Payee), TimeSpan.FromMinutes(10), "SGD")).Get();
    var id2 = (await db.Bookings.AsNoTracking().SingleAsync(b => b.SubmissionId == second.OrderId)).Id;
    (await orders.Owe(id2, 99m, PayNowRefundReason.Terminated)).Get()!.Amount.Should().Be(10m, "capped at what it paid");
  }

  [Fact]
  public async Task Booking_stats_count_a_PayNow_booking_only_once_its_order_is_paid()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var (submit, orders, _) = Wire(db, new Cdc());
    var date = Slot();
    var open = new BookingSubmitRequest([Line(date)], "10");
    (await submit.SubmitPayNow(user, "open", Hash(open), open, null, 10, () => Ok(Payee), TimeSpan.FromMinutes(10), "SGD")).IsSuccess().Should().BeTrue();
    var expired = new BookingSubmitRequest([Line(date, "PN456")], "10");
    var x = (await submit.SubmitPayNow(user, "exp", Hash(expired), expired, null, 10, () => Ok(Payee), TimeSpan.FromMinutes(10), "SGD")).Get();
    await orders.CancelBookings(x.OrderId, DateTime.UtcNow);
    await orders.SetStatus(x.OrderId, PayNowOrderStatus.Expired, DateTime.UtcNow);
    var paid = new BookingSubmitRequest([Line(date, "PN789")], "10");
    var p = (await submit.SubmitPayNow(user, "paid", Hash(paid), paid, null, 10, () => Ok(Payee), TimeSpan.FromMinutes(10), "SGD")).Get();
    await orders.SetStatus(p.OrderId, PayNowOrderStatus.Paid, DateTime.UtcNow, 10m);
    await orders.ActivateBookings(p.OrderId);

    await using var check = NewDb();
    await check.Database.ExecuteSqlRawAsync($"REFRESH MATERIALIZED VIEW {BookingStatsView.Name}");
    var total = await check.Database
      .SqlQuery<int>($"SELECT CAST(COALESCE(SUM(\"Total\"), 0) AS int) AS \"Value\" FROM booking_stats WHERE \"Date\" = {date}")
      .SingleAsync();
    total.Should().Be(1, "only the paid order is demand");
  }

  [Fact]
  public async Task Erasure_waits_while_a_bought_PayNow_ticket_can_still_be_cancelled()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var (submit, orders, _) = Wire(db, new Cdc());
    var request = new BookingSubmitRequest([Line(Slot())], "10");
    var made = (await submit.SubmitPayNow(user, "k", Hash(request), request, null, 10, () => Ok(Payee), TimeSpan.FromMinutes(10), "SGD")).Get();
    await orders.SetStatus(made.OrderId, PayNowOrderStatus.Paid, DateTime.UtcNow, 10m);
    await db.Bookings.Where(b => b.SubmissionId == made.OrderId)
      .ExecuteUpdateAsync(u => u.SetProperty(b => b.Status, (byte)BookStatus.Completed));

    var guard = new CardWipeGuard(db, TimeProvider.System, NullLogger<CardWipeGuard>.Instance);
    (await guard.EnsureSettled(user)).IsFailure().Should().BeTrue("the train has not left: a termination would owe a refund");

    await db.Bookings.Where(b => b.SubmissionId == made.OrderId)
      .ExecuteUpdateAsync(u => u.SetProperty(b => b.Date, new DateOnly(2000, 1, 1)));
    (await guard.EnsureSettled(user)).IsSuccess().Should().BeTrue();
  }

  [Fact]
  public async Task Each_booking_keeps_its_whole_cent_share_and_a_full_refund_is_exactly_that_share()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var (submit, orders, bookings) = Wire(db, new Cdc());
    var date = Slot();
    var request = new BookingSubmitRequest([Line(date), Line(date, "PN456", true)], "22");
    var made = (await submit.SubmitPayNow(user, "k", Hash(request), request, null, 10, () => Ok(Payee), TimeSpan.FromMinutes(10), "SGD")).Get();
    db.ChangeTracker.Clear();
    var rows = await db.Bookings.AsNoTracking().Where(b => b.SubmissionId == made.OrderId).ToListAsync();
    rows.Select(b => b.PayNowShare).Should().BeEquivalentTo(new decimal?[] { 10m, 12m });

    // a fractional share (as a fractional price would give): the full refund is that share, to the cent
    var boosted = rows.Single(b => b.Priority);
    await db.Bookings.Where(b => b.Id == boosted.Id).ExecuteUpdateAsync(u => u.SetProperty(b => b.PayNowShare, 12.35m));
    await orders.ActivateBookings(made.OrderId);
    db.ChangeTracker.Clear();
    (await bookings.Cancel(user, boosted.Id)).IsSuccess().Should().BeTrue();
    (await orders.ForBooking(boosted.Id)).Get()!.Amount.Should().Be(12.35m);
  }

  [Fact]
  public async Task A_PayNow_boost_is_priority_revenue_in_the_range_AND_its_month()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var (submit, orders, _) = Wire(db, new Cdc());
    var date = Slot();
    var request = new BookingSubmitRequest([Line(date, "PN456", true)], "12");
    var made = (await submit.SubmitPayNow(user, "k", Hash(request), request, null, 10, () => Ok(Payee), TimeSpan.FromMinutes(10), "SGD")).Get();
    // completed in a month nothing else in the shared test database ends in
    var month = new DateOnly(2150, 1, 1).AddMonths(Random.Shared.Next(0, 600));
    var completedAt = new DateTime(month.Year, month.Month, 10, 4, 0, 0, DateTimeKind.Utc);
    await db.Bookings.Where(b => b.SubmissionId == made.OrderId).ExecuteUpdateAsync(u => u
      .SetProperty(b => b.Status, (byte)BookStatus.Completed)
      .SetProperty(b => b.CompletedAt, completedAt));

    var repo = new BookingAnalysisRepository(NewDb(), NullLogger<BookingAnalysisRepository>.Instance);
    var a = (await repo.Analyze(new BookingAnalysisQuery { After = month, Before = month.AddMonths(1).AddDays(-1) })).Get();

    a.Summary.InternalFees.Priority.Should().Be(2m);
    a.Monthly.Should().ContainSingle().Which.InternalFees.Should().Be(2m);
  }

  [Fact]
  public async Task Refund_rows_move_only_from_the_state_and_version_the_caller_saw()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var (submit, orders, bookings) = Wire(db, new Cdc());
    var request = new BookingSubmitRequest([Line(Slot())], "10");
    var made = (await submit.SubmitPayNow(user, "k", Hash(request), request, null, 10, () => Ok(Payee), TimeSpan.FromMinutes(10), "SGD")).Get();
    await orders.ActivateBookings(made.OrderId);
    db.ChangeTracker.Clear();
    var id = (await db.Bookings.AsNoTracking().SingleAsync(b => b.SubmissionId == made.OrderId)).Id;
    (await bookings.Cancel(user, id)).IsSuccess().Should().BeTrue();

    var repo = new PayNowRefundRepository(NewDb(), TimeProvider.System, NullLogger<PayNowRefundRepository>.Instance);
    var r = (await orders.ForBooking(id)).Get()!;
    r.PayableAt.Should().NotBeNull("a cancelled booking's refund is payable at once");
    var now = DateTime.UtcNow;
    var cutoff = now.AddDays(-6);
    (await repo.ListSendable(now.AddSeconds(1), cutoff, 50)).Get().Should().Contain(x => x.Id == r.Id);

    // an admin retargets the payee before the first create: a worker holding the old version can no longer claim
    (await repo.Move(r.Id, PayNowRefundStatus.Due, r.Version, PayNowRefundStatus.Due, payee: new PayNowPayee("New Name", "+6588887777")))
      .Get().Should().BeTrue();
    (await repo.Claim(r.Id, r.Version, now, now.AddMinutes(5), now, cutoff)).Get().Should().BeFalse("stale snapshot");
    var v = (await repo.Get(r.Id)).Get()!;
    v.PayeePhone.Should().Be("+6588887777");
    (await repo.Claim(r.Id, v.Version, now, now.AddMinutes(5), now, cutoff)).Get().Should().BeTrue();
    (await repo.Claim(r.Id, v.Version, now, now.AddMinutes(5), now, cutoff)).Get().Should().BeFalse("one sender only");
    var claimed = (await repo.Get(r.Id)).Get()!;
    claimed.Status.Should().Be(PayNowRefundStatus.Sending);
    claimed.Attempts.Should().Be(1);
    claimed.SendingSince.Should().NotBeNull();
    claimed.SendingUntil.Should().NotBeNull();
    claimed.Version.Should().Be(v.Version + 1);
    (await repo.Move(r.Id, PayNowRefundStatus.Due, v.Version, PayNowRefundStatus.ManualPending)).Get().Should()
      .BeFalse("an admin cannot reserve a refund mid-create");
    (await repo.Move(r.Id, PayNowRefundStatus.Sending, claimed.Version, PayNowRefundStatus.InFlight, transferId: "tr_1")).Get().Should().BeTrue();
    (await repo.Move(r.Id, PayNowRefundStatus.Sending, claimed.Version, PayNowRefundStatus.InFlight)).Get().Should().BeFalse("already moved");
    var inFlight = (await repo.Get(r.Id)).Get()!;
    (await repo.Move(r.Id, PayNowRefundStatus.InFlight, inFlight.Version, PayNowRefundStatus.Due, failure: "payout_failed",
      nextGeneration: true)).Get().Should().BeTrue();
    var next = (await repo.Get(r.Id)).Get()!;
    next.Generation.Should().Be(1);
    next.Attempts.Should().Be(0);
    next.SendingSince.Should().BeNull();
    next.TransferId.Should().BeNull();
    next.RequestId.Should().Be($"ssp_{r.Id:N}_1");
    (await repo.Move(r.Id, PayNowRefundStatus.Due, inFlight.Version, PayNowRefundStatus.ManuallyPaid)).Get().Should()
      .BeFalse("a stale version never moves it");

    // an attempted Due row past the de-dup window is neither listed nor claimable
    (await repo.Claim(r.Id, next.Version, now, now.AddMinutes(5), now, cutoff)).Get().Should().BeTrue();
    var sent = (await repo.Get(r.Id)).Get()!;
    (await repo.Move(r.Id, PayNowRefundStatus.Sending, sent.Version, PayNowRefundStatus.Due)).Get().Should().BeTrue();
    var later = now.AddDays(7);
    (await repo.ListSendable(later, later.AddDays(-6), 50)).Get().Should().NotContain(x => x.Id == r.Id);
    var due = (await repo.Get(r.Id)).Get()!;
    (await repo.Claim(r.Id, due.Version, later, later.AddMinutes(5), later, later.AddDays(-6))).Get().Should().BeFalse();
    (await repo.ListAttempted(later, later.AddDays(-25), 50)).Get().Should().Contain(x => x.Id == r.Id, "it is still monitored");

    // evidence: recorded once per generation, whatever the version, never against another generation
    (await repo.RecordTransfer(r.Id, 0, "tr_gen0")).Get().Should().BeFalse("the row is on generation 1");
    (await repo.RecordTransfer(r.Id, 1, "tr_gen1")).Get().Should().BeTrue();
    (await repo.RecordTransfer(r.Id, 1, "tr_other")).Get().Should().BeFalse("never overwritten");
    var recorded = (await repo.Get(r.Id)).Get()!;
    recorded.TransferId.Should().Be("tr_gen1");
    recorded.Version.Should().Be(due.Version + 1);
    recorded.Status.Should().Be(PayNowRefundStatus.Due);

    // the email claim only works for a paid refund
    (await repo.ClaimEmail(r.Id, recorded.Version, now, now.AddMinutes(5))).Get().Should().BeFalse();
  }

  [Fact]
  public async Task A_terminated_PayNow_refund_becomes_payable_only_when_KTMB_confirms()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var (submit, orders, _) = Wire(db, new Cdc());
    var request = new BookingSubmitRequest([Line(Slot())], "10");
    var made = (await submit.SubmitPayNow(user, "k", Hash(request), request, null, 10, () => Ok(Payee), TimeSpan.FromMinutes(10), "SGD")).Get();
    var id = (await db.Bookings.AsNoTracking().SingleAsync(b => b.SubmissionId == made.OrderId)).Id;
    (await orders.Owe(id, 7m, PayNowRefundReason.Terminated)).Get()!.PayableAt.Should().BeNull();

    var repo = new PayNowRefundRepository(NewDb(), TimeProvider.System, NullLogger<PayNowRefundRepository>.Instance);
    var cutoff = DateTime.UtcNow.AddDays(-6);
    (await repo.ListSendable(DateTime.UtcNow.AddMinutes(1), cutoff, 50)).Get().Should().NotContain(x => x.BookingId == id);
    (await repo.MakePayable(id, DateTime.UtcNow)).Get()!.PayableAt.Should().NotBeNull();
    (await repo.ListSendable(DateTime.UtcNow.AddMinutes(1), cutoff, 50)).Get().Should().Contain(x => x.BookingId == id);
  }

  [Fact]
  public async Task Refunds_written_without_payability_by_an_older_pod_heal_themselves()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var (submit, orders, _) = Wire(db, new Cdc());
    var request = new BookingSubmitRequest([Line(Slot()), Line(Slot()), Line(Slot())], "30");
    var made = (await submit.SubmitPayNow(user, "k", Hash(request), request, null, 10, () => Ok(Payee), TimeSpan.FromMinutes(10), "SGD")).Get();
    var ids = await db.Bookings.AsNoTracking().Where(b => b.SubmissionId == made.OrderId).Select(b => b.Id).ToListAsync();
    (await orders.Owe(ids[0], null, PayNowRefundReason.Cancelled)).IsSuccess().Should().BeTrue();
    (await orders.Owe(ids[1], null, PayNowRefundReason.Terminated)).IsSuccess().Should().BeTrue();
    (await orders.Owe(ids[2], null, PayNowRefundReason.Terminated)).IsSuccess().Should().BeTrue();
    // what an older pod writes: no PayableAt; one KTMB cancellation is confirmed without setting it
    await db.PayNowRefunds.Where(r => ids.Contains(r.BookingId))
      .ExecuteUpdateAsync(u => u.SetProperty(r => r.PayableAt, (DateTime?)null));
    var confirmedAt = DateTime.UtcNow.AddMinutes(-3);
    db.BookingCancellations.Add(new App.Modules.Bookings.Data.BookingCancellationData
    {
      Id = ids[1], ConfirmedAt = confirmedAt, CreatedAt = confirmedAt,
    });
    await db.SaveChangesAsync();

    var repo = new PayNowRefundRepository(NewDb(), TimeProvider.System, NullLogger<PayNowRefundRepository>.Instance);
    (await repo.HealPayable(DateTime.UtcNow)).Get().Should().Be(2);
    var rows = await NewDb().PayNowRefunds.AsNoTracking().Where(r => ids.Contains(r.BookingId)).ToDictionaryAsync(r => r.BookingId);
    rows[ids[0]].PayableAt.Should().NotBeNull();
    rows[ids[1]].PayableAt.Should().BeCloseTo(confirmedAt, TimeSpan.FromMilliseconds(1));
    rows[ids[2]].PayableAt.Should().BeNull("KTMB has not confirmed it");
    (await repo.HealPayable(DateTime.UtcNow)).Get().Should().Be(0);
  }
}
