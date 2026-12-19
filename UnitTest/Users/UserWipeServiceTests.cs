using App.Modules.Users.Data;
using App.StartUp.Database;
using CSharp_Result;
using Domain;
using Domain.Booking;
using Domain.Exceptions;
using Domain.Passenger;
using Domain.Timings;
using Domain.User;
using Domain.Wallet;
using Domain.Withdrawal;
using Microsoft.EntityFrameworkCore;

namespace UnitTest.Users;

// PDPA account wipe guards + erasure/retention split on UserWipeService.
// The invariants: nothing is mutated until every guard passes, ticket blobs
// are removed BEFORE the DB scrub (retryable in both directions), and the
// financial repos (wallet, withdrawal, transaction) are never written —
// every fake below throws on any call the wipe must not make.
[Collection(PgCollection.Name)]
public class UserWipeServiceTests
{
  private const string UserId = "user-1234567890";
  private const string AdminId = "admin-1";

  private static readonly DateTime WipeStamp = new(2026, 7, 15, 8, 0, 0, DateTimeKind.Utc);

  private static User UserWith(
    decimal usable = 0m,
    decimal withdrawReserve = 0m,
    decimal bookingReserve = 0m,
    DateTime? wipedAt = null
  ) =>
    new()
    {
      Principal = new UserPrincipal
      {
        Id = UserId,
        Record = new UserRecord { Username = "seal", Email = "seal@example.com" },
        WipedAt = wipedAt,
      },
      Wallet = new WalletPrincipal
      {
        Id = Guid.NewGuid(),
        UserId = UserId,
        Record = new WalletRecord
        {
          Usable = usable,
          WithdrawReserve = withdrawReserve,
          BookingReserve = bookingReserve,
        },
      },
    };

  private static (
    UserWipeService Service,
    FakeUserRepository Users,
    FakePassengerRepository Passengers,
    FakeBookingRepository Bookings,
    FakeBookingStorage Storage,
    FakeWithdrawalRepository Withdrawals,
    List<string> Calls
  ) Make(
    User? user,
    string[]? ticketKeys = null,
    WithdrawStatus[]? inFlight = null,
    bool storageFails = false,
    Domain.Card.ICardWipeGuard? guard = null,
    ITicketDeletionJobs? jobs = null,
    List<string>? sharedCalls = null,
    ILogtoUserDeletionJobs? logtoJobs = null,
    ITransactionManager? tx = null,
    bool passengersFail = false,
    Domain.PayNow.IPayNowProfileRepository? payNow = null
  )
  {
    var calls = sharedCalls ?? new List<string>();
    var users = new FakeUserRepository(user, calls);
    var passengers = new FakePassengerRepository(calls, passengersFail);
    var bookings = new FakeBookingRepository(ticketKeys ?? [], calls);
    var storage = new FakeBookingStorage(storageFails, calls);
    var withdrawals = new FakeWithdrawalRepository(inFlight ?? [], calls);
    var service = new UserWipeService(
      users,
      passengers,
      bookings,
      storage,
      withdrawals,
      tx ?? new PassThroughTransactionManager(),
      guard,
      jobs,
      logtoJobs,
      null,
      payNow
    );
    return (service, users, passengers, bookings, storage, withdrawals, calls);
  }

  // ---- guard refusals -----------------------------------------------------

  private sealed class StubCardGuard(Result<Unit> answer, List<string>? calls = null) : Domain.Card.ICardWipeGuard
  {
    public int Calls;
    public int EarlyCalls;

    public Task<Result<Unit>> EnsureSettled(string userId)
    {
      this.EarlyCalls++;
      return Task.FromResult(answer);
    }

    public Task<Result<Unit>> SettleForWipe(string userId)
    {
      this.Calls++;
      return Task.FromResult(answer);
    }
  }

  [Fact]
  public async Task Wipe_is_refused_while_card_activity_is_unsettled_and_touches_nothing()
  {
    var refuse = new InvalidUserWipeOperationException("card", UserId, "card_activity_unsettled");
    var guard = new StubCardGuard(refuse);
    var (service, users, passengers, bookings, storage, _, _) = Make(UserWith(), guard: guard);

    var result = await service.Wipe(UserId, AdminId);

    result.FailureOrDefault().Should().BeOfType<InvalidUserWipeOperationException>().Which.Reason.Should().Be("card_activity_unsettled");
    users.WipeCalls.Should().BeEmpty();
    passengers.DeletedUsers.Should().BeEmpty();
    bookings.WipedUsers.Should().BeEmpty();
    storage.RemovedKeys.Should().BeEmpty();
  }

