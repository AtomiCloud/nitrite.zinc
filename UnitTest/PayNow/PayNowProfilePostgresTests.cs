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
  public async Task A_wiped_user_cannot_get_a_profile()
  {
    if (Conn == null)
      return;
    var id = await NewUser();
    await using var db = LogtoUserDeletionJobsPostgresTests.NewDb();
    await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"Users\" SET \"WipedAt\" = now() WHERE \"Id\" = {id}");

    var r = await Repo(db).Upsert(id, "Tan Wei Ming", "+6591234567");

    r.FailureOrDefault().Should().BeOfType<Domain.Exceptions.NotFoundException>();
    (await Rows(id)).Should().Be(0);
  }

  // a save racing the erasure: the wipe has updated the user row but not committed; the save must wait
  // for it, then find the user wiped and write nothing
  [Fact]
  public async Task A_save_that_waits_on_an_uncommitted_wipe_writes_nothing()
  {
    if (Conn == null)
      return;
    var id = await NewUser();
    await using var wipeDb = LogtoUserDeletionJobsPostgresTests.NewDb();
    await using var tx = await wipeDb.Database.BeginTransactionAsync();
    await wipeDb.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"Users\" SET \"WipedAt\" = now() WHERE \"Id\" = {id}");

    await using var saveDb = LogtoUserDeletionJobsPostgresTests.NewDb();
    var save = Repo(saveDb).Upsert(id, "Tan Wei Ming", "+6591234567");
    await Task.Delay(500);
    save.IsCompleted.Should().BeFalse("the save is waiting for the wipe's row lock");

    await tx.CommitAsync();
    var r = await save.WaitAsync(TimeSpan.FromSeconds(10));

    r.FailureOrDefault().Should().BeOfType<Domain.Exceptions.NotFoundException>();
    (await Rows(id)).Should().Be(0);
  }

  // the other order: the save holds the user row first; the wipe's UPDATE waits, then deletes the profile
  [Fact]
  public async Task A_wipe_that_waits_on_an_uncommitted_save_still_deletes_the_profile()
  {
    if (Conn == null)
      return;
    var id = await NewUser();
    await using var saveDb = LogtoUserDeletionJobsPostgresTests.NewDb();
    await using var tx = await saveDb.Database.BeginTransactionAsync();
    (await Repo(saveDb).Upsert(id, "Tan Wei Ming", "+6591234567")).IsSuccess().Should().BeTrue();

    await using var wipeDb = LogtoUserDeletionJobsPostgresTests.NewDb();
    var wipe = Task.Run(async () =>
    {
      await using var wtx = await wipeDb.Database.BeginTransactionAsync();
      await wipeDb.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"Users\" SET \"WipedAt\" = now() WHERE \"Id\" = {id}");
      (await Repo(wipeDb).Delete(id)).IsSuccess().Should().BeTrue();
      await wtx.CommitAsync();
    });
    await Task.Delay(500);
    wipe.IsCompleted.Should().BeFalse("the wipe is waiting for the save's share lock on the user row");

    await tx.CommitAsync();
    await wipe.WaitAsync(TimeSpan.FromSeconds(10));

    (await Rows(id)).Should().Be(0);
  }

  // The erasure runs RepeatableRead. A profile committed AFTER the wipe's snapshot is invisible to the
  // wipe's DELETE, so the wipe must not be able to commit: its own UPDATE of the user row fails with a
  // serialization error because the save really updated that row. Nothing is left half-erased.
  [Fact]
  public async Task A_save_committed_after_the_wipes_snapshot_makes_the_repeatable_read_wipe_fail_instead_of_leaving_a_profile()
  {
    if (Conn == null)
      return;
    var id = await NewUser();
    await using var wipeDb = LogtoUserDeletionJobsPostgresTests.NewDb();
    await using var tx = await wipeDb.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
    // the wipe's first statement: its snapshot is taken here
    (await wipeDb.PayNowProfiles.CountAsync(x => x.UserId == id)).Should().Be(0);

    await using (var saveDb = LogtoUserDeletionJobsPostgresTests.NewDb())
      (await Repo(saveDb).Upsert(id, "Tan Wei Ming", "+6591234567")).IsSuccess().Should().BeTrue();

    var users = new App.Modules.Users.Data.UserRepository(wipeDb, NullLogger<App.Modules.Users.Data.UserRepository>.Instance);
    var wipe = async () =>
    {
      await users.Wipe(id, "admin-1");
      await Repo(wipeDb).Delete(id);
      await tx.CommitAsync();
    };

    await wipe.Should().ThrowAsync<Exception>("the wipe cannot commit over a profile it cannot see");
    await tx.RollbackAsync();

    (await Rows(id)).Should().Be(1, "the failed wipe rolled back and the profile is still there for the retry");
    await using var check = LogtoUserDeletionJobsPostgresTests.NewDb();
    (await check.Users.AsNoTracking().SingleAsync(x => x.Id == id)).WipedAt.Should().BeNull();
  }

  [Fact]
  public async Task A_repeatable_read_wipe_with_no_concurrent_save_deletes_the_profile()
  {
    if (Conn == null)
      return;
    var id = await NewUser();
    await using (var saveDb = LogtoUserDeletionJobsPostgresTests.NewDb())
      await Repo(saveDb).Upsert(id, "Tan Wei Ming", "+6591234567");
    await using var wipeDb = LogtoUserDeletionJobsPostgresTests.NewDb();
    await using var tx = await wipeDb.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);

    var users = new App.Modules.Users.Data.UserRepository(wipeDb, NullLogger<App.Modules.Users.Data.UserRepository>.Instance);
    await users.Wipe(id, "admin-1");
    (await Repo(wipeDb).Delete(id)).IsSuccess().Should().BeTrue();
    await tx.CommitAsync();

    (await Rows(id)).Should().Be(0);
    // and the erased user cannot save a new one
    await using var after = LogtoUserDeletionJobsPostgresTests.NewDb();
    (await Repo(after).Upsert(id, "Tan Wei Ming", "+6591234567")).FailureOrDefault()
      .Should().BeOfType<Domain.Exceptions.NotFoundException>();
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
