using App.Modules.Payments.Data;
using App.Modules.Pii.Data;
using App.Modules.Transactions.Data;
using App.Modules.Users.Data;
using App.Modules.Wallets.Data;
using App.Modules.Withdrawals.Data;
using App.StartUp.Database;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Pii;
using Domain.Transaction;
using Domain.Withdrawal;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UnitTest.Cards;

namespace UnitTest.Pii;

// The review's "real repository" proofs, against a REAL Postgres (opt-in via
// ZINC_TEST_PG like the other Postgres tests):
//  - H1/H2: list / create / update results carry the PERSISTED wallet owner,
//    one per row, whatever the query asked for;
//  - M4: a scoped door locks the target row, so a concurrent state change
//    waits for the audit commit and the audit row matches what was returned.
public class PiiOwnerProjectionPostgresTests
{
  private static readonly string? Conn = Environment.GetEnvironmentVariable("ZINC_TEST_PG");

  private sealed class Monitor(Dictionary<string, DatabaseOption> v)
    : IOptionsMonitor<Dictionary<string, DatabaseOption>>
  {
    public Dictionary<string, DatabaseOption> CurrentValue => v;

    public Dictionary<string, DatabaseOption> Get(string? name) => v;

    public IDisposable? OnChange(Action<Dictionary<string, DatabaseOption>, string?> listener) => null;
  }

  private static MainDbContext NewDb()
  {
    var p = Conn!
      .Split(';', StringSplitOptions.RemoveEmptyEntries)
      .Select(x => x.Split('=', 2))
      .ToDictionary(x => x[0].Trim(), x => x[1].Trim(), StringComparer.OrdinalIgnoreCase);
    var o = new Dictionary<string, DatabaseOption>
    {
      [MainDbContext.Key] = new()
      {
        Host = p["Host"],
        Port = int.Parse(p["Port"]),
        Database = p["Database"],
        User = p["Username"],
        Password = p["Password"],
      },
    };
    return new MainDbContext(new Monitor(o), NullLoggerFactory.Instance);
  }

  private static async Task<(string User, Guid Wallet)> Owner()
  {
    await using var db = NewDb();
    await PgMigrate.Once(db);
    var id = "owner_" + Guid.NewGuid().ToString("N");
    var wallet = new WalletData { Id = Guid.NewGuid(), UserId = id, Usable = 100 };
    db.Users.Add(new UserData { Id = id, Username = id });
    db.Wallets.Add(wallet);
    await db.SaveChangesAsync();
    return (id, wallet.Id);
  }

  private static async Task<Guid> Withdrawal(Guid wallet, byte status = 0)
  {
    await using var db = NewDb();
    var w = new WithdrawalData
    {
      Id = Guid.NewGuid(),
      CreatedAt = DateTime.UtcNow,
      Status = status,
      Amount = 20m,
      Method = 0,
      PayNowNumber = "91234567",
      WalletId = wallet,
    };
    db.Withdrawals.Add(w);
    await db.SaveChangesAsync();
    return w.Id;
  }