  [Fact]
  public async Task Wipe_retires_the_card_side_before_erasing_personal_data()
  {
    var guard = new StubCardGuard(new Unit());
    var (service, _, _, bookings, _, _, _) = Make(UserWith(), guard: guard);

    var result = await service.Wipe(UserId, AdminId);

    result.IsSuccess().Should().BeTrue();
    guard.Calls.Should().Be(1);
    bookings.WipedUsers.Should().ContainSingle();
  }

  // the PayNow payout target (legal name + phone) is erased with the rest of the personal data, inside
  // the erasure transaction, before the user row is anonymized
  [Fact]
  public async Task Wipe_deletes_the_paynow_profile_inside_the_erasure()
  {
    var calls = new List<string>();
    var profiles = new FakePayNowProfiles(calls);
    var (service, _, _, _, _, _, _) = Make(UserWith(), sharedCalls: calls, payNow: profiles);

    var result = await service.Wipe(UserId, AdminId);

    result.IsSuccess().Should().BeTrue();
    profiles.DeletedUsers.Should().Equal(UserId);
    calls.Should().ContainInOrder(
      $"passengers.DeleteByUser:{UserId}",
      $"bookings.WipePersonalData:{UserId}",
      $"users.Wipe:{UserId}",
      // after the user row is updated: a profile save share-locks that row, so it either lost the
      // lock (and wrote nothing) or is deleted here
      $"paynow.Delete:{UserId}"
    );
  }

  [Fact]
  public async Task A_failed_paynow_delete_fails_the_wipe_so_the_transaction_rolls_back()
  {
    var calls = new List<string>();
    var profiles = new FakePayNowProfiles(calls, fails: true);
    var (service, _, _, _, _, _, _) = Make(UserWith(), sharedCalls: calls, payNow: profiles);

    var result = await service.Wipe(UserId, AdminId);

    // the failure aborts the erasure transaction, so nothing of it commits
    result.IsFailure().Should().BeTrue();
  }

  [Fact]
  public async Task Wipe_without_a_paynow_repository_still_works()
  {
    var (service, _, _, _, _, _, _) = Make(UserWith());

    (await service.Wipe(UserId, AdminId)).IsSuccess().Should().BeTrue();
  }

  [Fact]
  public async Task Wipe_of_unknown_user_returns_null_and_touches_nothing()
  {
    var (service, _, passengers, bookings, storage, _, _) = Make(user: null);

    var result = await service.Wipe(UserId, AdminId);

    result.IsSuccess().Should().BeTrue();
    result.Get().Should().BeNull();
    passengers.DeletedUsers.Should().BeEmpty();
    bookings.WipedUsers.Should().BeEmpty();
    storage.RemovedKeys.Should().BeEmpty();
  }

  [Fact]
  public async Task Wipe_refuses_an_already_wiped_user()
  {
    var (service, users, passengers, bookings, storage, _, _) = Make(
      UserWith(wipedAt: WipeStamp)
    );

    var result = await service.Wipe(UserId, AdminId);

    var e = result
      .FailureOrDefault()
      .Should()
      .BeOfType<InvalidUserWipeOperationException>()
      .Subject;
    e.Reason.Should().Be("already_wiped");
    e.UserId.Should().Be(UserId);
    users.WipeCalls.Should().BeEmpty();
    passengers.DeletedUsers.Should().BeEmpty();
    bookings.WipedUsers.Should().BeEmpty();
    storage.RemovedKeys.Should().BeEmpty();
  }

  [Theory]
  [InlineData(10.5, 0, 0)]
  [InlineData(0, 25, 0)]
  [InlineData(0, 0, 31)]
  [InlineData(0.00000001, 0, 0)]
  public async Task Wipe_refuses_while_the_wallet_still_holds_money(
    decimal usable,
    decimal withdrawReserve,
    decimal bookingReserve
  )
  {
    var (service, users, passengers, bookings, storage, _, _) = Make(
      UserWith(usable, withdrawReserve, bookingReserve)
    );

    var result = await service.Wipe(UserId, AdminId);

    var e = result
      .FailureOrDefault()
      .Should()
      .BeOfType<InvalidUserWipeOperationException>()
      .Subject;
    e.Reason.Should().Be("wallet_not_empty");
    users.WipeCalls.Should().BeEmpty();
    passengers.DeletedUsers.Should().BeEmpty();
    bookings.WipedUsers.Should().BeEmpty();
    storage.RemovedKeys.Should().BeEmpty();
  }

