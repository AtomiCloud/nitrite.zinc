using System.Transactions;
using App.Error.V1;
using App.Modules.Wallets.Data;
using App.StartUp.Database;
using App.Utility;
using CSharp_Result;
using Domain.Booking;
using Domain.User;
using EntityFramework.Exceptions.Common;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace App.Modules.Users.Data;

public class UserRepository(MainDbContext db, ILogger<UserRepository> logger) : IUserRepository
{
  public async Task<Result<IEnumerable<UserPrincipal>>> Search(UserSearch search)
  {
    try
    {
      logger.LogInformation(
        "Searching for User (id filter: {HasId}, username filter: {HasUsername}, email filter: {HasEmail})",
        !string.IsNullOrWhiteSpace(search.Id),
        !string.IsNullOrWhiteSpace(search.Username),
        !string.IsNullOrEmpty(search.Email)
      );

      var query = db.Users.AsQueryable();
      if (!string.IsNullOrWhiteSpace(search.Username))
        query = query.Where(x => EF.Functions.ILike(x.Username, $"%{search.Username}%"));
      if (!string.IsNullOrWhiteSpace(search.Id))
        query = query.Where(x => EF.Functions.ILike(x.Id, $"%{search.Id}%"));
      if (!string.IsNullOrEmpty(search.Email))
        query = query.Where(x => x.Email != null && EF.Functions.ILike(x.Email, $"%{search.Email}%"));

      var result = await query.Skip(search.Skip).Take(search.Limit).ToArrayAsync();

      return result.Select(x => x.ToPrincipal()).ToResult();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed search for User");
      return e;
    }
  }

  public async Task<Result<User?>> GetById(string id)
  {
    try
    {
      logger.LogInformation("Retrieving User with Id '{Id}'", id);
      var user = await db.Users.AsNoTracking().Include(x => x.Wallet).Where(x => x.Id == id).FirstOrDefaultAsync();
      return user?.ToDomain();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed retrieving User with Id: {Id}", id);
      throw;
    }
  }

  public async Task<Result<User?>> GetByUsername(string username)
  {
    try
    {
      logger.LogInformation("Retrieving User by username");
      var user = await db
        .Users.Include(x => x.Wallet)
        .Where(x => x.Username == username)
        .FirstOrDefaultAsync();
      return user?.ToDomain();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed retrieving User by username");
      throw;
    }
  }

  public async Task<Result<bool>> Exists(string username)
  {
    try
    {
      return await db.Users.AnyAsync(x => x.Username == username);
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to check username exist");
      throw;
    }
  }

  public async Task<Result<UserPrincipal>> Create(string id, UserRecord record)
  {
    try
    {
      using var scope = new TransactionScope(
        TransactionScopeOption.Required,
        new TransactionOptions { IsolationLevel = IsolationLevel.RepeatableRead },
        TransactionScopeAsyncFlowOption.Enabled
      );

      // Creating user
      logger.LogInformation("Creating User '{Id}'", id);
      var data = record.ToData();
      data.Id = id;
      var r = db.Users.Add(data);
      db.SaveChanges();

      // if (id != "water") throw new Exception();
      // Create Wallet, based on user
      logger.LogInformation("Creating Wallet for user {UserId}", id);
      var walletData = new WalletData
      {
        Usable = 0,
        WithdrawReserve = 0,
        BookingReserve = 0,
        UserId = id,
      };
      db.Wallets.Add(walletData);
      await db.SaveChangesAsync();

      scope.Complete();
      return r.Entity.ToPrincipal();
    }
    catch (UniqueConstraintException e)
    {
      logger.LogError(
        e,
        "Failed to create User due to conflicting with existing record for JWT sub '{Sub}'",
        id
      );

      return new EntityConflict(
        "Failed to create User due to conflicting with existing record",
        typeof(UserPrincipal)
      ).ToException();
    }
    catch (Exception e)
    {
      logger.LogError(
        e,
        "Failed to create User for JWT sub '{Sub}'",
        id
      );
      throw;
    }
  }

