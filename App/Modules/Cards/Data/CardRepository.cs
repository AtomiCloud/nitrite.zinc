using App.StartUp.Database;
using App.Utility;
using CSharp_Result;
using Domain.Card;
using EntityFramework.Exceptions.Common;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Cards.Data;

public class CardRepository(MainDbContext db, TimeProvider clock, ILogger<CardRepository> logger)
  : ICardRepository
{
  private const byte Pending = (byte)SavedCardStatus.Pending;
  private const byte Active = (byte)SavedCardStatus.Active;
  private const byte Invalid = (byte)SavedCardStatus.Invalid;
  private const byte Removed = (byte)SavedCardStatus.Removed;
  private const byte Failed = (byte)SavedCardStatus.Failed;

  private DateTime Now => clock.GetUtcNow().UtcDateTime;

  // Postgres keeps microseconds, .NET ticks: truncate to ms so a timestamp that
  // went into a signed email token compares equal to the stored one
  private static DateTime Ms(DateTime t) =>
    new(t.Ticks - (t.Ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc);

  public async Task<Result<SavedCard?>> GetCurrent(string userId)
  {
    try
    {
      var r = await db
        .SavedCards.AsNoTracking()
        .Where(x => x.UserId == userId && (x.Status == Active || x.Status == Invalid))
        .FirstOrDefaultAsync();
      return r?.ToDomain();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to read the current card of {UserId}", userId);
      return CardDependency.From(e);
    }
  }

  public async Task<Result<SavedCard?>> GetById(Guid id)
  {
    try
    {
      return (await db.SavedCards.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id))?.ToDomain();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to read card {CardId}", id);
      return CardDependency.From(e);
    }
  }

  public async Task<Result<SavedCard?>> GetByConsentId(string consentId)
  {
    try
    {
      return (
        await db.SavedCards.AsNoTracking().FirstOrDefaultAsync(x => x.ConsentId == consentId)
      )?.ToDomain();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to read the card of consent {ConsentId}", consentId);
      return CardDependency.From(e);
    }
  }

  public async Task<Result<SavedCard?>> GetPendingBySetupRef(string setupRef)
  {
    try
    {
      return (
        await db.SavedCards.AsNoTracking().FirstOrDefaultAsync(x => x.SetupRef == setupRef && x.Status == Pending)
      )?.ToDomain();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to read the pending setup by ref");
      return CardDependency.From(e);
    }
  }

  public async Task<Result<SavedCard?>> GetLatestPending(string userId)
  {
    try
    {
      return (
        await db
          .SavedCards.AsNoTracking()
          .Where(x => x.UserId == userId && x.Status == Pending)
          .OrderByDescending(x => x.CreatedAt)
          .FirstOrDefaultAsync()
      )?.ToDomain();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to read the pending card of {UserId}", userId);
      return CardDependency.From(e);
    }
  }

  public async Task<Result<IReadOnlyList<SavedCard>>> ListSetupsSince(string userId, DateTime since)
  {
    try
    {
      var rows = await db
        .SavedCards.AsNoTracking()
        .Where(x => x.UserId == userId && x.CreatedAt > since)
        .OrderBy(x => x.CreatedAt)
        .ToListAsync();
      return ((IReadOnlyList<SavedCard>)rows.Select(x => x.ToDomain()).ToList()).ToResult();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to count card setups of {UserId}", userId);
      return CardDependency.From(e);
    }
  }

  public async Task<Result<bool>> UserExists(string userId)
  {
    try
    {
      return await db.Users.AsNoTracking().AnyAsync(x => x.Id == userId && x.WipedAt == null);
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to check the user row of {UserId}", userId);
      return CardDependency.From(e);
    }
  }

  public async Task<Result<string?>> GetCustomerId(string userId)
  {
    try
    {
      return await db
        .PaymentCustomers.AsNoTracking()
        .Where(x => x.UserId == userId)
        .Select(x => x.AirwallexCustomerId)
        .FirstOrDefaultAsync();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to read the payment customer of {UserId}", userId);
      return CardDependency.From(e);
    }
  }

  public async Task<Result<string?>> GetUserIdByCustomer(string customerId)
  {
    try
    {
      return await db
        .PaymentCustomers.AsNoTracking()
        .Where(x => x.AirwallexCustomerId == customerId)
        .Select(x => x.UserId)
        .FirstOrDefaultAsync();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to resolve payment customer {CustomerId}", customerId);
      return CardDependency.From(e);
    }
  }

  public async Task<Result<string>> SaveCustomer(string userId, string customerId)
  {
    try
    {
      db.PaymentCustomers.Add(
        new PaymentCustomerData
        {
          UserId = userId,
          AirwallexCustomerId = customerId,
          CreatedAt = this.Now,
        }
      );
      await db.SaveChangesAsync();
      return customerId;
    }
    catch (UniqueConstraintException)
    {
      // a concurrent setup stored it first: the stored id wins
      db.ChangeTracker.Clear();
      var stored = await db
        .PaymentCustomers.AsNoTracking()
        .Where(x => x.UserId == userId)
        .Select(x => x.AirwallexCustomerId)
        .FirstAsync();
      return stored;
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to save the payment customer of {UserId}", userId);
      return CardDependency.From(e);
    }
  }

  // The per-user guard shared with erasure: a no-op UPDATE of the user row that only succeeds for a
  // user who has NOT been wiped. The erasure updates the same row FIRST, so a setup/activation and a
  // wipe can never both commit (the loser is refused or hits a serialization failure), and nothing
  // can be created for, or activated on, a wiped account.
  private async Task<bool> TouchLiveUser(string userId) =>
    await db.Database.ExecuteSqlRawAsync(
      "UPDATE \"Users\" SET \"Id\" = \"Id\" WHERE \"Id\" = {0} AND \"WipedAt\" IS NULL",
      userId
    ) == 1;

  // same row, no wipe predicate: serialises every state change of one user
  private async Task LockUser(string userId) =>
    await db.Database.ExecuteSqlRawAsync("UPDATE \"Users\" SET \"Id\" = \"Id\" WHERE \"Id\" = {0}", userId);

  private static CardOperationException UserGone() =>
    new(CardFailureKind.Conflict, CardCodes.UserUnavailable, "This account is no longer available");

  public async Task<Result<SavedCard?>> TryCreatePending(string userId, DateTime since, int max, string setupRef, string intentId)
  {
    var r = await this.TryReplacePending(userId, since, max, setupRef, intentId);
    return r.IsFailure() ? r.FailureOrDefault()! : ((SavedCard?)r.SuccessOrDefault()?.Created).ToResult();
  }

  public async Task<Result<PendingSetup?>> TryReplacePending(string userId, DateTime since, int max, string setupRef, string intentId)
  {
    try
    {
      await using var tx = await db.Database.BeginTransactionAsync();
      // serialise this user's setups: the quota check and the insert are one unit, so
      // parallel requests can neither bypass the daily limit nor leave two Pending rows
      await db.Database.ExecuteSqlRawAsync(
        "SELECT pg_advisory_xact_lock(hashtextextended({0}, 1))",
        userId
      );
      if (!await this.TouchLiveUser(userId))
        return UserGone();
      var started = await db.SavedCards.CountAsync(x => x.UserId == userId && x.CreatedAt > since);
      if (started >= max)
        return (PendingSetup?)null;
      var now = this.Now;
      // one live setup per user: retire the others, and hand them back (read under the same lock)
      var replaced = await db.SavedCards.Where(x => x.UserId == userId && x.Status == Pending).ToListAsync();
      var before = replaced.Select(x => x.ToDomain()).ToList();
      foreach (var old in replaced)
      {
        old.Status = Failed;
        old.UpdatedAt = now;
      }
      // retire first, insert second: the one-live-setup unique index never sees two Pending rows at once
      await db.SaveChangesAsync();
      var row = new SavedCardData
      {
        Id = Guid.NewGuid(),
        UserId = userId,
        Status = Pending,
        SetupRef = setupRef,
        IntentId = intentId,
        CreatedAt = now,
        UpdatedAt = now,
      };
      db.SavedCards.Add(row);
      await db.SaveChangesAsync();
      await tx.CommitAsync();
      return new PendingSetup(row.ToDomain(), before);
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to create a pending card for {UserId}", userId);
      db.ChangeTracker.Clear();
      return CardDependency.From(e);
    }
  }

  // Makes the Pending setup the current card, in the CALLER's transaction, which already holds the
  // per-user guard. Null when the setup is not Pending any more.
  private async Task<CardActivation?> ClaimAndActivate(SavedCardData card, VerifiedCard v)
  {
    var cardId = card.Id;
    var userId = card.UserId;
    var now = this.Now;
    // free the one-current-card slot first: the partial unique index is checked per statement
    var old = await db
      .SavedCards.AsNoTracking()
      .Where(x => x.UserId == userId && x.Id != cardId && (x.Status == Active || x.Status == Invalid))
      .ToListAsync();
    await db
      .SavedCards.Where(x =>
        x.UserId == userId && x.Id != cardId && (x.Status == Active || x.Status == Invalid)
      )
      .ExecuteUpdateAsync(s =>
        s.SetProperty(x => x.Status, Removed).SetProperty(x => x.UpdatedAt, now)
      );

    // ONE guarded statement claims the setup: of N concurrent activations of
    // the same setup (browser + webhook + retries) exactly one matches
    // Status = Pending; the rest see 0 rows once the winner commits
    var claimed = await db
      .SavedCards.Where(x => x.Id == cardId && x.Status == Pending)
      .ExecuteUpdateAsync(s =>
        s.SetProperty(x => x.Status, Active)
          .SetProperty(x => x.ConsentId, v.ConsentId)
          .SetProperty(x => x.PaymentMethodId, v.PaymentMethodId)
          .SetProperty(x => x.Brand, v.Brand)
          .SetProperty(x => x.Last4, v.Last4)
          .SetProperty(x => x.ExpMonth, v.ExpMonth)
          .SetProperty(x => x.ExpYear, v.ExpYear)
          .SetProperty(x => x.ThreeDsResult, v.ThreeDsResult)
          .SetProperty(x => x.InvalidReason, (string?)null)
          .SetProperty(x => x.InvalidAt, (DateTime?)null)
          .SetProperty(x => x.UpdatedAt, now)
      );
    if (claimed == 0)
      return null;

    foreach (var o in old)
      await this.QueueDisable(o.ConsentId, o.Id);
    var made = await db.SavedCards.AsNoTracking().FirstAsync(x => x.Id == cardId);
    return new CardActivation
    {
      Card = made.ToDomain(),
      Replaced = old.FirstOrDefault()?.ToDomain(),
      Changed = true,
    };
  }

  // queue the gateway revocation in the CURRENT transaction (idempotent per consent)
  private async Task QueueDisable(string? consentId, Guid? cardId)
  {
    if (string.IsNullOrEmpty(consentId))
      return;
    if (await db.ConsentDisableJobs.AnyAsync(j => j.ConsentId == consentId))
      return;
    db.ConsentDisableJobs.Add(
      new ConsentDisableJobData
      {
        Id = Guid.NewGuid(),
        ConsentId = consentId,
        CardId = cardId,
        CreatedAt = this.Now,
      }
    );
    await db.SaveChangesAsync();
  }

  // a consent that belongs to no card (test/maintenance helper; the service decides through ResolveConsent)
  public async Task<Result<Unit>> QueueRevocation(string consentId)
  {
    try
    {
      await this.QueueDisable(consentId, null);
      return new Unit();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to queue the revocation of a stray consent");
      db.ChangeTracker.Clear();
      return CardDependency.From(e);
    }
  }

  public async Task<Result<ConsentResolution>> ResolveConsent(ConsentClaim c)
  {
    try
    {
      await using var tx = await db.Database.BeginTransactionAsync();
      // 1. the per-user guard FIRST (same row the erasure updates first). Everything below is read
      //    AFTER it is held, so no decision rests on a row read before the lock.
      await this.LockUser(c.UserId);
      var live = await db.Users.AsNoTracking().AnyAsync(u => u.Id == c.UserId && u.WipedAt == null);
      if (!live)
      {
        // a wiped (or unknown) account: no card or consent may outlive it
        await this.QueueDisable(c.ConsentId, null);
        await tx.CommitAsync();
        return new ConsentResolution { Outcome = ConsentOutcome.UserGone };
      }

      // 2. the consent ledger: EVERY consent id ever seen for this user is kept (append only), with the
      //    latest gateway verdict. A terminal verdict (disabled / rejected) is sticky: an older VERIFIED
      //    snapshot that arrives later can never undo it.
      var terminalNow = c.Disabled || c.Verdict == ConsentVerdict.Rejected;
      var led = await db.CardConsents.FirstOrDefaultAsync(x => x.ConsentId == c.ConsentId);
      if (led != null && led.UserId != c.UserId)
      {
        await tx.RollbackAsync();
        return Mismatch("This consent belongs to another account");
      }
      var terminalBefore = led?.Terminal ?? false;
      var now = this.Now;
      if (led == null)
      {
        led = new CardConsentData
        {
          ConsentId = c.ConsentId,
          UserId = c.UserId,
          Verdict = (byte)c.Verdict,
          ReadAt = c.ReadAt,
          Terminal = terminalNow,
          SeenAt = now,
        };
        db.CardConsents.Add(led);
      }
      else if (terminalNow)
      {
        led.Terminal = true;
        led.Verdict = (byte)(c.Disabled ? ConsentVerdict.Rejected : c.Verdict);
        if (c.ReadAt > led.ReadAt)
          led.ReadAt = c.ReadAt;
      }
      else if (!led.Terminal && c.ReadAt >= led.ReadAt)
      {
        led.Verdict = (byte)c.Verdict;
        led.ReadAt = c.ReadAt;
      }
      await db.SaveChangesAsync();
      // the effective verdict: a verified snapshot older than a recorded terminal one is dead
      var verdict = terminalBefore && c.Verdict == ConsentVerdict.Verified ? ConsentVerdict.Rejected : c.Verdict;
      var dead = terminalNow || terminalBefore;

      // 3. is this consent already someone's card? (re-read under the lock)
      var holder = await db.SavedCards.AsNoTracking().FirstOrDefaultAsync(x => x.ConsentId == c.ConsentId);
      if (holder != null)
      {
        if (holder.Status is Active or Invalid)
        {
          if (holder.UserId != c.UserId)
          {
            await tx.RollbackAsync();
            return Mismatch("This consent is already attached to another card");
          }
          if (dead)
          {
            var nowMs = Ms(now);
            // the gateway disabled the consent behind our back: the card cannot be charged any more.
            // Invalid (not Removed) pauses its card bookings; the reason makes it unrevivable, also when
            // the card was ALREADY Invalid from a decline (its email link must not bring it back).
            await db
              .SavedCards.Where(x => x.Id == holder.Id && (x.Status == Active || (x.Status == Invalid && x.InvalidReason != CardCodes.ConsentDisabled)))
              .ExecuteUpdateAsync(s =>
                s.SetProperty(x => x.Status, Invalid)
                  .SetProperty(x => x.InvalidReason, CardCodes.ConsentDisabled)
                  .SetProperty(x => x.InvalidAt, x => x.Status == Active ? nowMs : x.InvalidAt)
                  .SetProperty(x => x.UpdatedAt, now)
              );
          }
          var made = await db.SavedCards.AsNoTracking().FirstAsync(x => x.Id == holder.Id);
          // commit (not roll back): the consent ledger row written above must persist
          await tx.CommitAsync();
          return new ConsentResolution
          {
            Outcome = dead ? ConsentOutcome.Disabled : ConsentOutcome.AlreadyActive,
            Card = made.ToDomain(),
          };
        }
        // a Removed/Failed card's consent must not stay live at the gateway
        await this.QueueDisable(c.ConsentId, holder.Id);
        await tx.CommitAsync();
        return new ConsentResolution { Outcome = ConsentOutcome.Revoked };
      }

      // 4. a consent that names no setup (strict mode) is recorded, never acted on: the browser decides.
      //    It is in the ledger above, so an erasure still revokes it.
      if (c.RequireSetupRef && c.SetupId == null && c.SetupRef == null)
      {
        await tx.CommitAsync();
        return new ConsentResolution { Outcome = ConsentOutcome.Recorded };
      }

      // 5. the setup this consent is for, re-read under the lock
      var setups = db.SavedCards.AsNoTracking().Where(x => x.UserId == c.UserId && x.Status == Pending);
      var setup = c.SetupId != null
        ? await db.SavedCards.AsNoTracking().FirstOrDefaultAsync(x => x.Id == c.SetupId && x.UserId == c.UserId && x.Status == Pending)
        : c.SetupRef != null
          ? await setups.FirstOrDefaultAsync(x => x.SetupRef == c.SetupRef)
          : await setups.OrderByDescending(x => x.CreatedAt).FirstOrDefaultAsync();
      if (setup == null && dead && !c.FailSetupOnReject)
      {
        // a dead consent nobody is waiting for: nothing to keep, nothing worth revoking
        await tx.CommitAsync();
        return new ConsentResolution { Outcome = ConsentOutcome.Recorded };
      }
      if (setup == null)
      {
        // not an active card (checked above, under the lock) and no live setup wants it
        await this.QueueDisable(c.ConsentId, null);
        await tx.CommitAsync();
        return new ConsentResolution { Outcome = ConsentOutcome.Revoked };
      }

      var bound = c.BoundTo?.Invoke(setup.ToDomain());
      if (bound != null)
      {
        await tx.RollbackAsync();
        return new ConsentResolution { Outcome = ConsentOutcome.NotBound, Error = bound };
      }
      led.CardId = setup.Id;
      await db.SaveChangesAsync();

      switch (verdict)
      {
        case ConsentVerdict.Pending:
          await tx.CommitAsync();
          return new ConsentResolution { Outcome = ConsentOutcome.Recorded, Card = setup.ToDomain() };
        case ConsentVerdict.Rejected:
          if (!c.FailSetupOnReject)
          {
            await tx.CommitAsync();
            return new ConsentResolution { Outcome = ConsentOutcome.Recorded, Card = setup.ToDomain() };
          }
          await db
            .SavedCards.Where(x => x.Id == setup.Id && x.Status == Pending)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, Failed).SetProperty(x => x.UpdatedAt, now));
          await tx.CommitAsync();
          return new ConsentResolution { Outcome = ConsentOutcome.Rejected, Card = setup.ToDomain() };
      }

      var act = await this.ClaimAndActivate(setup, c.Card ?? throw new InvalidOperationException("verified consent without card")) ?? throw new InvalidOperationException("setup stopped being pending under the lock");
      await tx.CommitAsync();
      return new ConsentResolution
      {
        Outcome = ConsentOutcome.Activated,
        Card = act.Card,
        Replaced = act.Replaced,
      };
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to resolve consent for {UserId}", c.UserId);
      db.ChangeTracker.Clear();
      return CardDependency.From(e);
    }
  }

  private static ConsentResolution Mismatch(string message) =>
    new()
    {
      Outcome = ConsentOutcome.NotBound,
      Error = new CardOperationException(CardFailureKind.Conflict, CardCodes.ConsentMismatch, message),
    };

  // the setup row, read under the user lock (null: not this user's, or the user is gone)
  public async Task<Result<SavedCard?>> GetSetupLocked(string userId, Guid setupId)
  {
    try
    {
      await using var tx = await db.Database.BeginTransactionAsync();
      await this.LockUser(userId);
      var live = await db.Users.AsNoTracking().AnyAsync(u => u.Id == userId && u.WipedAt == null);
      var row = live
        ? await db.SavedCards.AsNoTracking().FirstOrDefaultAsync(x => x.Id == setupId && x.UserId == userId)
        : null;
      await tx.RollbackAsync();
      return row?.ToDomain();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to read card setup {SetupId}", setupId);
      return CardDependency.From(e);
    }
  }

  public async Task<Result<IReadOnlyList<ConsentDisableJob>>> ListDisableJobs(int limit)
  {
    try
    {
      var due = this.Now;
      // due jobs only, longest-waiting first: persistent failures back off and cannot block newer ones
      var rows = await db
        .ConsentDisableJobs.AsNoTracking()
        .Where(j => j.DoneAt == null && (j.NextAttemptAt == null || j.NextAttemptAt <= due))
        .OrderBy(j => j.NextAttemptAt ?? j.CreatedAt)
        .Take(limit)
        .ToListAsync();
      IReadOnlyList<ConsentDisableJob> list = rows.Select(j => new ConsentDisableJob
        {
          Id = j.Id,
          ConsentId = j.ConsentId,
          CardId = j.CardId,
          Attempts = j.Attempts,
        })
        .ToList();
      return list.ToResult();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to list consent revocations");
      return CardDependency.From(e);
    }
  }

  public async Task<Result<Unit>> CompleteDisableJob(Guid id)
  {
    try
    {
      var now = this.Now;
      await db
        .ConsentDisableJobs.Where(j => j.Id == id)
        .ExecuteUpdateAsync(s => s.SetProperty(j => j.DoneAt, now));
      return new Unit();
    }
    catch (Exception e)
    {
      return CardDependency.From(e);
    }
  }

  public async Task<Result<Unit>> FailDisableJob(Guid id, string error)
  {
    try
    {
      var msg = error.Length > 512 ? error[..512] : error;
      var attempts = await db.ConsentDisableJobs.Where(j => j.Id == id).Select(j => j.Attempts).FirstOrDefaultAsync();
      var next = this.Now.AddMinutes(Math.Min(Math.Pow(2, Math.Min(attempts + 1, 10)), 60));
      await db
        .ConsentDisableJobs.Where(j => j.Id == id)
        .ExecuteUpdateAsync(s =>
          s.SetProperty(j => j.Attempts, j => j.Attempts + 1)
            .SetProperty(j => j.LastError, msg)
            .SetProperty(j => j.NextAttemptAt, next)
        );
      return new Unit();
    }
    catch (Exception e)
    {
      return CardDependency.From(e);
    }
  }

  public async Task<Result<SavedCard?>> RemoveCurrent(string userId)
  {
    try
    {
      await using var tx = await db.Database.BeginTransactionAsync();
      await this.LockUser(userId);
      // no-tracking snapshot + guarded UPDATE: never act on a stale tracked row
      var card = await db
        .SavedCards.AsNoTracking()
        .FirstOrDefaultAsync(x => x.UserId == userId && (x.Status == Active || x.Status == Invalid));
      if (card == null)
        return (SavedCard?)null;
      var now = this.Now;
      var n = await db
        .SavedCards.Where(x => x.Id == card.Id && (x.Status == Active || x.Status == Invalid))
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, Removed).SetProperty(x => x.UpdatedAt, now));
      if (n == 0)
        return (SavedCard?)null;
      await this.QueueDisable(card.ConsentId, card.Id);
      await tx.CommitAsync();
      return card.ToDomain();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to remove the card of {UserId}", userId);
      db.ChangeTracker.Clear();
      return CardDependency.From(e);
    }
  }

  public async Task<Result<SavedCard?>> MarkInvalid(Guid cardId, string reason, DateTime at)
  {
    try
    {
      var owner = await db.SavedCards.AsNoTracking().Where(x => x.Id == cardId).Select(x => x.UserId).FirstOrDefaultAsync();
      if (owner == null)
        return (SavedCard?)null;
      // the decline path already runs inside the caller's transaction scope (charge + card flip
      // together); on its own, take a transaction so the user lock covers the update
      await using var tx = global::System.Transactions.Transaction.Current == null
        ? await db.Database.BeginTransactionAsync()
        : null;
      await this.LockUser(owner);
      var when = Ms(at);
      var r = reason.Length > 256 ? reason[..256] : reason;
      var n = await db
        .SavedCards.Where(x => x.Id == cardId && x.Status == Active)
        .ExecuteUpdateAsync(s =>
          s.SetProperty(x => x.Status, Invalid)
            .SetProperty(x => x.InvalidReason, r)
            .SetProperty(x => x.InvalidAt, when)
            .SetProperty(x => x.UpdatedAt, when)
        );
      var row = n == 0 ? null : (await db.SavedCards.AsNoTracking().FirstAsync(x => x.Id == cardId)).ToDomain();
      if (tx != null)
        await tx.CommitAsync();
      return row;
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to mark card {CardId} invalid", cardId);
      return CardDependency.From(e);
    }
  }

  public async Task<Result<SavedCard?>> Reactivate(Guid cardId, DateTime? expectedInvalidAt, int max)
  {
    try
    {
      var owner = await db.SavedCards.AsNoTracking().Where(x => x.Id == cardId).Select(x => x.UserId).FirstOrDefaultAsync();
      if (owner == null)
        return (SavedCard?)null;
      await using var tx = await db.Database.BeginTransactionAsync();
      await this.LockUser(owner);
      var now = this.Now;
      // ONE guarded statement: still Invalid at the same invalidAt (so a token
      // is single-use) and under the per-card limit. Two clicks race here and
      // exactly one wins.
      DateTime? expected = expectedInvalidAt == null ? null : Ms(expectedInvalidAt.Value);
      var n = await db
        .SavedCards.Where(x =>
          x.Id == cardId
          && x.Status == Invalid
          && x.InvalidAt == expected
          && x.Reactivations < max
          && x.InvalidReason != CardCodes.ConsentDisabled
        )
        .ExecuteUpdateAsync(s =>
          s.SetProperty(x => x.Status, Active)
            .SetProperty(x => x.Reactivations, x => x.Reactivations + 1)
            .SetProperty(x => x.InvalidReason, (string?)null)
            .SetProperty(x => x.InvalidAt, (DateTime?)null)
            .SetProperty(x => x.UpdatedAt, now)
        );
      var row = n == 0 ? null : (await db.SavedCards.AsNoTracking().FirstAsync(x => x.Id == cardId)).ToDomain();
      await tx.CommitAsync();
      return row;
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to reactivate card {CardId}", cardId);
      return CardDependency.From(e);
    }
  }
}

public static class CardDataMapper
{
  public static SavedCard ToDomain(this SavedCardData d) =>
    new()
    {
      Id = d.Id,
      UserId = d.UserId,
      Status = (SavedCardStatus)d.Status,
      ConsentId = d.ConsentId,
      PaymentMethodId = d.PaymentMethodId,
      Brand = d.Brand,
      Last4 = d.Last4,
      ExpMonth = d.ExpMonth,
      ExpYear = d.ExpYear,
      ThreeDsResult = d.ThreeDsResult,
      InvalidReason = d.InvalidReason,
      InvalidAt = d.InvalidAt is { } t ? DateTime.SpecifyKind(t, DateTimeKind.Utc) : null,
      Reactivations = d.Reactivations,
      SetupRef = d.SetupRef,
      IntentId = d.IntentId,
      CreatedAt = DateTime.SpecifyKind(d.CreatedAt, DateTimeKind.Utc),
      UpdatedAt = DateTime.SpecifyKind(d.UpdatedAt, DateTimeKind.Utc),
    };
}