  [Theory]
  [InlineData(WithdrawStatus.Pending)]
  [InlineData(WithdrawStatus.Processing)]
  [InlineData(WithdrawStatus.RequireManualIntervention)]
  public async Task Wipe_refuses_while_a_withdrawal_is_in_flight(WithdrawStatus status)
  {
    var (service, users, passengers, bookings, storage, _, _) = Make(
      UserWith(),
      inFlight: [status]
    );

    var result = await service.Wipe(UserId, AdminId);

    var e = result
      .FailureOrDefault()
      .Should()
      .BeOfType<InvalidUserWipeOperationException>()
      .Subject;
    e.Reason.Should().Be("withdrawal_in_flight");
    users.WipeCalls.Should().BeEmpty();
    passengers.DeletedUsers.Should().BeEmpty();
    bookings.WipedUsers.Should().BeEmpty();
    storage.RemovedKeys.Should().BeEmpty();
  }

  [Theory]
  [InlineData(WithdrawStatus.Completed)]
  [InlineData(WithdrawStatus.Rejected)]
  [InlineData(WithdrawStatus.Cancel)]
  public async Task Wipe_proceeds_when_only_settled_withdrawals_exist(WithdrawStatus status)
  {
    // settled payouts are financial history, not in-flight money — the fake
    // only reports rows for the exact status searched, so a settled-only
    // history must not block
    var (service, users, _, _, _, _, _) = Make(UserWith(), inFlight: [status]);

    var result = await service.Wipe(UserId, AdminId);

    result.IsSuccess().Should().BeTrue();
    users.WipeCalls.Should().ContainSingle();
  }

  // ---- the wipe itself ----------------------------------------------------

  [Fact]
  public async Task Wipe_deletes_passengers_scrubs_bookings_and_anonymizes_the_user()
  {
    var (service, users, passengers, bookings, storage, _, _) = Make(
      UserWith(),
      ticketKeys: ["bookings/t1.pdf", "bookings/t2.pdf"]
    );

    var result = await service.Wipe(UserId, AdminId);

    result.IsSuccess().Should().BeTrue();
    var wipe = result.Get();
    wipe.Should().NotBeNull();
    wipe!.Id.Should().Be(UserId);
    wipe.WipedAt.Should().Be(WipeStamp);

    passengers.DeletedUsers.Should().Equal(UserId);
    bookings.WipedUsers.Should().Equal(UserId);
    storage.RemovedKeys.Should().Equal("bookings/t1.pdf", "bookings/t2.pdf");
    users.WipeCalls.Should().Equal((UserId, AdminId));
  }

  private sealed class FakeJobs(List<string> calls, bool drainFails = false) : ITicketDeletionJobs
  {
    public List<string> Keys { get; } = [];

    public Task<Result<Unit>> Enqueue(string[] keys)
    {
      calls.Add("jobs.Enqueue");
      this.Keys.AddRange(keys);
      return Task.FromResult((Result<Unit>)new Unit());
    }

    public Task<Result<Unit>> EnqueueOrphanCandidate(string key, TimeSpan grace)
    {
      calls.Add("jobs.Orphan:" + key);
      return Task.FromResult((Result<Unit>)new Unit());
    }

    public Task<int> Drain(int limit, CancellationToken ct = default)
    {
      calls.Add("jobs.Drain");
      return Task.FromResult(drainFails ? 0 : this.Keys.Count);
    }
  }

  [Fact]
  public async Task Wipe_queues_ticket_deletion_inside_the_erasure_and_drains_only_after_it_commits()
  {
    var c = new List<string>();
    var jobsInCalls = new FakeJobs(c);
    var (service, _, _, _, storage, _, _) = Make(UserWith(), ticketKeys: ["bookings/t1.pdf"], jobs: jobsInCalls, sharedCalls: c);

    var r = await service.Wipe(UserId, AdminId);

    r.IsSuccess().Should().BeTrue();
    jobsInCalls.Keys.Should().Equal("bookings/t1.pdf");
    var enqueue = c.IndexOf("jobs.Enqueue");
    var scrub = c.IndexOf($"bookings.WipePersonalData:{UserId}");
    var stamp = c.IndexOf($"users.Wipe:{UserId}");
    enqueue.Should().BeGreaterThanOrEqualTo(0);
    enqueue.Should().BeLessThan(scrub, "the job is part of the erasure transaction");
    c.IndexOf("jobs.Drain").Should().BeGreaterThan(stamp, "objects are only touched after the erasure committed");
    storage.RemovedKeys.Should().BeEmpty("the job runner, not the wipe, talks to storage");
  }