  public async Task<Result<UserPrincipal?>> Update(string id, UserRecord v2)
  {
    try
    {
      logger.LogInformation("Updating User '{Id}'", id);

      // ONE transaction for the whole sync (username/roles + the email snapshot): either every
      // column lands or none does. Joins the caller's transaction when there is one (an ambient
      // TransactionScope or an explicit EF transaction on this context); commits only its own.
      await using var tx =
        global::System.Transactions.Transaction.Current == null && db.Database.CurrentTransaction == null
          ? await db.Database.BeginTransactionAsync()
          : null;

      // Take the row lock FIRST, on the LIVE row only. A concurrent wipe (which updates this very row)
      // either commits before this lock is granted - Postgres re-checks WipedAt IS NULL on the locked
      // row, which then no longer matches - or waits for this transaction. So a wiped row is never
      // read as live and nothing is ever written back onto it. A wiped row reads as not-found: this
      // is the frontend token-sync path, and letting it through would repopulate Username/Email/Roles
      // from a still-live Logto session - resurrecting the identity the PDPA wipe erased.
      var locked = await db
        .Users.FromSqlInterpolated($"SELECT * FROM \"Users\" WHERE \"Id\" = {id} AND \"WipedAt\" IS NULL FOR UPDATE")
        .ToListAsync();
      var v1 = locked.FirstOrDefault();
      if (v1 == null)
        return (UserPrincipal?)null;
      // EF identity resolution hands back an ALREADY tracked instance with the values this context
      // read earlier (a reused repository/context), not the row just locked. Re-read it under the
      // lock so the snapshot comparison below sees the database, never a stale copy.
      await db.Entry(v1).ReloadAsync();

      v1.Update(v2);

      // v1 is tracked - change tracking writes ONLY the columns touched. An explicit db.Users.Update()
      // would mark EVERY column Modified, making this token-sync path rewrite ExtraRoles with the
      // stale value it SELECTed, silently clobbering a concurrent admin grant
      if (v2.EmailSnapshotAt is { } at)
        ApplyEmailSnapshot(v1, v2.Email, v2.EmailVerified, at);

      await db.SaveChangesAsync();
      if (tx != null)
        await tx.CommitAsync();

      return v1.ToPrincipal();
    }
    catch (UniqueConstraintException e)
    {
      logger.LogError(
        e,
        "Failed to update User due to conflicting with existing record for JWT sub '{Sub}'",
        id
      );
      return new EntityConflict(
        "Failed to update User due to conflicting with existing record",
        typeof(UserPrincipal)
      ).ToException();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to update User for JWT sub '{Sub}'", id);
      throw;
    }
  }

  // Atomic, order-independent snapshot write on the row-locked user (all three columns as a unit):
  //  - strictly newer iat than the stored one (or none stored): Email + EmailVerified + EmailSnapshotAt;
  //  - SAME iat (second precision) and identical claims: no-op (idempotent replay);
  //  - SAME iat but conflicting claims: fail closed - EmailVerified=false, timestamp kept, until a
  //    strictly newer snapshot arrives;
  //  - older iat: nothing (never rolls the snapshot back).
  private void ApplyEmailSnapshot(UserData v1, string? email, bool? verified, DateTime at)
  {
    if (v1.EmailSnapshotAt == null || v1.EmailSnapshotAt < at)
    {
      v1.Email = email;
      v1.EmailVerified = verified;
      v1.EmailSnapshotAt = at;
    }
    else if (
      v1.EmailSnapshotAt == at
      && v1.EmailVerified != false
      && (v1.Email != email || v1.EmailVerified != verified)
    )
    {
      v1.EmailVerified = false;
      logger.LogWarning("Conflicting email snapshots share iat {At} for User '{Id}': verification cleared", at, v1.Id);
    }
  }

