using App.Modules.Bookings.Data;
using App.Modules.Timings.Data;
using App.Modules.Transactions.Data;
using App.Modules.Users.Data;
using App.Modules.Wallets.Data;
using App.StartUp.Database;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Booking;
using Domain.Timings;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UnitTest.Cards;

namespace UnitTest.Bookings;

// Multi-slot plan §4.2 / §9 reads against a REAL Postgres (opt-in with ZINC_TEST_PG, like the card tests):
// reserve (slotAware or not), the merged demand counts with per-option cutoffs and Pickable, the queue slots,
// the refund deadline and the admin filters.
[Collection("MultiSlotSafety")]
public class BookingMultiSlotReadsPostgresTests
{
  private static readonly string? Conn = Environment.GetEnvironmentVariable("ZINC_TEST_PG");

  private static readonly TimeOnly T0830 = new(8, 30);
  private static readonly TimeOnly T0900 = new(9, 0);
  private static readonly TimeOnly T0930 = new(9, 30);

  private sealed class Monitor(Dictionary<string, DatabaseOption> v) : IOptionsMonitor<Dictionary<string, DatabaseOption>>
  {
    public Dictionary<string, DatabaseOption> CurrentValue => v;

    public Dictionary<string, DatabaseOption> Get(string? name) => v;

    public IDisposable? OnChange(Action<Dictionary<string, DatabaseOption>, string?> listener) => null;
  }

  private sealed class NoCdc : IBookingCdcRepository
  {
    public Task<Result<Unit>> Add(string action) => Task.FromResult(new Unit().ToResult());
  }

  private static MainDbContext NewDb()
  {
    var p = Conn!
      .Split(';', StringSplitOptions.RemoveEmptyEntries)
      .Select(x => x.Split('=', 2))
      .ToDictionary(x => x[0].Trim(), x => x[1].Trim(), StringComparer.OrdinalIgnoreCase);
    return new MainDbContext(
      new Monitor(
        new Dictionary<string, DatabaseOption>
        {
          [MainDbContext.Key] = new()
          {
            Host = p["Host"],
            Port = int.Parse(p["Port"]),
            Database = p["Database"],
            User = p["Username"],
            Password = p.GetValueOrDefault("Password") ?? "",
          },
        }
      ),
      NullLoggerFactory.Instance
    );
  }

  private static BookingRepository Repo(MainDbContext db) =>
    new(db, NullLogger<BookingRepository>.Instance, new NoCdc());

  private static readonly Random Rng = new();

  // every test owns a date, so slots never collide across tests or runs
  private static async Task<DateOnly> UniqueDate(MainDbContext db, int days = 1)
  {
    // A reused local test database can contain dates from earlier runs.
    // Reserve an empty date so queue totals never depend on those fixtures.
    while (true)
    {
      var date = new DateOnly(2100, 1, 1).AddDays(Rng.Next(0, 2_500_000));
      var end = date.AddDays(days);
      if (!await db.Bookings.AsNoTracking().AnyAsync(b => b.Date >= date && b.Date < end))
        return date;
    }
  }

  private sealed record Fixture(string UserId, Guid WalletId);

  private static async Task<Fixture> NewUser(MainDbContext db)
  {
    await PgMigrate.Once(db);
    var id = "u_" + Guid.NewGuid().ToString("N");
    db.Users.Add(new UserData { Id = id, Username = id });
    var w = new WalletData { Id = Guid.NewGuid(), UserId = id };
    db.Wallets.Add(w);
    await db.SaveChangesAsync();
    return new Fixture(id, w.Id);
  }

  private static async Task<Guid> NewParty(MainDbContext db, Fixture f, TimeOnly? pin)
  {
    var party = new BookingPartyData
    {
      Id = Guid.NewGuid(),
      UserId = f.UserId,
      PinnedTime = pin,
      CreatedAt = DateTime.UtcNow,
    };
    db.BookingParties.Add(party);
    await db.SaveChangesAsync();
    return party.Id;
  }