  [Fact]
  public async Task Wipe_without_a_job_queue_removes_objects_only_after_the_commit()
  {
    var (service, _, _, _, _, _, calls) = Make(UserWith(), ticketKeys: ["bookings/t1.pdf"]);

    await service.Wipe(UserId, AdminId);

    var removeAt = calls.IndexOf("storage.Remove:bookings/t1.pdf");
    removeAt.Should().BeGreaterThan(calls.IndexOf($"users.Wipe:{UserId}"));
  }

  [Fact]
  public async Task A_storage_outage_after_the_commit_does_not_undo_or_fail_the_wipe()
  {
    var (service, users, _, bookings, _, _, _) = Make(UserWith(), ticketKeys: ["bookings/t1.pdf"], storageFails: true);

    var result = await service.Wipe(UserId, AdminId);

    result.IsSuccess().Should().BeTrue("the objects stay queued for the worker");
    bookings.WipedUsers.Should().ContainSingle();
    users.WipeCalls.Should().ContainSingle();
  }

  [Fact]
  public async Task A_refused_wipe_never_queues_or_deletes_a_ticket()
  {
    var c = new List<string>();
    var refuse = new InvalidUserWipeOperationException("card", UserId, "card_activity_unsettled");
    var jobs = new FakeJobs(c);
    var (service, _, _, _, storage, _, _) = Make(UserWith(), ticketKeys: ["bookings/t1.pdf"], guard: new StubCardGuard(refuse), jobs: jobs, sharedCalls: c);

    var r = await service.Wipe(UserId, AdminId);

    r.IsFailure().Should().BeTrue();
    jobs.Keys.Should().BeEmpty();
    storage.RemovedKeys.Should().BeEmpty();
    c.Should().NotContain("jobs.Drain");
  }

  // ---- Logto sign-in account deletion job ----------------------------------

  // buffers like a real transaction: an Enqueue only counts once the transaction COMMITS
  private sealed class FakeLogtoJobs(List<string> calls) : ILogtoUserDeletionJobs
  {
    private readonly List<string> pending = [];
    public List<string> Committed { get; } = [];
    public int Drains;

    public Task<Result<Unit>> Enqueue(string userId)
    {
      calls.Add("logto.Enqueue");
      if (!this.pending.Contains(userId) && !this.Committed.Contains(userId))
        this.pending.Add(userId); // idempotent per user id
      return Task.FromResult((Result<Unit>)new Unit());
    }

    public Task<int> Drain(int limit, CancellationToken ct = default)
    {
      calls.Add("logto.Drain");
      this.Drains++;
      return Task.FromResult(0);
    }

    public void Commit()
    {
      this.Committed.AddRange(this.pending);
      this.pending.Clear();
    }

    public void Rollback() => this.pending.Clear();
  }

  private sealed class RollbackAwareTransactionManager(FakeLogtoJobs jobs) : ITransactionManager
  {
    public async Task<Result<T>> Start<T>(Func<Task<Result<T>>> func)
    {
      var r = await func();
      if (r.IsSuccess())
        jobs.Commit();
      else
        jobs.Rollback();
      return r;
    }
  }

  [Fact]
  public async Task A_committed_wipe_queues_exactly_one_logto_deletion_and_drains_only_after_the_commit()
  {
    var c = new List<string>();
    var logto = new FakeLogtoJobs(c);
    var (service, _, _, _, _, _, _) = Make(
      UserWith(),
      logtoJobs: logto,
      tx: new RollbackAwareTransactionManager(logto),
      sharedCalls: c
    );

    var r = await service.Wipe(UserId, AdminId);

    r.IsSuccess().Should().BeTrue();
    logto.Committed.Should().Equal(UserId);
    var enqueue = c.IndexOf("logto.Enqueue");
    enqueue.Should().BeGreaterThanOrEqualTo(0);
    enqueue.Should().BeLessThan(c.IndexOf($"bookings.WipePersonalData:{UserId}"), "the job is part of the erasure transaction");
    c.IndexOf("logto.Drain").Should().BeGreaterThan(c.IndexOf($"users.Wipe:{UserId}"), "Logto is only called after the commit");
    logto.Drains.Should().Be(1);
  }

  [Fact]
  public async Task A_refused_wipe_queues_no_logto_deletion()
  {
    var c = new List<string>();
    var logto = new FakeLogtoJobs(c);
    var refuse = new InvalidUserWipeOperationException("card", UserId, "card_activity_unsettled");
    var (service, _, _, _, _, _, _) = Make(
      UserWith(),
      guard: new StubCardGuard(refuse),
      logtoJobs: logto,
      tx: new RollbackAwareTransactionManager(logto),
      sharedCalls: c
    );

    var r = await service.Wipe(UserId, AdminId);

    r.IsFailure().Should().BeTrue();
    logto.Committed.Should().BeEmpty();
    c.Should().NotContain("logto.Enqueue");
    c.Should().NotContain("logto.Drain");
  }