  [Fact]
  public async Task The_deposit_status_filter_applies_the_safe_rule_before_paging()
  {
    if (Conn == null)
      return;
    var (_, wallet) = await Owner();
    await using var db = NewDb();
    PaymentData Row(string status) =>
      new()
      {
        Id = Guid.NewGuid(),
        ExternalReference = "int_" + Guid.NewGuid().ToString("N"),
        Gateway = "Airwallex",
        CreatedAt = DateTime.UtcNow,
        Amount = 10m,
        CapturedAmount = 0m,
        Currency = "SGD",
        LastUpdated = DateTime.UtcNow,
        Status = status,
        Statuses = new PaymentStatusData { Statuses = [] },
        AdditionalData = System.Text.Json.JsonDocument.Parse("{}"),
        WalletId = wallet,
      };
    var weird = Row("paying for jane.doe@example.com");
    var lower = Row("succeeded");
    var exact = Row("SUCCEEDED");
    var padded = Row(" SUCCEEDED ");
    db.Payments.AddRange(weird, lower, exact, padded);
    await db.SaveChangesAsync();
    var repo = new App.Modules.Payments.Data.PaymentRepository(
      db,
      NullLogger<App.Modules.Payments.Data.PaymentRepository>.Instance
    );

    var unrecognized = (await repo.Search(new Domain.Payment.PaymentSearch { WalletId = wallet, Status = "UNRECOGNIZED", Limit = 10 })).SuccessOrDefault()!;
    var typedLeak = (await repo.Search(new Domain.Payment.PaymentSearch { WalletId = wallet, Status = "jane.doe@example.com", Limit = 10 })).SuccessOrDefault()!;
    var succeeded = (await repo.Search(new Domain.Payment.PaymentSearch { WalletId = wallet, Status = "Succeeded", Limit = 10 })).SuccessOrDefault()!;
    var paged = (await repo.Search(new Domain.Payment.PaymentSearch { WalletId = wallet, Status = "SUCCEEDED", Limit = 1, Skip = 1 })).SuccessOrDefault()!;

    unrecognized.Select(x => x.Reference.Id).Should().BeEquivalentTo([weird.Id]);
    typedLeak.Select(x => x.Reference.Id).Should().BeEquivalentTo([weird.Id], "unknown text means the unrecognized bucket");
    succeeded.Select(x => x.Reference.Id).Should().BeEquivalentTo([lower.Id, exact.Id, padded.Id], "rows match the way the projection reads them (trimmed, case-folded)");
    paged.Should().HaveCount(1);
  }

  [Fact]
  public async Task A_withdrawal_list_without_any_user_filter_carries_each_rows_persisted_owner()
  {
    if (Conn is null)
      return;
    var a = await Owner();
    var b = await Owner();
    var wa = await Withdrawal(a.Wallet);
    var wb = await Withdrawal(b.Wallet);
    await using var db = NewDb();
    var repo = new WithdrawalRepository(
      db,
      NullLogger<WithdrawalRepository>.Instance
    );

    var found = (await repo.Search(new WithdrawalSearch { Limit = 500 })).SuccessOrDefault()!.ToArray();

    found.Single(x => x.Id == wa).OwnerUserId.Should().Be(a.User);
    found.Single(x => x.Id == wb).OwnerUserId.Should().Be(b.User);
    found.Should().OnlyContain(x => x.OwnerUserId != null, "an unknown owner would be masked, never shown");
  }

  [Fact]
  public async Task Create_and_update_results_carry_the_wallet_owner_too()
  {
    if (Conn is null)
      return;
    var a = await Owner();
    await using var db = NewDb();
    var repo = new WithdrawalRepository(
      db,
      NullLogger<WithdrawalRepository>.Instance
    );

    var created = (
      await repo.Create(
        a.Wallet,
        new WithdrawalRecord { Amount = 10m, Method = WithdrawalMethod.PayNow, PayNowNumber = "91234567" }
      )
    ).SuccessOrDefault()!;
    var updated = (
      await repo.Update(null, created.Id, null, new WithdrawalStatus { Status = WithdrawStatus.Cancel }, null)
    ).SuccessOrDefault()!;

    created.OwnerUserId.Should().Be(a.User);
    updated.OwnerUserId.Should().Be(a.User);
  }

  [Fact]
  public async Task A_ledger_list_without_any_user_filter_carries_each_rows_persisted_owner()
  {
    if (Conn is null)
      return;
    var a = await Owner();
    var b = await Owner();
    await using (var seed = NewDb())
    {
      seed.Transactions.Add(Row(a.Wallet));
      seed.Transactions.Add(Row(b.Wallet));
      await seed.SaveChangesAsync();
    }
    await using var db = NewDb();
    var repo = new TransactionRepository(db, NullLogger<TransactionRepository>.Instance);

    var found = (await repo.Search(new TransactionSearch { Limit = 500 })).SuccessOrDefault()!.ToArray();

    found.Select(x => x.OwnerUserId).Should().Contain([a.User, b.User]);
    found.Should().OnlyContain(x => x.OwnerUserId != null);

    static TransactionData Row(Guid wallet) =>
      new()
      {
        Id = Guid.NewGuid(),
        CreatedAt = DateTime.UtcNow,
        Name = "Withdrawal Request",
        Description = "to the PayNow account 91234567.",
        TransactionType = (short)TransactionType.WithdrawRequest,
        Amount = 5m,
        From = "Usable",
        To = "WithdrawReserve",
        WalletId = wallet,
      };
  }