  private static async Task<Guid> NewBooking(
    MainDbContext db,
    Fixture f,
    DateOnly date,
    TimeOnly time,
    TimeOnly[]? options = null,
    Guid? partyId = null,
    bool priority = false,
    DateTime? createdAt = null,
    BookStatus status = BookStatus.Pending,
    PaymentMethod method = PaymentMethod.Wallet,
    TrainDirection direction = TrainDirection.WToJ
  )
  {
    var tx = new TransactionData
    {
      Id = Guid.NewGuid(),
      CreatedAt = DateTime.UtcNow,
      Name = "t",
      Description = "t",
      TransactionType = (short)(method == PaymentMethod.Card ? 16 : 0),
      Amount = 10m,
      From = "a",
      To = "b",
      WalletId = f.WalletId,
    };
    db.Transactions.Add(tx);
    var b = new BookingData
    {
      Id = Guid.NewGuid(),
      CreatedAt = createdAt ?? DateTime.UtcNow,
      Status = (byte)status,
      PaymentMethod = (byte)method,
      Priority = priority,
      PrioritizedAt = priority ? createdAt ?? DateTime.UtcNow : null,
      Date = date,
      Time = time,
      Direction = direction.ToData(),
      SlotOptions = options,
      LastSlotTime = options?.Max(),
      PartyId = partyId,
      Passenger = new BookingPassengerData
      {
        FullName = "Pax",
        Gender = 0,
        PassportExpiry = new DateOnly(2050, 1, 1),
        PassportNumber = "P" + Guid.NewGuid().ToString("N")[..8],
      },
      UserId = f.UserId,
      TransactionId = tx.Id,
    };
    db.Bookings.Add(b);
    await db.SaveChangesAsync();
    return b.Id;
  }

  private static async Task<Guid?> Reserve(
    DateOnly date,
    TimeOnly time,
    bool slotAware,
    DateTime? after = null,
    params Guid[] exclude
  )
  {
    await using var db = NewDb();
    var r = await Repo(db).Reserve(TrainDirection.WToJ, date, time, exclude, slotAware, after);
    return r.SuccessOrDefault()?.Id;
  }

  private static async Task<BookingCount[]> Counts(DateOnly date, DateTime? after, TrainDirection? dir = TrainDirection.WToJ)
  {
    await using var db = NewDb();
    var r = await Repo(db).Count(date, new TimeOnly(0, 0), date, dir, after);
    return r.SuccessOrDefault()!.ToArray();
  }

  private static (int Needed, int Priority, int Normal) Of(BookingCount c) => (c.TicketsNeeded, c.Priority, c.Normal);

  // ---- reserve ----