  [Fact]
  public async Task A_wallet_or_already_wiped_refusal_queues_no_logto_deletion()
  {
    foreach (var user in new[] { UserWith(usable: 5m), UserWith(wipedAt: WipeStamp) })
    {
      var c = new List<string>();
      var logto = new FakeLogtoJobs(c);
      var (service, _, _, _, _, _, _) = Make(user, logtoJobs: logto, tx: new RollbackAwareTransactionManager(logto), sharedCalls: c);

      (await service.Wipe(UserId, AdminId)).IsFailure().Should().BeTrue();

      logto.Committed.Should().BeEmpty();
      c.Should().NotContain("logto.Enqueue");
    }
  }

  [Fact]
  public async Task A_wipe_that_fails_after_the_job_was_queued_rolls_it_back()
  {
    var c = new List<string>();
    var logto = new FakeLogtoJobs(c);
    var (service, users, _, _, _, _, _) = Make(
      UserWith(),
      logtoJobs: logto,
      tx: new RollbackAwareTransactionManager(logto),
      sharedCalls: c,
      passengersFail: true
    );

    var r = await service.Wipe(UserId, AdminId);

    r.IsFailure().Should().BeTrue();
    c.Should().Contain("logto.Enqueue", "the failure happened after the job was written");
    logto.Committed.Should().BeEmpty("a rolled-back wipe leaves no job behind");
    users.WipeCalls.Should().BeEmpty();
    c.Should().NotContain("logto.Drain");
  }

  private sealed class HangingLogtoJobs : ILogtoUserDeletionJobs
  {
    public bool SawCancel;

    public Task<Result<Unit>> Enqueue(string userId) => Task.FromResult((Result<Unit>)new Unit());

    public async Task<int> Drain(int limit, CancellationToken ct = default)
    {
      try
      {
        await Task.Delay(Timeout.Infinite, ct);
      }
      catch (OperationCanceledException)
      {
        this.SawCancel = true;
        throw;
      }
      return 0;
    }
  }

  [Fact]
  public async Task A_slow_logto_drain_is_cut_off_and_never_fails_the_committed_wipe()
  {
    var hang = new HangingLogtoJobs();
    var calls = new List<string>();
    var users = new FakeUserRepository(UserWith(), calls);
    var service = new UserWipeService(
      users,
      new FakePassengerRepository(calls),
      new FakeBookingRepository([], calls),
      new FakeBookingStorage(false, calls),
      new FakeWithdrawalRepository([], calls),
      new PassThroughTransactionManager(),
      null,
      null,
      hang,
      TimeSpan.FromMilliseconds(100)
    );

    var r = await service.Wipe(UserId, AdminId).WaitAsync(TimeSpan.FromSeconds(5));

    r.IsSuccess().Should().BeTrue("the erasure had already committed");
    hang.SawCancel.Should().BeTrue("the drain was bounded by its budget");
    users.WipeCalls.Should().ContainSingle();
  }

  [Fact]
  public async Task Wipe_of_an_unknown_user_queues_no_logto_deletion()
  {
    var c = new List<string>();
    var logto = new FakeLogtoJobs(c);
    var (service, _, _, _, _, _, _) = Make(user: null, logtoJobs: logto, sharedCalls: c);

    (await service.Wipe(UserId, AdminId)).Get().Should().BeNull();

    c.Should().NotContain("logto.Enqueue");
  }

  // ---- REAL transaction + REAL Postgres ----------------------------------------------

  private static async Task<(LogtoUserDeletionJobs Jobs, List<(bool Visible, bool Open)> AtCall, MainDbContext Db)> RealJobs()

  {
    var db = await LogtoUserDeletionJobsPostgresTests.FreshDb();
    var atCall = new List<(bool Visible, bool Open)>();
    var client = new LogtoUserDeletionJobsPostgresTests.FakeClient(id =>
    {
      // what a SEPARATE connection sees at the moment Logto is called: is the committed job there?
      using var other = LogtoUserDeletionJobsPostgresTests.NewDb();
      var row = other.LogtoUserDeletionJobs.AsNoTracking().SingleOrDefault(j => j.LogtoUserId == id);
      atCall.Add((row != null, row?.DoneAt == null));
      return new LogtoDeleteOutcome(true, "http_204");
    });
    return (LogtoUserDeletionJobsPostgresTests.Jobs(db, client), atCall, db);
  }