  [Fact]
  public async Task A_scoped_door_locks_the_row_so_a_concurrent_status_change_waits_for_the_audit_commit()
  {
    if (Conn is null)
      return;
    var a = await Owner();
    var id = await Withdrawal(a.Wallet, status: (byte)WithdrawStatus.Pending);
    await using var db = NewDb();
    var audit = new PiiAuditRepository(db, TimeProvider.System, NullLogger<PiiAuditRepository>.Instance);
    var inside = new TaskCompletionSource();
    DateTime? updateFinished = null;

    var door = audit.RecordScoped<WithdrawalData>(
      new PiiRevealAuditRecord
      {
        ActorUserId = "staff_" + Guid.NewGuid().ToString("N"),
        ActorUsername = "staffer",
        SubjectUserId = string.Empty,
        Reason = PiiScopes.ManualPayout,
        Outcome = PiiRevealOutcome.NotApplicable,
        Kind = PiiAccessKind.ManualPayout,
        WithdrawalId = id,
      },
      PiiLockTarget.Withdrawal,
      id,
      async () =>
      {
        inside.SetResult();
        // the reader holds the row while the other session tries to change it
        await Task.Delay(800);
        var row = await db.Withdrawals.AsNoTracking().Include(x => x.Wallet).FirstAsync(x => x.Id == id);
        return (Result<WithdrawalData?>)(WithdrawalData?)row;
      },
      w => new PiiScopeVerdict(w.Status == (byte)WithdrawStatus.Pending, w.Wallet.UserId)
    );

    await inside.Task;
    var change = Task.Run(async () =>
    {
      await using var other = NewDb();
      await other.Database.ExecuteSqlRawAsync(
        "UPDATE \"Withdrawals\" SET \"Status\" = {0} WHERE \"Id\" = {1}",
        (byte)WithdrawStatus.Completed,
        id
      );
      updateFinished = DateTime.UtcNow;
    });

    var attempt = (await door).SuccessOrDefault()!;
    var doorReturned = DateTime.UtcNow;
    await change;

    attempt.Applies.Should().BeTrue("the snapshot is the state the audit row describes");
    attempt.Snapshot!.Status.Should().Be((byte)WithdrawStatus.Pending);
    attempt.Audit.Record.SubjectUserId.Should().Be(a.User);
    attempt.Audit.Record.Outcome.Should().Be(PiiRevealOutcome.Success);
    updateFinished!.Value.Should().BeOnOrAfter(doorReturned.AddMilliseconds(-50), "the state change waited for the commit");
  }

  private static PiiRevealAuditRecord RevealDraft(string subject) =>
    new()
    {
      ActorUserId = "staff_" + Guid.NewGuid().ToString("N"),
      ActorUsername = "staffer",
      SubjectUserId = subject,
      Reason = "support_request",
      Outcome = PiiRevealOutcome.Mismatch,
    };

  private static Task<Result<PiiReveal>> Bundle(string subject) =>
    Task.FromResult(
      (Result<PiiReveal>)
        new PiiReveal
        {
          SubjectUserId = subject,
          RevealedAt = DateTime.UtcNow,
          ExpiresAt = DateTime.UtcNow.AddMinutes(5),
          Passengers = [],
          Bookings = [],
          BookingsTruncated = false,
        }
    );