  [Fact]
  public async Task AnUnpaidPayNowBookingHasNoFeatureFieldsDemandOrReserveUntilPaid()
  {
    if (Conn == null) return;
    await using var db = NewDb();
    var user = await NewUser(db);
    var date = await UniqueDate(db);
    var id = await NewBooking(db, user, date, T0830, status: BookStatus.AwaitingPayment, method: PaymentMethod.PayNow);
    var row = await db.Bookings.SingleAsync(x => x.Id == id);
    row.SlotOptions.Should().BeNull();
    row.PartyId.Should().BeNull();
    row.ToPrincipal().AcceptedTimes.Should().BeNull();
    (await Counts(date, null)).Should().BeEmpty();
    (await Reserve(date, T0830, false)).Should().BeNull();
    (await Reserve(date, T0830, true)).Should().BeNull();
    var queue = (await Repo(db).QueuePosition(user.UserId, id)).Get()!;
    queue.Status.Should().Be(BookStatus.AwaitingPayment);
    queue.Position.Should().BeNull();
    queue.Slots.Should().BeNull();
    await db.Bookings.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, (byte)BookStatus.Pending));
    (await Counts(date, null)).Should().ContainSingle().Which.TicketsNeeded.Should().Be(1);
    (await Reserve(date, T0830, true)).Should().Be(id);
  }

  [Fact]
  public async Task Reserve_without_slot_aware_never_offers_a_multi_slot_or_party_booking()
  {
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var date = await UniqueDate(db);
    var multi = await NewBooking(db, f, date, T0830, [T0830, T0900], createdAt: DateTime.UtcNow.AddHours(-3));
    var party = await NewParty(db, f, null);
    await NewBooking(db, f, date, T0830, partyId: party, createdAt: DateTime.UtcNow.AddHours(-2));

    (await Reserve(date, T0830, false)).Should().BeNull("an old buyer must never see a feature row");

    var ordinary = await NewBooking(db, f, date, T0830, createdAt: DateTime.UtcNow);
    (await Reserve(date, T0830, false)).Should().Be(ordinary, "the ordinary booking is still offered, ahead-queued feature rows or not");
    (await Reserve(date, T0900, false)).Should().BeNull();
    multi.Should().NotBeEmpty();
  }

  [Fact]
  public async Task Reserve_slot_aware_matches_every_option_and_only_the_options()
  {
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var date = await UniqueDate(db);
    var multi = await NewBooking(db, f, date, T0830, [T0830, T0900]);

    (await Reserve(date, T0830, true)).Should().Be(multi);
    (await Reserve(date, T0900, true)).Should().Be(multi);
    (await Reserve(date, T0930, true)).Should().BeNull("09:30 is not one of its times");
    (await Reserve(date, T0830, true, null, multi)).Should().BeNull("an excluded booking is skipped");
  }

  [Fact]
  public async Task Reserve_slot_aware_orders_exactly_like_the_old_query_across_ordinary_and_multi_slot_rows()
  {
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var date = await UniqueDate(db);
    var t = DateTime.UtcNow.AddHours(-10);
    var oldOrdinary = await NewBooking(db, f, date, T0900, createdAt: t);
    var youngerMulti = await NewBooking(db, f, date, T0830, [T0830, T0900], createdAt: t.AddHours(1));
    var boostedMulti = await NewBooking(db, f, date, T0830, [T0830, T0900], priority: true, createdAt: t.AddHours(2));

    (await Reserve(date, T0900, true)).Should().Be(boostedMulti, "priority first, whatever the row kind");
    (await Reserve(date, T0900, true, null, boostedMulti)).Should().Be(oldOrdinary, "then oldest first");
    (await Reserve(date, T0900, true, null, boostedMulti, oldOrdinary)).Should().Be(youngerMulti);
    // a multi-slot booking queues in each time by its own age
    (await Reserve(date, T0830, true)).Should().Be(boostedMulti);
    (await Reserve(date, T0830, true, null, boostedMulti)).Should().Be(youngerMulti);
  }

  [Fact]
  public async Task Reserve_a_pinned_party_member_matches_only_the_pin()
  {
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var date = await UniqueDate(db);
    var party = await NewParty(db, f, T0900);
    // a member with its own options and a party-only member (no options): both reduce to the pin
    var withOptions = await NewBooking(db, f, date, T0830, [T0830, T0900, T0930], party, createdAt: DateTime.UtcNow.AddHours(-2));
    var partyOnly = await NewBooking(db, f, date, T0830, partyId: party, createdAt: DateTime.UtcNow.AddHours(-1));

    (await Reserve(date, T0830, true)).Should().BeNull("the pin hides 08:30 even for the booking's own time");
    (await Reserve(date, T0930, true)).Should().BeNull();
    (await Reserve(date, T0900, true)).Should().Be(withOptions);
    (await Reserve(date, T0900, true, null, withOptions)).Should().Be(partyOnly);

    await using var read = NewDb();
    var found = (await Repo(read).Reserve(TrainDirection.WToJ, date, T0900, [], true, null)).SuccessOrDefault()!;
    found.PartyPinnedTime.Should().Be(T0900);
    found.AcceptedTimes.Should().Equal(T0900);
  }

  [Fact]
  public async Task Reserve_applies_the_closing_cutoff_to_feature_rows_only()
  {
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var date = await UniqueDate(db);
    var multi = await NewBooking(db, f, date, T0830, [T0830, T0900], createdAt: DateTime.UtcNow.AddHours(-2));
    var ordinary = await NewBooking(db, f, date, T0900, createdAt: DateTime.UtcNow);

    var open = date.ToDateTime(new TimeOnly(8, 59));
    var closed = date.ToDateTime(new TimeOnly(9, 0));
    (await Reserve(date, T0900, true, open)).Should().Be(multi, "09:00 is strictly after the cutoff");
    (await Reserve(date, T0900, true, closed)).Should().Be(ordinary, "past its cutoff the feature row is hidden, the ordinary one never");
    (await Reserve(date, T0830, true, closed)).Should().BeNull();
  }

  [Fact]
  public async Task Reserve_skips_a_card_feature_booking_that_is_not_pickable()
  {
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var date = await UniqueDate(db);
    // a card booking whose user has no active card is paused: skipped, like an ordinary one
    await NewBooking(db, f, date, T0830, [T0830, T0900], method: PaymentMethod.Card);

    (await Reserve(date, T0900, true)).Should().BeNull();
  }

  // ---- counts ----

  [Fact]
  public async Task Counts_of_ordinary_rows_are_unchanged()
  {
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var date = await UniqueDate(db);
    await NewBooking(db, f, date, T0830);
    await NewBooking(db, f, date, T0830, priority: true);
    await NewBooking(db, f, date, T0900);
    await NewBooking(db, f, date, T0900, status: BookStatus.Buying);
    await NewBooking(db, f, date, T0900, direction: TrainDirection.JToW);

    var rows = await Counts(date, null);
    rows.OrderBy(x => x.Time).Select(x => (x.Time, Of(x))).Should().Equal((T0830, (2, 1, 1)), (T0900, (1, 0, 1)));
    // the same answer with the cutoff supplied: ordinary rows do not look at it
    (await Counts(date, date.ToDateTime(new TimeOnly(23, 0)))).Select(x => (x.Time, Of(x))).Should().BeEquivalentTo(rows.Select(x => (x.Time, Of(x))));
  }

  [Fact]
  public async Task A_multi_slot_booking_counts_once_per_option_and_merges_with_ordinary_rows_into_one_row()
  {
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var date = await UniqueDate(db);
    await NewBooking(db, f, date, T0830); // ordinary 08:30
    await NewBooking(db, f, date, T0830, [T0830, T0900, T0930]); // 08:30 + 09:00 + 09:30
    await NewBooking(db, f, date, T0900, [T0900, T0930], priority: true);

    var rows = await Counts(date, date.ToDateTime(new TimeOnly(0, 0)));

    rows.Select(x => (x.Time)).Should().OnlyHaveUniqueItems("tin overwrites a repeated (direction, date, time) key");
    rows.Should().HaveCount(3);
    Of(rows.Single(x => x.Time == T0830)).Should().Be((2, 0, 2));
    Of(rows.Single(x => x.Time == T0900)).Should().Be((2, 1, 1));
    Of(rows.Single(x => x.Time == T0930)).Should().Be((2, 1, 1));
    rows.Select(x => x.Time).Should().BeInAscendingOrder();
  }

  [Fact]
  public async Task An_option_past_its_own_cutoff_stops_counting_but_the_others_stay()
  {
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var date = await UniqueDate(db);
    await NewBooking(db, f, date, T0830, [T0830, T0900, T0930]);

    var rows = await Counts(date, date.ToDateTime(new TimeOnly(8, 45)));

    rows.Select(x => x.Time).Should().BeEquivalentTo(new[] { T0900, T0930 });
    // strictly after: an option exactly on the cutoff is closed
    (await Counts(date, date.ToDateTime(new TimeOnly(9, 0)))).Select(x => x.Time).Should().BeEquivalentTo(new[] { T0930 });
    (await Counts(date, date.ToDateTime(new TimeOnly(9, 30)))).Should().BeEmpty();
  }

  [Fact]
  public async Task A_pinned_party_counts_only_at_its_pin()
  {
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var date = await UniqueDate(db);
    var party = await NewParty(db, f, T0900);
    await NewBooking(db, f, date, T0830, [T0830, T0900, T0930], party);
    await NewBooking(db, f, date, T0830, partyId: party);
    var free = await NewParty(db, f, null);
    await NewBooking(db, f, date, T0830, [T0830, T0930], free);

    var rows = await Counts(date, date.ToDateTime(new TimeOnly(0, 0)));

    Of(rows.Single(x => x.Time == T0900)).Should().Be((2, 0, 2));
    Of(rows.Single(x => x.Time == T0830)).Should().Be((1, 0, 1), "only the unpinned party member still watches 08:30");
    Of(rows.Single(x => x.Time == T0930)).Should().Be((1, 0, 1));
  }

  [Fact]
  public async Task Pickable_applies_to_the_multi_slot_count_too()
  {
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var date = await UniqueDate(db);
    await NewBooking(db, f, date, T0830, [T0830, T0900], method: PaymentMethod.Card); // no active card: paused
    await NewBooking(db, f, date, T0830, [T0830, T0900]);

    var rows = await Counts(date, date.ToDateTime(new TimeOnly(0, 0)));

    rows.Should().HaveCount(2);
    rows.Should().OnlyContain(x => x.TicketsNeeded == 1);
  }

  [Fact]
  public async Task Only_pending_feature_rows_count_and_the_filters_apply()
  {
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var date = await UniqueDate(db, days: 2);
    await NewBooking(db, f, date, T0830, [T0830, T0900], status: BookStatus.Buying);
    await NewBooking(db, f, date, T0830, [T0830, T0900], direction: TrainDirection.JToW);

    (await Counts(date, date.ToDateTime(new TimeOnly(0, 0)))).Should().BeEmpty("Buying rows and the other direction do not count");
    (await Counts(date, date.ToDateTime(new TimeOnly(0, 0)), TrainDirection.JToW)).Should().HaveCount(2);
    (await Counts(date.AddDays(1), date.ToDateTime(new TimeOnly(0, 0)), TrainDirection.JToW)).Should().BeEmpty();
  }

  // ---- queue position ----

  [Fact]
  public async Task Queue_position_lists_a_place_in_every_accepted_time()
  {
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var date = await UniqueDate(db);
    var t = DateTime.UtcNow.AddHours(-10);
    await NewBooking(db, f, date, T0830, createdAt: t); // ahead at 08:30
    await NewBooking(db, f, date, T0900, createdAt: t.AddMinutes(1)); // ahead at 09:00
    await NewBooking(db, f, date, T0900, createdAt: t.AddMinutes(2)); // ahead at 09:00
    var multi = await NewBooking(db, f, date, T0830, [T0830, T0900], createdAt: t.AddMinutes(3));
    await NewBooking(db, f, date, T0900, createdAt: t.AddMinutes(4)); // behind

    var q = (await Repo(db).QueuePosition(null, multi)).SuccessOrDefault()!;

    q.Slots.Should().NotBeNull();
    q.Slots!.Select(s => (s.Time, s.Position, s.Total)).Should().Equal((T0830, 2, 2), (T0900, 3, 4));
    q.Position.Should().Be(2, "the top-level figure follows the first accepted time");
    q.Total.Should().Be(2);
  }

  [Fact]
  public async Task Queue_position_of_an_ordinary_booking_has_no_slots_and_is_unchanged()
  {
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var date = await UniqueDate(db);
    var t = DateTime.UtcNow.AddHours(-10);
    await NewBooking(db, f, date, T0830, createdAt: t);
    await NewBooking(db, f, date, T0830, priority: true, createdAt: t.AddMinutes(5));
    var mine = await NewBooking(db, f, date, T0830, createdAt: t.AddMinutes(1));
    await NewBooking(db, f, date, T0900, createdAt: t); // another slot: not counted

    var q = (await Repo(db).QueuePosition(null, mine)).SuccessOrDefault()!;

    q.Slots.Should().BeNull();
    (q.Position, q.Total, q.PriorityTotal, q.NormalTotal).Should().Be((3, 3, 1, 2));
  }

  [Fact]
  public async Task Queue_position_counts_a_multi_slot_booking_ahead_of_an_ordinary_one_at_each_of_its_times()
  {
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var date = await UniqueDate(db);
    var t = DateTime.UtcNow.AddHours(-10);
    await NewBooking(db, f, date, T0830, [T0830, T0900], createdAt: t); // also competes for 09:00
    var mine = await NewBooking(db, f, date, T0900, createdAt: t.AddMinutes(1));

    var q = (await Repo(db).QueuePosition(null, mine)).SuccessOrDefault()!;

    q.Position.Should().Be(2);
    q.Total.Should().Be(2);
  }

  [Fact]
  public async Task Queue_position_of_a_pinned_member_reports_the_pin_only()
  {
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var date = await UniqueDate(db);
    var party = await NewParty(db, f, T0900);
    var mine = await NewBooking(db, f, date, T0830, [T0830, T0900, T0930], party);

    var q = (await Repo(db).QueuePosition(null, mine)).SuccessOrDefault()!;

    q.Slots!.Select(s => s.Time).Should().Equal(T0900);
  }

  // ---- refunds ----

  [Fact]
  public async Task Refund_list_uses_the_latest_requested_time_not_the_first_or_the_pin()
  {
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var date = await UniqueDate(db);
    var party = await NewParty(db, f, T0830);
    var multi = await NewBooking(db, f, date, T0830, [T0830, T0900, T0930]);
    var pinned = await NewBooking(db, f, date, T0830, [T0830, T0900, T0930], party); // pinned to 08:30, deadline stays 09:30
    var ordinary = await NewBooking(db, f, date, T0830);

    async Task<Guid[]> At(TimeOnly t)
    {
      await using var r = NewDb();
      // earlier dates of other tests are listed too: look at this test's own day
      return (await Repo(r).RefundList(date, t)).SuccessOrDefault()!.Where(x => x.Record.Date == date).Select(x => x.Id).ToArray();
    }

    (await At(new TimeOnly(8, 29))).Should().BeEmpty();
    (await At(T0830)).Should().BeEquivalentTo(new[] { ordinary }, "only the single-time booking has reached its last time");
    (await At(T0900)).Should().BeEquivalentTo(new[] { ordinary });
    (await At(T0930)).Should().BeEquivalentTo(new[] { ordinary, multi, pinned });
  }

  // ---- admin search ----

  [Fact]
  public async Task Search_filters_by_multi_slot_and_party_and_reports_the_feature_fields()
  {
    if (Conn == null)
      return;
    await using var db = NewDb();
    var f = await NewUser(db);
    var date = await UniqueDate(db);
    var party = await NewParty(db, f, T0900);
    var multi = await NewBooking(db, f, date, T0830, [T0830, T0900]);
    var member = await NewBooking(db, f, date, T0830, partyId: party);
    var ordinary = await NewBooking(db, f, date, T0830);

    async Task<BookingPrincipal[]> Find(bool? multiSlot, Guid? partyId)
    {
      await using var r = NewDb();
      var s = await Repo(r).Search(new BookingSearch { Date = date, MultiSlot = multiSlot, PartyId = partyId, Limit = 50 });
      return s.SuccessOrDefault()!.ToArray();
    }

    (await Find(true, null)).Select(x => x.Id).Should().BeEquivalentTo(new[] { multi });
    (await Find(false, null)).Select(x => x.Id).Should().BeEquivalentTo(new[] { member, ordinary });
    (await Find(null, party)).Select(x => x.Id).Should().BeEquivalentTo(new[] { member });
    (await Find(null, null)).Should().HaveCount(3);

    var rows = await Find(null, null);
    var m = rows.Single(x => x.Id == multi);
    m.SlotOptions.Should().Equal(T0830, T0900);
    m.AcceptedTimes.Should().Equal(T0830, T0900);
    m.LastSlotTime.Should().Be(T0900);
    var p = rows.Single(x => x.Id == member);
    p.PartyPinnedTime.Should().Be(T0900);
    p.AcceptedTimes.Should().Equal(T0900);
    var o = rows.Single(x => x.Id == ordinary);
    o.SlotOptions.Should().BeNull();
    o.AcceptedTimes.Should().BeNull();
    o.PartyId.Should().BeNull();

    await using var c = NewDb();
    (await Repo(c).SearchCount(new BookingSearch { Date = date, MultiSlot = true, Limit = 50 })).SuccessOrDefault().Should().Be(1);
  }
}