  public async Task<Result<UserPrincipal?>> AddExtraRole(string id, string role)
  {
    try
    {
      logger.LogInformation("Adding extra role '{Role}' to User '{Id}'", role, id);
      var data = await db.Users.Where(x => x.Id == id).FirstOrDefaultAsync();
      if (data == null)
        return (UserPrincipal?)null;

      // idempotent: granting an already-granted role is a no-op
      if (!data.ExtraRoles.Contains(role))
      {
        data.ExtraRoles = [.. data.ExtraRoles, role];
        await db.SaveChangesAsync();
      }

      return data.ToPrincipal();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to add extra role '{Role}' to User '{Id}'", role, id);
      return e;
    }
  }

  public async Task<Result<UserPrincipal?>> SetEmailNotifications(string id, bool enabled)
  {
    try
    {
      logger.LogInformation("Setting booking email notifications to {Enabled} for User '{Id}'", enabled, id);
      var data = await db.Users.Where(x => x.Id == id).FirstOrDefaultAsync();
      // a wiped row is anonymized; treat it as not-found like the token sync
      if (data == null || data.WipedAt != null)
        return (UserPrincipal?)null;

      // tracked entity: only this column is written
      if (data.EmailNotifications != enabled)
      {
        data.EmailNotifications = enabled;
        await db.SaveChangesAsync();
      }

      return data.ToPrincipal();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to set booking email notifications for User '{Id}'", id);
      return e;
    }
  }

  public async Task<Result<UserPrincipal?>> SetMarketingConsent(string id, bool enabled)
  {
    try
    {
      logger.LogInformation("Setting marketing consent to {Enabled} for User '{Id}'", enabled, id);
      var data = await db.Users.Where(x => x.Id == id).FirstOrDefaultAsync();
      // a wiped row is anonymized; treat it as not-found like the token sync
      if (data == null || data.WipedAt != null)
        return (UserPrincipal?)null;

      // idempotent: only a real change is written and re-stamped
      if (ApplyMarketingConsent(data, enabled, DateTime.UtcNow))
        await db.SaveChangesAsync();

      return data.ToPrincipal();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to set marketing consent for User '{Id}'", id);
      return e;
    }
  }

  // pure so the idempotent stamp rule is pinned by unit tests: returns true
  // when the value changed (and stamps MarketingConsentAt), false for a no-op
  public static bool ApplyMarketingConsent(UserData data, bool enabled, DateTime at)
  {
    if (data.MarketingConsent == enabled)
      return false;
    data.MarketingConsent = enabled;
    data.MarketingConsentAt = at;
    return true;
  }

  public async Task<Result<UserPrincipal?>> RemoveExtraRole(string id, string role)
  {
    try
    {
      logger.LogInformation("Removing extra role '{Role}' from User '{Id}'", role, id);
      var data = await db.Users.Where(x => x.Id == id).FirstOrDefaultAsync();
      // an absent role is a not-found, matching the "remove what is not
      // there" 404 contract
      if (data == null || !data.ExtraRoles.Contains(role))
        return (UserPrincipal?)null;

      data.ExtraRoles = data.ExtraRoles.Where(x => x != role).ToArray();
      await db.SaveChangesAsync();

      return data.ToPrincipal();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to remove extra role '{Role}' from User '{Id}'", role, id);
      return e;
    }
  }

  // anonymize in place: the row and id survive for financial FK linkage
  // (wallet, transactions, bookings), the identity does not. Pure so the
  // anonymization shape is pinned by unit tests.
  public static UserData ApplyWipe(UserData data, string wipedById, DateTime wipedAt)
  {
    data.Username = UserWipeService.AnonymizedUsername(data.Id);
    data.Email = "";
    data.EmailVerified = false;
    data.EmailSnapshotAt = null;
    data.Roles = null;
    data.ExtraRoles = [];
    // erasure withdraws consent: nobody markets to an anonymized ghost
    ApplyMarketingConsent(data, false, wipedAt);
    data.WipedAt = wipedAt;
    data.WipedById = wipedById;
    return data;
  }

  public async Task<Result<UserPrincipal?>> Wipe(string id, string wipedById)
  {
    try
    {
      logger.LogInformation("Wiping User '{Id}', acting admin '{WipedById}'", id, wipedById);
      var data = await db.Users.Where(x => x.Id == id).FirstOrDefaultAsync();
      if (data == null)
        return (UserPrincipal?)null;

      ApplyWipe(data, wipedById, DateTime.UtcNow);
      await db.SaveChangesAsync();

      return data.ToPrincipal();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed wiping User '{Id}'", id);
      throw;
    }
  }

