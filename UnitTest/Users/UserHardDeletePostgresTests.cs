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
using Domain.Exceptions;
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
// Admin DELETE /api/v1/User/{id} against a REAL database. A booking, or a kept
// row that still references the account, makes the hard delete a 409
// (user_has_records). The database refuses the DELETE with SQLSTATE 23503,
// which used to escape as a 500 for the other kept rows and, for a booking,
// used to cascade it away: FK_Bookings_Users_UserId is RESTRICT (migration
// KeepBookingsOnUserDelete), so a booking is kept even when it commits
// between the booking check and the DELETE. Only a foreign key violation is
// ever refused that way, and an account deleted meanwhile is a plain
// not-found. The delete is one statement, so a reused context neither loses
// nor flushes its own pending work, and a row the context already tracks is
// kept exactly like an untracked one.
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

  // fails the account's own DELETE (one non-query statement) with a given
  // error; every other command runs normally
  private sealed class FailDelete(Func<Exception> error) : DbCommandInterceptor
  {
    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
      CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
      if (command.CommandText.Contains("DELETE FROM \"Users\"", StringComparison.Ordinal))
        throw error();
      return ValueTask.FromResult(result);
    }
  }

  // deletes the account through another context right after this context has
  // read it: the loser of two admins deleting one account at once
  private sealed class DeleteAfterRead(string account) : DbCommandInterceptor
  {
    public bool Deleted;

    public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command,
      CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
    {
      if (this.Deleted || !command.CommandText.Contains("FROM \"Users\"", StringComparison.Ordinal))
        return result;
      this.Deleted = true;
      await using var winner = NewDb();
      var first = await new UserRepository(winner, NullLogger<UserRepository>.Instance).Delete(account);
      first.IsSuccess().Should().BeTrue(first.FailureOrDefault()?.ToString());
      first.Get().Should().NotBeNull("the winner deleted the account");
      return result;
    }
  }

  // commits a booking on a separate connection right before the account's
  // DELETE executes: the booking check has already seen none
  private sealed class BookingAfterChecks(string account, bool evidence) : DbCommandInterceptor
  {
    public Guid Booking;

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
      CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
      if (this.Booking == default && command.CommandText.Contains("DELETE FROM \"Users\"", StringComparison.Ordinal))
      {
        await using var racer = NewDb();
        this.Booking = await AddBooking(racer, account, auditRow: false);
        if (evidence)
          racer.BookingAttemptEvidence.Add(new BookingAttemptEvidenceData
          {
            Id = Guid.NewGuid(), BookingId = this.Booking, AttemptId = Guid.NewGuid(), Kind = "observed",
            Train = new TimeOnly(8, 0), BookingNumber = "raced", TicketNumber = "raced", CreatedAt = DateTime.UtcNow,
            Unreconciled = true,
          });
        await racer.SaveChangesAsync(cancellationToken);
      }
      return result;
    }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task A_booking_committing_between_the_check_and_the_delete_is_refused_by_the_database_and_kept(bool evidence)
  {
    if (Conn == null) return;
    await using var setup = NewDb();
    var account = await NewAccount(setup);

    var race = new BookingAfterChecks(account, evidence);
    await using var deleting = NewDb(race);
    var result = await new UserRepository(deleting, NullLogger<UserRepository>.Instance).Delete(account);

    race.Booking.Should().NotBeEmpty("the booking committed before the DELETE ran");
    // no audit row, so no other foreign key stands in the way: only the
    // database's own rule keeps this booking. The refusal is the same one the
    // check gives, whichever attempt evidence the late booking carries.
    var refusal = result.FailureOrDefault().Should().BeOfType<UserHasRecordsException>().Subject;
    refusal.UserId.Should().Be(account);
    refusal.Message.Should().Contain("POST /api/v1/User/{id}/wipe");
    await using var check = NewDb();
    (await check.Users.AsNoTracking().AnyAsync(x => x.Id == account)).Should().BeTrue();
    (await check.Bookings.AsNoTracking().AnyAsync(x => x.Id == race.Booking)).Should().BeTrue();
    (await check.BookingAttemptEvidence.AsNoTracking().CountAsync(x => x.BookingId == race.Booking)).Should().Be(evidence ? 1 : 0);
  }

  // The rule itself, without the repository: plain SQL, as any other writer
  // would run it. This is what migration KeepBookingsOnUserDelete puts in the
  // database, and what closes the gap between the booking check and the DELETE.
  [Fact]
  public async Task The_database_itself_refuses_to_delete_an_account_that_owns_a_booking()
  {
    if (Conn == null) return;
    await using var setup = NewDb();
    var account = await NewAccount(setup);
    var booking = await AddBooking(setup, account, auditRow: false);

    Func<Task> sql = () => setup.Database.ExecuteSqlRawAsync("DELETE FROM \"Users\" WHERE \"Id\" = {0}", account);
    var thrown = (await sql.Should().ThrowAsync<Exception>()).Which.GetBaseException();
    var refused = thrown.Should().BeOfType<PostgresException>().Subject;

    refused.SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation);
    refused.ConstraintName.Should().Be("FK_Bookings_Users_UserId");
    await using var check = NewDb();
    (await check.Users.AsNoTracking().AnyAsync(x => x.Id == account)).Should().BeTrue();
    (await check.Bookings.AsNoTracking().AnyAsync(x => x.Id == booking)).Should().BeTrue();
  }

  [Theory]
  [InlineData("booking")]
  [InlineData("booking without an audit row")]
  [InlineData("audit row without a booking")]
  [InlineData("party")]
  [InlineData("completed withdrawal")]
  public async Task An_account_with_a_booking_or_another_kept_row_is_refused_and_nothing_is_deleted(string kept)
  {
    if (Conn == null) return;
    await using var setup = NewDb();
    var account = await NewAccount(setup);
    switch (kept)
    {
      case "booking": await AddBooking(setup, account); break;
      case "booking without an audit row": await AddBooking(setup, account, auditRow: false); break;
      case "audit row without a booking": await AddAuditRow(setup, account); break;
      case "party": await AddParty(setup, account); break;
      case "completed withdrawal": await AddCompletedWithdrawal(setup, account); break;
    }

    await using var deleting = NewDb();
    var result = await new UserRepository(deleting, NullLogger<UserRepository>.Instance).Delete(account);

    var refusal = result.FailureOrDefault().Should().BeOfType<UserHasRecordsException>().Subject;
    refusal.UserId.Should().Be(account);
    refusal.Message.Should().Contain("POST /api/v1/User/{id}/wipe");

    // the account and every record of it survive
    await using var check = NewDb();
    (await check.Users.AsNoTracking().AnyAsync(x => x.Id == account)).Should().BeTrue();
    (await check.Wallets.AsNoTracking().AnyAsync(x => x.UserId == account)).Should().BeTrue();
    (await check.Bookings.AsNoTracking().CountAsync(x => x.UserId == account)).Should().Be(kept.StartsWith("booking") ? 1 : 0);
    (await check.BookingSubmissions.AsNoTracking().CountAsync(x => x.UserId == account)).Should().Be(kept is "booking" or "audit row without a booking" ? 1 : 0);
    (await check.BookingParties.AsNoTracking().CountAsync(x => x.UserId == account)).Should().Be(kept == "party" ? 1 : 0);
    (await check.Withdrawals.AsNoTracking().CountAsync(x => x.CompleterId == account)).Should().Be(kept == "completed withdrawal" ? 1 : 0);
  }

  [Fact]
  public async Task An_account_without_a_booking_or_a_kept_row_is_still_deleted()
  {
    if (Conn == null) return;
    await using var setup = NewDb();
    var account = await NewAccount(setup);

    await using var deleting = NewDb();
    var repo = new UserRepository(deleting, NullLogger<UserRepository>.Instance);
    var result = await repo.Delete(account);

    result.IsSuccess().Should().BeTrue(result.FailureOrDefault()?.ToString());
    result.Get().Should().NotBeNull("a deleted account is a success (204), never a not-found");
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
    await AddParty(setup, referenced);
    var clean = await NewAccount(setup);

    // one repository over one context, like a long-lived worker scope. The
    // party is kept by its foreign key alone, so this refusal is the database
    // refusing the DELETE statement itself.
    await using var worker = NewDb();
    var repo = new UserRepository(worker, NullLogger<UserRepository>.Instance);
    var refused = (await repo.Delete(referenced)).FailureOrDefault().Should().BeOfType<UserHasRecordsException>().Subject;
    refused.UserId.Should().Be(referenced);

    var later = await repo.Delete(clean);
    later.IsSuccess().Should().BeTrue("a refusal leaves the context usable");
    later.Get().Should().NotBeNull();
    await using var check = NewDb();
    (await check.Users.AsNoTracking().AnyAsync(x => x.Id == referenced)).Should().BeTrue();
    (await check.Users.AsNoTracking().AnyAsync(x => x.Id == clean)).Should().BeFalse();
  }

  [Fact]
  public async Task An_account_another_request_deleted_meanwhile_is_a_not_found()
  {
    if (Conn == null) return;
    await using var setup = NewDb();
    var account = await NewAccount(setup);

    await using var loser = NewDb(new DeleteAfterRead(account));
    var result = await new UserRepository(loser, NullLogger<UserRepository>.Instance).Delete(account);

    result.IsSuccess().Should().BeTrue(result.FailureOrDefault()?.ToString());
    result.Get().Should().BeNull("gone either way: the not-found of any unknown id, never an error");
  }

  [Theory]
  [InlineData(PostgresErrorCodes.UniqueViolation)]
  [InlineData(PostgresErrorCodes.CheckViolation)]
  public async Task Any_other_failed_delete_is_still_an_error_never_a_refusal(string sqlState)
  {
    if (Conn == null) return;
    await using var setup = NewDb();
    var account = await NewAccount(setup);

    await using var failing = NewDb(new FailDelete(() => new PostgresException($"injected {sqlState}", "ERROR", "ERROR", sqlState)));
    var repo = new UserRepository(failing, NullLogger<UserRepository>.Instance);
    Func<Task<Result<Unit?>>> delete = () => repo.Delete(account);
    (await delete.Should().ThrowAsync<Exception>()).Which.GetBaseException().Should().BeOfType<PostgresException>()
      .Which.SqlState.Should().Be(sqlState);
    await using var check = NewDb();
    (await check.Users.AsNoTracking().AnyAsync(x => x.Id == account)).Should().BeTrue();
  }

  [Fact]
  public async Task A_lost_connection_during_the_delete_is_still_an_error()
  {
    if (Conn == null) return;
    await using var setup = NewDb();
    var account = await NewAccount(setup);

    await using var failing = NewDb(new FailDelete(() => new IOException("connection lost")));
    var repo = new UserRepository(failing, NullLogger<UserRepository>.Instance);
    Func<Task<Result<Unit?>>> delete = () => repo.Delete(account);
    await delete.Should().ThrowAsync<IOException>();
  }

  [Fact]
  public async Task A_withdrawal_the_deleting_context_already_tracks_still_keeps_its_completer()
  {
    if (Conn == null) return;
    await using var setup = NewDb();
    var account = await NewAccount(setup);
    await AddCompletedWithdrawal(setup, account);

    // a reused context that already tracks the withdrawal: a save through the
    // change tracker would blank its CompleterId instead of refusing
    await using var deleting = NewDb();
    await deleting.Withdrawals.Where(w => w.CompleterId == account).LoadAsync();

    var result = await new UserRepository(deleting, NullLogger<UserRepository>.Instance).Delete(account);

    result.FailureOrDefault().Should().BeOfType<UserHasRecordsException>().Which.UserId.Should().Be(account);
    await using var check = NewDb();
    (await check.Users.AsNoTracking().AnyAsync(x => x.Id == account)).Should().BeTrue();
    (await check.Withdrawals.AsNoTracking().SingleAsync(w => w.CompleterId == account)).CompleterId.Should().Be(account);
  }

  [Fact]
  public async Task Pending_changes_of_a_reused_context_are_neither_saved_nor_dropped_by_the_hard_delete()
  {
    if (Conn == null) return;
    await using var setup = NewDb();
    var account = await NewAccount(setup);
    var other = await NewAccount(setup);
    var otherWallet = await setup.Wallets.AsNoTracking().SingleAsync(w => w.UserId == other);

    // a reused context carries someone else's unfinished work: a wallet that is
    // waiting to be deleted, and a party for an account that does not exist
    await using var reused = NewDb();
    var waiting = await reused.Wallets.SingleAsync(w => w.Id == otherWallet.Id);
    reused.Wallets.Remove(waiting);
    reused.BookingParties.Add(new BookingPartyData { Id = Guid.NewGuid(), UserId = "no_such_account", CreatedAt = DateTime.UtcNow });

    var result = await new UserRepository(reused, NullLogger<UserRepository>.Instance).Delete(account);

    result.IsSuccess().Should().BeTrue(result.FailureOrDefault()?.ToString());
    result.Get().Should().NotBeNull();
    await using var check = NewDb();
    (await check.Users.AsNoTracking().AnyAsync(x => x.Id == account)).Should().BeFalse();
    (await check.Wallets.AsNoTracking().AnyAsync(x => x.Id == otherWallet.Id)).Should().BeTrue("not saved by the hard delete");
    reused.Entry(waiting).State.Should().Be(EntityState.Deleted, "not dropped by the hard delete");
    Func<Task> finish = () => reused.SaveChangesAsync();
    (await finish.Should().ThrowAsync<Exception>()).Which.ToString().Should()
      .Contain(PostgresErrorCodes.ForeignKeyViolation, "the pending work is still there and fails on its own");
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

  // A booking as submit/purchase records it: the booking that cites the
  // account and, unless asked otherwise, the idempotency audit row in
  // BookingSubmissions (kept, RESTRICT). Without the audit row it is the shape
  // of a purchase that sent no Idempotency-Key: nothing keeps it but the
  // database's own rule, FK_Bookings_Users_UserId.
  private static async Task<Guid> AddBooking(MainDbContext db, string user, bool auditRow = true)
  {
    var wallet = await db.Wallets.AsNoTracking().SingleAsync(w => w.UserId == user);
    Guid? submission = null;
    if (auditRow)
    {
      submission = Guid.NewGuid();
      db.BookingSubmissions.Add(new BookingSubmissionData
      {
        Id = submission.Value,
        UserId = user,
        IdempotencyKey = Guid.NewGuid().ToString("N"),
        LineCount = 1,
        QuotedTotal = 10m,
        CreatedAt = DateTime.UtcNow,
      });
    }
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
    var booking = new BookingData
    {
      Id = Guid.NewGuid(),
      UserId = user,
      TransactionId = transaction.Id,
      SubmissionId = submission,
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
    };
    db.Bookings.Add(booking);
    await db.SaveChangesAsync();
    return booking.Id;
  }

  // the idempotency audit row on its own: kept (RESTRICT) with no booking to
  // trip the booking check, so only its foreign key stands in the way
  private static async Task AddAuditRow(MainDbContext db, string user)
  {
    db.BookingSubmissions.Add(new BookingSubmissionData
    {
      Id = Guid.NewGuid(),
      UserId = user,
      IdempotencyKey = Guid.NewGuid().ToString("N"),
      LineCount = 1,
      QuotedTotal = 10m,
      CreatedAt = DateTime.UtcNow,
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
