using System.Data.Common;
using App.Modules.Bookings.Data;
using App.Modules.Timings.Data;
using App.Modules.Transactions.Data;
using App.Modules.Users.Data;
using App.Modules.Wallets.Data;
using App.Modules.Withdrawals.Data;
using App.StartUp.Database;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Booking;
using Domain.Timings;
using Domain.Withdrawal;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using UnitTest.Cards;

namespace UnitTest.Users;

// Opt in with ZINC_TEST_PG, like the other *PostgresTests (skipped without it).
// Admin DELETE /api/v1/User/{id} against a REAL database. A kept row that still
// references the account makes Postgres refuse the DELETE (SQLSTATE 23503),
// which used to escape as a 500: it is the 409 user_has_records now, the
// database stays untouched, and only a foreign key violation is ever refused.
public class UserHardDeletePostgresTests
{
  private static readonly string? Conn = Environment.GetEnvironmentVariable("ZINC_TEST_PG");

  private sealed class Monitor(Dictionary<string, DatabaseOption> value)
    : IOptionsMonitor<Dictionary<string, DatabaseOption>>
  {
    public Dictionary<string, DatabaseOption> CurrentValue => value;
    public Dictionary<string, DatabaseOption> Get(string? name) => value;
    public IDisposable? OnChange(Action<Dictionary<string, DatabaseOption>, string?> listener) => null;
  }

  private static MainDbContext NewDb(params IInterceptor[] interceptors)
  {
    var c = new NpgsqlConnectionStringBuilder(Conn!);
    var options = new Monitor(new()
    {
      [MainDbContext.Key] = new DatabaseOption
      { Host = c.Host!, Port = c.Port, Database = c.Database!, User = c.Username!, Password = c.Password! },
    });
    return interceptors.Length == 0 ? new MainDbContext(options, NullLoggerFactory.Instance)
      : new InterceptedDb(options, interceptors);
  }