  public async Task<Result<Unit?>> Delete(string id)
  {
    try
    {
      logger.LogInformation("Deleting User '{Id}'", id);
      var a = await db.Users.Where(x => x.Id == id).FirstOrDefaultAsync();
      if (a == null)
        return (Unit?)null;

      if (await db.BookingAttemptEvidence.AnyAsync(e => db.Bookings.Any(b => b.Id == e.BookingId && b.UserId == id)))
        return RetainedEvidence();
      // A booking is a money and audit record, so it must not go with a
      // deleted account. The database would still cascade it, so it is
      // refused here.
      if (await db.Bookings.AnyAsync(b => b.UserId == id))
        return UserHasRecords();
      db.Users.Remove(a);
      await db.SaveChangesAsync();
      return new Unit();
    }
    catch (DbUpdateConcurrencyException e) when (IsVanishedAccount(e, id))
    {
      // Another request deleted this account between the read and the DELETE,
      // so nothing was affected. It is gone either way: the same not-found as
      // any other unknown id, not an error.
      db.ChangeTracker.Clear();
      logger.LogInformation("User '{Id}' was already deleted by another request", id);
      return (Unit?)null;
    }
    catch (Exception e) when (IsEvidenceConstraint(e))
    {
      // A booking and its evidence may both commit after the checks above.
      // The FK rolls the deletion back atomically; preserve its append-only
      // history and name the refusal.
      db.ChangeTracker.Clear();
      return RetainedEvidence();
    }
    catch (Exception e) when (ForeignKeyViolation(e) is { } refused)
    {
      // A retained row still points at this account (a booking submission, a
      // party, a withdrawal this user completed, ...). The FK rolls the whole
      // deletion back atomically, so nothing is half-deleted; the wipe is the
      // erasure path that keeps those records.
      db.ChangeTracker.Clear();
      logger.LogWarning("Refused to delete User '{Id}': foreign key '{Constraint}' still references it", id,
        refused.ConstraintName);
      return UserHasRecords();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to delete User record with ID '{Id}", id);
      throw;
    }
  }

  private static BookingSubmitException RetainedEvidence() => MultiSlotBooking.Refuse("feature_protected",
    "This account has retained booking attempt evidence; erase its personal data instead of deleting it");

  // The refusal for an account that owns a booking, or that other retained
  // rows still reference. Public and pure so the text staff read is pinned by
  // unit tests: it names the erasure endpoint to use instead.
  public static BookingSubmitException UserHasRecords() => MultiSlotBooking.Refuse("user_has_records",
    "This account still has records that are kept (such as bookings), so it cannot be deleted. To erase its personal data (PDPA), use POST /api/v1/User/{id}/wipe");

  // A failed save means "already gone" only when the one statement that
  // affected no row was this account's own DELETE. A concurrency failure about
  // anything else is a real error.
  private static bool IsVanishedAccount(DbUpdateConcurrencyException error, string id) =>
    error.Entries is [var only]
    && only.State == EntityState.Deleted
    && only.Entity is UserData { Id: var row }
    && row == id;

  private static bool IsEvidenceConstraint(Exception error) =>
    ForeignKeyViolation(error)?.ConstraintName == "FK_BookingAttemptEvidence_Bookings_BookingId";

  // The foreign key Postgres refused inside a failed save: EF reports it as a
  // ReferenceConstraintException around this PostgresException. Null for every
  // other failure (a unique or check violation, a lost connection, ...): only
  // a real FK violation means "records still reference this row".
  public static PostgresException? ForeignKeyViolation(Exception error)
  {
    for (Exception? e = error; e != null; e = e.InnerException)
      if (e is PostgresException { SqlState: PostgresErrorCodes.ForeignKeyViolation } fk)
        return fk;
    return null;
  }
}