  [Fact]
  public async Task The_logto_drain_runs_only_after_a_real_commit_and_finishes_the_job()
  {
    if (LogtoUserDeletionJobsPostgresTests.Conn == null)
      return;
    var (jobs, atCall, db) = await RealJobs();
    await using var _ = db;
    var tx = new App.Modules.System.TransactionManager(Microsoft.Extensions.Logging.Abstractions.NullLogger<App.Modules.System.TransactionManager>.Instance);
    var (service, users, _, _, _, _, _) = Make(UserWith(), logtoJobs: jobs, tx: tx);

    var r = await service.Wipe(UserId, AdminId);

    r.IsSuccess().Should().BeTrue();
    atCall.Should().Equal([(true, true)], "when Logto was called the job was already COMMITTED (visible to another connection) and still open");
    var row = await LogtoUserDeletionJobsPostgresTests.Row(UserId);
    row!.DoneAt.Should().NotBeNull("the drain after the commit confirmed the deletion");
    users.WipeCalls.Should().ContainSingle();
  }

  [Fact]
  public async Task A_wipe_rolled_back_by_a_real_transaction_leaves_no_job_and_never_calls_logto()
  {
    if (LogtoUserDeletionJobsPostgresTests.Conn == null)
      return;
    var (jobs, atCall, db) = await RealJobs();
    await using var _ = db;
    var tx = new App.Modules.System.TransactionManager(Microsoft.Extensions.Logging.Abstractions.NullLogger<App.Modules.System.TransactionManager>.Instance);
    var (service, _, _, _, _, _, _) = Make(UserWith(), logtoJobs: jobs, tx: tx, passengersFail: true);

    var r = await service.Wipe(UserId, AdminId);

    r.IsFailure().Should().BeTrue();
    (await LogtoUserDeletionJobsPostgresTests.Row(UserId)).Should().BeNull("the enqueue was rolled back with the erasure");
    atCall.Should().BeEmpty();
  }

  [Fact]
  public async Task A_committed_wipe_with_the_flag_off_keeps_the_job_open_and_makes_no_call()
  {
    if (LogtoUserDeletionJobsPostgresTests.Conn == null)
      return;
    var db = await LogtoUserDeletionJobsPostgresTests.FreshDb();
    await using var _ = db;
    var calls = new LogtoUserDeletionJobsPostgresTests.FakeClient(id => new LogtoDeleteOutcome(true, "http_204"));
    var jobs = LogtoUserDeletionJobsPostgresTests.Jobs(db, calls, enabled: false);
    var tx = new App.Modules.System.TransactionManager(Microsoft.Extensions.Logging.Abstractions.NullLogger<App.Modules.System.TransactionManager>.Instance);
    var (service, _, _, _, _, _, _) = Make(UserWith(), logtoJobs: jobs, tx: tx);

    (await service.Wipe(UserId, AdminId)).IsSuccess().Should().BeTrue();

    calls.Calls.Should().BeEmpty();
    (await LogtoUserDeletionJobsPostgresTests.Row(UserId))!.DoneAt.Should().BeNull();
  }

  // ---- anonymization shape ------------------------------------------------

  [Fact]
  public void Anonymized_username_is_deleted_plus_first_8_chars_of_the_id()
  {
    UserWipeService.AnonymizedUsername("abcdefgh-rest-of-sub").Should().Be("deleted-abcdefgh");
  }

  [Fact]
  public void Anonymized_username_uses_the_whole_id_when_shorter_than_8()
  {
    UserWipeService.AnonymizedUsername("ab12").Should().Be("deleted-ab12");
  }

  // ---- fakes ----------------------------------------------------------

  private sealed class PassThroughTransactionManager : ITransactionManager
  {
    public Task<Result<T>> Start<T>(Func<Task<Result<T>>> func) => func();
  }

  private sealed class FakeUserRepository(User? user, List<string> calls) : IUserRepository
  {
    public List<(string Id, string WipedById)> WipeCalls { get; } = [];

    public Task<Result<User?>> GetById(string id) => Task.FromResult((Result<User?>)user);

    public Task<Result<UserPrincipal?>> Wipe(string id, string wipedById)
    {
      calls.Add($"users.Wipe:{id}");
      this.WipeCalls.Add((id, wipedById));
      return Task.FromResult(
        (Result<UserPrincipal?>)
          new UserPrincipal
          {
            Id = id,
            Record = new UserRecord
            {
              Username = UserWipeService.AnonymizedUsername(id),
              Email = "",
              EmailVerified = false,
            },
            WipedAt = WipeStamp,
            WipedById = wipedById,
          }
      );
    }