  [Fact]
  public async Task A_rename_during_a_reveal_waits_for_the_commit_so_the_match_and_the_bundle_describe_one_identity()
  {
    if (Conn is null)
      return;
    var a = await Owner();
    await using var db = NewDb();
    var audit = new PiiAuditRepository(db, TimeProvider.System, NullLogger<PiiAuditRepository>.Instance);
    var inside = new TaskCompletionSource();
    string? matchedAgainst = null;
    DateTime? renameFinished = null;

    var reveal = audit.RecordAttempt(
      RevealDraft(a.User),
      5,
      TimeSpan.FromMinutes(10),
      live =>
      {
        matchedAgainst = live;
        return live == a.User;
      },
      async () =>
      {
        inside.SetResult();
        await Task.Delay(800);
        return await Bundle(a.User);
      }
    );

    await inside.Task;
    var rename = Task.Run(async () =>
    {
      await using var other = NewDb();
      await other.Database.ExecuteSqlRawAsync("UPDATE \"Users\" SET \"Username\" = {0} WHERE \"Id\" = {1}", "renamed_" + a.User, a.User);
      renameFinished = DateTime.UtcNow;
    });

    var attempt = (await reveal).SuccessOrDefault()!;
    var returned = DateTime.UtcNow;
    await rename;

    matchedAgainst.Should().Be(a.User, "the live username was read before the rename could land");
    attempt.Audit.Record.Outcome.Should().Be(PiiRevealOutcome.Success);
    attempt.Audit.Record.SubjectUserId.Should().Be(a.User);
    renameFinished!.Value.Should().BeOnOrAfter(returned.AddMilliseconds(-50), "the rename waited for the commit");
  }

  [Fact]
  public async Task A_wiped_user_never_matches_and_an_unknown_one_is_stored_as_a_reference()
  {
    if (Conn is null)
      return;
    var a = await Owner();
    await using (var wipe = NewDb())
      await wipe.Database.ExecuteSqlRawAsync("UPDATE \"Users\" SET \"WipedAt\" = now() WHERE \"Id\" = {0}", a.User);
    await using var db = NewDb();
    var audit = new PiiAuditRepository(db, TimeProvider.System, NullLogger<PiiAuditRepository>.Instance);
    string? seen = "unset";

    var wiped = (
      await audit.RecordAttempt(RevealDraft(a.User), 5, TimeSpan.FromMinutes(10), live => { seen = live; return live != null; }, () => Bundle(a.User))
    ).SuccessOrDefault()!;
    var ghost = (
      await audit.RecordAttempt(RevealDraft("ghost_" + Guid.NewGuid().ToString("N")), 5, TimeSpan.FromMinutes(10), _ => false, () => Bundle("x"))
    ).SuccessOrDefault()!;

    seen.Should().BeNull("a wiped identity has no username to match");
    wiped.Audit.Record.Outcome.Should().Be(PiiRevealOutcome.Mismatch);
    wiped.Audit.Record.SubjectUserId.Should().StartWith("ref:");
    ghost.Audit.Record.SubjectUserId.Should().StartWith("ref:");
  }

  [Fact]
  public async Task A_missing_target_is_audited_with_a_hashed_reference_not_the_typed_id()
  {
    if (Conn is null)
      return;
    await using (var warm = NewDb())
      await PgMigrate.Once(warm);
    await using var db = NewDb();
    var audit = new PiiAuditRepository(db, TimeProvider.System, NullLogger<PiiAuditRepository>.Instance);
    var ghost = Guid.NewGuid();

    var attempt = (
      await audit.RecordScoped<WithdrawalData>(
        new PiiRevealAuditRecord
        {
          ActorUserId = "staff_" + Guid.NewGuid().ToString("N"),
          ActorUsername = "staffer",
          SubjectUserId = string.Empty,
          Reason = PiiScopes.ManualPayout,
          Outcome = PiiRevealOutcome.NotApplicable,
          Kind = PiiAccessKind.ManualPayout,
          WithdrawalId = ghost,
        },
        PiiLockTarget.Withdrawal,
        ghost,
        () => Task.FromResult((Result<WithdrawalData?>)(WithdrawalData?)null),
        _ => new PiiScopeVerdict(false, "x")
      )
    ).SuccessOrDefault()!;

    attempt.Snapshot.Should().BeNull();
    attempt.Applies.Should().BeFalse();
    attempt.Audit.Record.SubjectUserId.Should().StartWith("ref:");
  }
}