  private sealed class InterceptedDb(IOptionsMonitor<Dictionary<string, DatabaseOption>> options,
    IInterceptor[] interceptors) : MainDbContext(options, NullLoggerFactory.Instance)
  {
    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
      base.OnConfiguring(optionsBuilder);
      optionsBuilder.AddInterceptors(interceptors);
    }
  }

  // fails the account's own DELETE with a database error that is NOT a
  // foreign key violation; every other command runs normally
  private sealed class FailDelete(string sqlState) : DbCommandInterceptor
  {
    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
      CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
      if (command.CommandText.Contains("DELETE FROM \"Users\"", StringComparison.Ordinal))
        throw new DbUpdateException("injected failure",
          new PostgresException($"injected {sqlState}", "ERROR", "ERROR", sqlState));
      return ValueTask.FromResult(result);
    }
  }

  [Theory]
  [InlineData("booking")]
  [InlineData("party")]
  [InlineData("completed withdrawal")]
  public async Task An_account_that_a_kept_row_still_references_is_refused_and_nothing_is_deleted(string kept)
  {
    if (Conn == null) return;
    await using var setup = NewDb();
    var account = await NewAccount(setup);
    switch (kept)
    {
      case "booking": await AddBooking(setup, account); break;
      case "party": await AddParty(setup, account); break;
      case "completed withdrawal": await AddCompletedWithdrawal(setup, account); break;
    }

    await using var deleting = NewDb();
    var result = await new UserRepository(deleting, NullLogger<UserRepository>.Instance).Delete(account);

    var refusal = result.FailureOrDefault().Should().BeOfType<BookingSubmitException>().Subject;
    refusal.Status.Should().Be(409);
    refusal.Code.Should().Be("user_has_records");
    refusal.Message.Should().Contain("POST /api/v1/User/{id}/wipe");

    // the refused DELETE rolled back whole: the account and every kept row survive
    await using var check = NewDb();
    (await check.Users.AsNoTracking().AnyAsync(x => x.Id == account)).Should().BeTrue();
    (await check.Wallets.AsNoTracking().AnyAsync(x => x.UserId == account)).Should().BeTrue();
    (await check.Bookings.AsNoTracking().CountAsync(x => x.UserId == account)).Should().Be(kept == "booking" ? 1 : 0);
    (await check.BookingSubmissions.AsNoTracking().CountAsync(x => x.UserId == account)).Should().Be(kept == "booking" ? 1 : 0);
    (await check.BookingParties.AsNoTracking().CountAsync(x => x.UserId == account)).Should().Be(kept == "party" ? 1 : 0);
    (await check.Withdrawals.AsNoTracking().CountAsync(x => x.CompleterId == account)).Should().Be(kept == "completed withdrawal" ? 1 : 0);
  }

  [Fact]
  public async Task An_account_that_no_kept_row_references_is_still_deleted()
  {
    if (Conn == null) return;
    await using var setup = NewDb();
    var account = await NewAccount(setup);

    await using var deleting = NewDb();
    var repo = new UserRepository(deleting, NullLogger<UserRepository>.Instance);
    var result = await repo.Delete(account);

    result.IsSuccess().Should().BeTrue(result.FailureOrDefault()?.ToString());
    await using var check = NewDb();
    (await check.Users.AsNoTracking().AnyAsync(x => x.Id == account)).Should().BeFalse();
    (await check.Wallets.AsNoTracking().AnyAsync(x => x.UserId == account)).Should().BeFalse("the wallet still cascades");
    // an unknown account is still a not-found, never a refusal
    (await repo.Delete("no_such_account")).Get().Should().BeNull();
  }

  [Fact]
  public async Task After_a_refusal_the_same_context_can_still_delete_another_account()
  {
    if (Conn == null) return;
    await using var setup = NewDb();
    var referenced = await NewAccount(setup);
    await AddBooking(setup, referenced);
    var clean = await NewAccount(setup);

    // one repository over one context, like a long-lived worker scope
    await using var worker = NewDb();
    var repo = new UserRepository(worker, NullLogger<UserRepository>.Instance);
    (await repo.Delete(referenced)).FailureOrDefault().Should().BeOfType<BookingSubmitException>();

    (await repo.Delete(clean)).IsSuccess().Should().BeTrue("a later save must not retry the refused delete");
    await using var check = NewDb();
    (await check.Users.AsNoTracking().AnyAsync(x => x.Id == referenced)).Should().BeTrue();
    (await check.Users.AsNoTracking().AnyAsync(x => x.Id == clean)).Should().BeFalse();
  }

  [Theory]
  [InlineData(PostgresErrorCodes.UniqueViolation)]
  [InlineData(PostgresErrorCodes.CheckViolation)]
  public async Task Any_other_failed_save_is_still_an_error_never_a_refusal(string sqlState)
  {
    if (Conn == null) return;
    await using var setup = NewDb();
    var account = await NewAccount(setup);

    await using var failing = NewDb(new FailDelete(sqlState));
    var repo = new UserRepository(failing, NullLogger<UserRepository>.Instance);
    Func<Task<Result<Unit?>>> delete = () => repo.Delete(account);
    (await delete.Should().ThrowAsync<DbUpdateException>()).Which.InnerException.Should().BeOfType<PostgresException>()
      .Which.SqlState.Should().Be(sqlState);
    await using var check = NewDb();
    (await check.Users.AsNoTracking().AnyAsync(x => x.Id == account)).Should().BeTrue();
  }

  // a fresh account exactly as the sign-in creates it: the row and its wallet
  private static async Task<string> NewAccount(MainDbContext db)
  {
    await PgMigrate.Once(db);
    var id = "hd_" + Guid.NewGuid().ToString("N");
    db.Users.Add(new UserData { Id = id, Username = id });
    db.Wallets.Add(new WalletData { Id = Guid.NewGuid(), UserId = id });
    await db.SaveChangesAsync();
    return id;
  }

  // a booking bought through submit/purchase: the idempotency audit row in
  // BookingSubmissions is kept (RESTRICT), and so is the booking that cites it
  private static async Task AddBooking(MainDbContext db, string user)
  {
    var wallet = await db.Wallets.AsNoTracking().SingleAsync(w => w.UserId == user);
    var submission = new BookingSubmissionData
    {
      Id = Guid.NewGuid(),
      UserId = user,
      IdempotencyKey = Guid.NewGuid().ToString("N"),
      LineCount = 1,
      QuotedTotal = 10m,
      CreatedAt = DateTime.UtcNow,
    };
    db.BookingSubmissions.Add(submission);
    var transaction = new TransactionData
    {
      Id = Guid.NewGuid(),
      CreatedAt = DateTime.UtcNow,
      WalletId = wallet.Id,
      Name = "booking",
      Amount = 10m,
      From = "wallet",
      To = "booking",
      TransactionType = 16,
    };
    db.Transactions.Add(transaction);
    db.Bookings.Add(new BookingData
    {
      Id = Guid.NewGuid(),
      UserId = user,
      TransactionId = transaction.Id,
      SubmissionId = submission.Id,
      CreatedAt = DateTime.UtcNow,
      Date = new DateOnly(2200, 1, 1).AddDays(Random.Shared.Next(5000)),
      Time = new TimeOnly(8, 30),
      Direction = TrainDirection.WToJ.ToData(),
      Status = (byte)BookStatus.Completed,
      PaymentMethod = (byte)PaymentMethod.Card,
      Passenger = new BookingPassengerData
      {
        FullName = "Hard Delete Fixture",
        Gender = 0,
        PassportExpiry = new DateOnly(2200, 1, 1),
        PassportNumber = "HD" + Random.Shared.Next(10_000_000, 99_999_999),
      },
    });
    await db.SaveChangesAsync();
  }

  private static async Task AddParty(MainDbContext db, string user)
  {
    db.BookingParties.Add(new BookingPartyData { Id = Guid.NewGuid(), UserId = user, CreatedAt = DateTime.UtcNow });
    await db.SaveChangesAsync();
  }

  // staff who completed a customer's withdrawal: Withdrawals.CompleterId must
  // keep resolving to them
  private static async Task AddCompletedWithdrawal(MainDbContext db, string completer)
  {
    var customer = await NewAccount(db);
    var wallet = await db.Wallets.AsNoTracking().SingleAsync(w => w.UserId == customer);
    db.Withdrawals.Add(new WithdrawalData
    {
      Id = Guid.NewGuid(),
      CreatedAt = DateTime.UtcNow,
      Status = (byte)WithdrawStatus.Completed,
      Amount = 20m,
      Method = 0,
      PayNowNumber = "91234567",
      WalletId = wallet.Id,
      CompleterId = completer,
      CompletedAt = DateTime.UtcNow,
    });
    await db.SaveChangesAsync();
  }
}