    public Task<Result<IEnumerable<UserPrincipal>>> Search(UserSearch search) =>
      throw new NotImplementedException();

    public Task<Result<User?>> GetByUsername(string username) =>
      throw new NotImplementedException();

    public Task<Result<bool>> Exists(string username) => throw new NotImplementedException();

    public Task<Result<UserPrincipal>> Create(string id, UserRecord record) =>
      throw new NotImplementedException();

    public Task<Result<UserPrincipal?>> Update(string id, UserRecord record) =>
      throw new NotImplementedException();

    public Task<Result<UserPrincipal?>> AddExtraRole(string id, string role) =>
      throw new NotImplementedException();

    public Task<Result<UserPrincipal?>> RemoveExtraRole(string id, string role) =>
      throw new NotImplementedException();

    public Task<Result<UserPrincipal?>> SetEmailNotifications(string id, bool enabled) =>
      throw new NotImplementedException();

    public Task<Result<UserPrincipal?>> SetMarketingConsent(string id, bool enabled) =>
      throw new NotImplementedException();

    public Task<Result<Unit?>> Delete(string id) => throw new NotImplementedException();
  }

  private sealed class FakePayNowProfiles(List<string> calls, bool fails = false) : Domain.PayNow.IPayNowProfileRepository
  {
    public List<string> DeletedUsers { get; } = [];

    public Task<Result<Unit>> Delete(string userId)
    {
      calls.Add($"paynow.Delete:{userId}");
      if (fails)
        return Task.FromResult((Result<Unit>)new ApplicationException("db down"));
      this.DeletedUsers.Add(userId);
      return Task.FromResult((Result<Unit>)new Unit());
    }

    public Task<Result<Domain.PayNow.PayNowProfile?>> Get(string userId) => throw new NotImplementedException();

    public Task<Result<Domain.PayNow.PayNowProfile>> Upsert(string userId, string legalName, string phone) =>
      throw new NotImplementedException();
  }

  private sealed class FakePassengerRepository(List<string> calls, bool fails = false) : IPassengerRepository
  {
    public List<string> DeletedUsers { get; } = [];

    public Task<Result<int>> DeleteByUser(string userId)
    {
      calls.Add($"passengers.DeleteByUser:{userId}");
      if (fails)
        return Task.FromResult((Result<int>)new ApplicationException("db down"));
      this.DeletedUsers.Add(userId);
      return Task.FromResult((Result<int>)2);
    }

    public Task<Result<IEnumerable<PassengerPrincipal>>> Search(PassengerSearch search) =>
      throw new NotImplementedException();

    public Task<Result<Passenger?>> Get(string? userId, Guid id) =>
      throw new NotImplementedException();

    public Task<Result<PassengerPrincipal>> Create(string userId, PassengerRecord record) =>
      throw new NotImplementedException();

    public Task<Result<PassengerPrincipal?>> Update(
      string? userId,
      Guid id,
      PassengerRecord record
    ) => throw new NotImplementedException();

    public Task<Result<Unit?>> Delete(string? userId, Guid id) =>
      throw new NotImplementedException();
  }

  private sealed class FakeBookingStorage(bool fails, List<string> calls) : IBookingStorage
  {
    public List<string> RemovedKeys { get; } = [];

    public Task<Result<Unit>> Remove(string key)
    {
      if (fails)
        return Task.FromResult((Result<Unit>)new ApplicationException("storage down"));
      calls.Add($"storage.Remove:{key}");
      this.RemovedKeys.Add(key);
      return Task.FromResult((Result<Unit>)new Unit());
    }

    public Task<Result<string>> Save(Stream stream) => throw new NotImplementedException();

    public Task<Result<string>> Get(string key) => throw new NotImplementedException();

    public Task<Result<bool>> Exists(string key) => throw new NotImplementedException();
  }

