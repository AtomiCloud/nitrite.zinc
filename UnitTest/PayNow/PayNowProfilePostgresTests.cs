using App.Modules.PayNow.Data;
using App.Modules.Users.Data;
using App.StartUp.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using UnitTest.Cards;
using UnitTest.Users;

namespace UnitTest.PayNow;

// The payout profile against a REAL Postgres (opt-in like the card tests):
// ZINC_TEST_PG="Host=127.0.0.1;Port=5432;Database=zinc;Username=pg;Password=pw"
// Covers the migration (table, PK, FK cascade) and the one-statement upsert.
[Collection(PgCollection.Name)]
public class PayNowProfilePostgresTests
{
  private static string? Conn => LogtoUserDeletionJobsPostgresTests.Conn;

  private static PayNowProfileRepository Repo(MainDbContext db) =>
    new(db, TimeProvider.System, NullLogger<PayNowProfileRepository>.Instance);

  private static async Task<string> NewUser()
  {
    await using var db = LogtoUserDeletionJobsPostgresTests.NewDb();
    await PgMigrate.Once(db);
    var id = "paynow_" + Guid.NewGuid().ToString("N");
    db.Users.Add(new UserData { Id = id, Username = id });
    await db.SaveChangesAsync();
    return id;
  }

  private static async Task<int> Rows(string userId)
  {
    await using var db = LogtoUserDeletionJobsPostgresTests.NewDb();
    return await db.PayNowProfiles.CountAsync(x => x.UserId == userId);
  }

  [Fact]
  public async Task Upsert_inserts_then_get_returns_the_stored_profile()
  {
    if (Conn == null)
      return;
    var id = await NewUser();
    await using var db = LogtoUserDeletionJobsPostgresTests.NewDb();
    var repo = Repo(db);

    var saved = (await repo.Upsert(id, "Tan Wei Ming", "+6591234567")).SuccessOrDefault()!;
    var read = (await repo.Get(id)).SuccessOrDefault();

    read.Should().NotBeNull();
    read!.UserId.Should().Be(id);
    read.LegalName.Should().Be("Tan Wei Ming");
    read.Phone.Should().Be("+6591234567");
    read.UpdatedAt.Kind.Should().Be(DateTimeKind.Utc);
    read.UpdatedAt.Should().BeCloseTo(saved.UpdatedAt, TimeSpan.FromMilliseconds(5));
    read.UpdatedAt.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1));
  }

  [Fact]
  public async Task A_second_upsert_replaces_the_row_and_moves_updated_at_forward()
  {
    if (Conn == null)
      return;
    var id = await NewUser();
    await using var db = LogtoUserDeletionJobsPostgresTests.NewDb();
    var repo = Repo(db);
    var first = (await repo.Upsert(id, "Tan Wei Ming", "+6591234567")).SuccessOrDefault()!;
    await Task.Delay(20);

    var second = (await repo.Upsert(id, "Lim Mei Ling", "+6581234567")).SuccessOrDefault()!;

    second.UpdatedAt.Should().BeAfter(first.UpdatedAt);
    (await Rows(id)).Should().Be(1);
    var read = (await Repo(LogtoUserDeletionJobsPostgresTests.NewDb()).Get(id)).SuccessOrDefault()!;
    read.LegalName.Should().Be("Lim Mei Ling");
    read.Phone.Should().Be("+6581234567");
  }

  [Fact]
  public async Task Concurrent_saves_never_error_and_leave_exactly_one_whole_row()
  {
    if (Conn == null)
      return;
    var id = await NewUser();
    var names = Enumerable.Range(0, 12).Select(i => ($"Person {(char)('A' + i)}", $"+659000000{i % 10}")).ToArray();

    var results = await Task.WhenAll(
      names.Select(async n =>
      {
        await using var db = LogtoUserDeletionJobsPostgresTests.NewDb();
        return await Repo(db).Upsert(id, n.Item1, n.Item2);
      })
    );

    results.Should().OnlyContain(r => r.IsSuccess());
    (await Rows(id)).Should().Be(1);
    var read = (await Repo(LogtoUserDeletionJobsPostgresTests.NewDb()).Get(id)).SuccessOrDefault()!;
    // name and phone come from the SAME save (never a mix of two)
    names.Should().Contain((read.LegalName, read.Phone));
  }

  [Fact]
  public async Task Get_of_a_user_without_a_profile_is_null()
  {
    if (Conn == null)
      return;
    var id = await NewUser();
    await using var db = LogtoUserDeletionJobsPostgresTests.NewDb();

    var r = await Repo(db).Get(id);

    r.IsSuccess().Should().BeTrue();
    r.SuccessOrDefault().Should().BeNull();
  }

  [Fact]
  public async Task Delete_removes_it_and_is_idempotent_and_only_touches_that_user()
  {
    if (Conn == null)
      return;
    var a = await NewUser();
    var b = await NewUser();
    await using var db = LogtoUserDeletionJobsPostgresTests.NewDb();
    var repo = Repo(db);
    await repo.Upsert(a, "Tan Wei Ming", "+6591234567");
    await repo.Upsert(b, "Lim Mei Ling", "+6581234567");

    (await repo.Delete(a)).IsSuccess().Should().BeTrue();
    (await repo.Delete(a)).IsSuccess().Should().BeTrue();

    (await Rows(a)).Should().Be(0);
    (await Rows(b)).Should().Be(1);
  }

  [Fact]
  public async Task A_profile_for_a_user_that_does_not_exist_is_not_found_not_an_exception()
  {
    if (Conn == null)
      return;
    await using var db = LogtoUserDeletionJobsPostgresTests.NewDb();
    await PgMigrate.Once(db);

    var r = await Repo(db).Upsert("no_such_user_" + Guid.NewGuid().ToString("N"), "Tan Wei Ming", "+6591234567");

    r.FailureOrDefault().Should().BeOfType<Domain.Exceptions.NotFoundException>();
  }

  [Fact]
  public async Task Deleting_the_user_row_cascades_to_the_profile()
  {
    if (Conn == null)
      return;
    var id = await NewUser();
    await using var db = LogtoUserDeletionJobsPostgresTests.NewDb();
    await Repo(db).Upsert(id, "Tan Wei Ming", "+6591234567");
    (await Rows(id)).Should().Be(1);

    await db.Users.Where(x => x.Id == id).ExecuteDeleteAsync();

    (await Rows(id)).Should().Be(0);
  }

  [Fact]
  public async Task The_table_has_the_pinned_names()
  {
    if (Conn == null)
      return;
    await using var db = LogtoUserDeletionJobsPostgresTests.NewDb();
    await PgMigrate.Once(db);

    var cols = await db
      .Database.SqlQueryRaw<string>(
        "SELECT column_name AS \"Value\" FROM information_schema.columns WHERE table_name = 'user_paynow_profiles' ORDER BY column_name"
      )
      .ToListAsync();

    cols.Should().Equal("legal_name", "phone", "updated_at", "user_id");
  }
}