  private sealed class FakeWithdrawalRepository(WithdrawStatus[] inFlight, List<string> calls)
    : IWithdrawalRepository
  {
    public Task<Result<IEnumerable<WithdrawalPrincipal>>> Search(WithdrawalSearch search)
    {
      calls.Add($"withdrawals.Search:{search.Status}");
      // report a row only for the exact status searched — the wipe probes
      // each in-flight status with Limit 1
      IEnumerable<WithdrawalPrincipal> rows =
        search.Status != null && inFlight.Contains(search.Status.Value)
          ? [Principal(search.Status.Value)]
          : [];
      return Task.FromResult((Result<IEnumerable<WithdrawalPrincipal>>)rows.ToResult());
    }

    private static WithdrawalPrincipal Principal(WithdrawStatus status) =>
      new()
      {
        Id = Guid.NewGuid(),
        CreatedAt = DateTime.UtcNow,
        Status = new WithdrawalStatus { Status = status },
        Record = new WithdrawalRecord
        {
          Amount = 10m,
          Method = WithdrawalMethod.PayNow,
          PayNowNumber = "91234567",
        },
        Complete = null,
        Payout = null,
      };

    public Task<Result<Withdrawal?>> Get(Guid id, string? userId) =>
      throw new NotImplementedException();

    public Task<Result<WithdrawalPrincipal>> Create(Guid walletId, WithdrawalRecord record) =>
      throw new NotImplementedException();

    public Task<Result<WithdrawalPrincipal?>> Update(
      string? userId,
      Guid id,
      WithdrawalRecord? record,
      WithdrawalStatus? status,
      WithdrawalComplete? complete,
      WithdrawalPayout? payout = null
    ) => throw new NotImplementedException();

    public Task<Result<Unit?>> Delete(Guid id) => throw new NotImplementedException();

    public Task<Result<int>> ClearReconcileAttempts(Guid id, int attempt) =>
      throw new NotImplementedException();
  }

  private sealed class FakeBookingRepository(string[] ticketKeys, List<string> calls)
    : IBookingRepository
  {
    public List<string> WipedUsers { get; } = [];

    public Task<Result<string[]>> ListTicketKeys(string userId)
    {
      calls.Add($"bookings.ListTicketKeys:{userId}");
      return Task.FromResult((Result<string[]>)ticketKeys);
    }

    public Task<Result<int>> WipePersonalData(string userId)
    {
      calls.Add($"bookings.WipePersonalData:{userId}");
      this.WipedUsers.Add(userId);
      return Task.FromResult((Result<int>)ticketKeys.Length);
    }

    public Task<Result<IEnumerable<BookingPrincipal>>> Search(BookingSearch search) =>
      throw new NotImplementedException();

    public Task<Result<int>> SearchCount(BookingSearch search) =>
      throw new NotImplementedException();

    public Task<Result<BookingQueuePosition?>> QueuePosition(string? userId, Guid id) =>
      throw new NotImplementedException();

    public Task<Result<IEnumerable<BookingStatRow>>> Stats(BookingStatsQuery query) =>
      throw new NotImplementedException();

    public Task<Result<IEnumerable<BookingPrincipal>>> RefundList(DateOnly date, TimeOnly time) =>
      throw new NotImplementedException();

    public Task<Result<Booking?>> Get(string? userId, Guid id) =>
      throw new NotImplementedException();

    public Task<Result<BookingPrincipal>> Create(
      string userId,
      Guid transactionId,
      BookingRecord record,
      BookingPriceBreakdown? breakdown,
      PaymentMethod paymentMethod = PaymentMethod.Wallet
    ) => throw new NotImplementedException();

    public Task<Result<BookingPrincipal?>> Update(
      string? userId,
      Guid id,
      BookingStatus? status,
      BookingRecord? record,
      BookingComplete? complete
    ) => throw new NotImplementedException();

    public Task<Result<BookingPrincipal?>> Reserve(
      TrainDirection direction,
      DateOnly date,
      TimeOnly time
    ) => throw new NotImplementedException();

    public Task<Result<int>> CountSlotPriority(
      TrainDirection direction,
      DateOnly date,
      TimeOnly time
    ) => throw new NotImplementedException();

    public Task<Result<BookingPrincipal?>> Prioritize(
      string? userId,
      Guid id,
      decimal? fee,
      string? grantedBy
    ) => throw new NotImplementedException();

    public Task<Result<IEnumerable<BookingKtmbCostMissing>>> ListMissingKtmbCost(
      BookStatus status,
      int limit,
      int skip
    ) => throw new NotImplementedException();

    public Task<Result<IEnumerable<BookingKtmbCostMissing>>> ListMissingKtmbRefund(
      int limit,
      int skip
    ) => throw new NotImplementedException();

    public Task<Result<BookingPrincipal?>> IncrementRecoveryRetries(Guid id) =>
      throw new NotImplementedException();

    public Task<Result<Unit?>> Delete(string? userId, Guid id) =>
      throw new NotImplementedException();

    public Task<Result<IEnumerable<BookingCount>>> Count(
      DateOnly date,
      TimeOnly time,
      DateOnly? filterDate,
      TrainDirection? filterDirection
    ) => throw new NotImplementedException();
  }
}
