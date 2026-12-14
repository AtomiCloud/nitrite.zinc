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
      return e;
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
      return e;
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
      return e;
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
      return e;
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
      return e;
    }
  }

  public async Task<Result<int>> CountSetupsSince(string userId, DateTime since)
  {
    try
    {
      return await db.SavedCards.CountAsync(x => x.UserId == userId && x.CreatedAt >= since);
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to count card setups of {UserId}", userId);
      return e;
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
      return e;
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
      return e;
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
      return e;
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

  private static CardOperationException UserGone() =>
    new(CardFailureKind.Conflict, CardCodes.UserUnavailable, "This account is no longer available");

  public async Task<Result<SavedCard?>> TryCreatePending(string userId, DateTime since, int max, string setupRef)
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
      var started = await db.SavedCards.CountAsync(x => x.UserId == userId && x.CreatedAt >= since);
      if (started >= max)
        return (SavedCard?)null;
      var now = this.Now;
      // one live setup per user
      await db
        .SavedCards.Where(x => x.UserId == userId && x.Status == Pending)
        .ExecuteUpdateAsync(s =>
          s.SetProperty(x => x.Status, Failed).SetProperty(x => x.UpdatedAt, now)
        );
      var row = new SavedCardData
      {
        Id = Guid.NewGuid(),
        UserId = userId,
        Status = Pending,
        SetupRef = setupRef,
        CreatedAt = now,
        UpdatedAt = now,
      };
      db.SavedCards.Add(row);
      await db.SaveChangesAsync();
      await tx.CommitAsync();
      return row.ToDomain();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to create a pending card for {UserId}", userId);
      db.ChangeTracker.Clear();
      return e;
    }
  }

  private static bool IsUniqueViolation(Exception e) =>
    e is UniqueConstraintException
    || e.GetBaseException() is Npgsql.PostgresException { SqlState: "23505" };

  public async Task<Result<CardActivation>> Activate(Guid cardId, VerifiedCard v)
  {
    try
    {
      return await this.ActivateOnce(cardId, v);
    }
    catch (Exception e) when (IsUniqueViolation(e))
    {
      // the consent is already on another card row, or a sibling activation
      // won the one-current-card slot: whoever committed first made this
      // consent's card current; report that, do not fail the loser
      db.ChangeTracker.Clear();
      var won = await db
        .SavedCards.AsNoTracking()
        .FirstOrDefaultAsync(x => x.ConsentId == v.ConsentId);
      if (won != null)
        return new CardActivation { Card = won.ToDomain(), Changed = false };
      logger.LogError(e, "Card {CardId} could not be activated (unique violation)", cardId);
      return new CardOperationException(
        CardFailureKind.Conflict,
        CardCodes.SetupNotPending,
        "Another card was saved at the same time"
      );
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to activate card {CardId}", cardId);
      db.ChangeTracker.Clear();
      return e;
    }
  }

  private async Task<Result<CardActivation>> ActivateOnce(Guid cardId, VerifiedCard v)
  {
    await using var tx = await db.Database.BeginTransactionAsync();
    var card = await db.SavedCards.AsNoTracking().FirstOrDefaultAsync(x => x.Id == cardId);
    if (card == null)
      return new CardOperationException(
        CardFailureKind.NotFound,
        CardCodes.SetupNotFound,
        "Card setup not found"
      );

    if (card.Status is Active or Invalid && card.ConsentId == v.ConsentId)
      return new CardActivation { Card = card.ToDomain(), Changed = false };
    if (card.Status != Pending)
      return new CardOperationException(
        CardFailureKind.Conflict,
        CardCodes.SetupNotPending,
        "This card setup is no longer pending"
      );

    var now = this.Now;
    var userId = card.UserId;
    if (!await this.TouchLiveUser(userId))
    {
      await tx.RollbackAsync();
      return UserGone();
    }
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
    {
      await tx.RollbackAsync();
      var again = await db.SavedCards.AsNoTracking().FirstAsync(x => x.Id == cardId);
      if (again.Status is Active or Invalid && again.ConsentId == v.ConsentId)
        return new CardActivation { Card = again.ToDomain(), Changed = false };
      return new CardOperationException(
        CardFailureKind.Conflict,
        CardCodes.SetupNotPending,
        "This card setup is no longer pending"
      );
    }

    foreach (var o in old)
      await this.QueueDisable(o.ConsentId, o.Id);
    await tx.CommitAsync();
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

  public async Task<Result<Unit>> RecordPendingConsent(Guid cardId, string consentId)
  {
    try
    {
      var now = this.Now;
      await db
        .SavedCards.Where(x => x.Id == cardId && x.Status == Pending && x.ConsentId == null)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.PendingConsentId, consentId).SetProperty(x => x.UpdatedAt, now));
      return new Unit();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to record the pending consent of card {CardId}", cardId);
      return e;
    }
  }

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
      return e;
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
      return e;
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
      return e;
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
      return e;
    }
  }

  public async Task<Result<Unit>> Fail(Guid cardId)
  {
    try
    {
      var now = this.Now;
      await db
        .SavedCards.Where(x => x.Id == cardId && x.Status == Pending)
        .ExecuteUpdateAsync(s =>
          s.SetProperty(x => x.Status, Failed).SetProperty(x => x.UpdatedAt, now)
        );
      return new Unit();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to fail card setup {CardId}", cardId);
      return e;
    }
  }

  public async Task<Result<SavedCard?>> RemoveCurrent(string userId)
  {
    try
    {
      await using var tx = await db.Database.BeginTransactionAsync();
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
      return e;
    }
  }

  public async Task<Result<SavedCard?>> MarkRemoved(Guid cardId)
  {
    try
    {
      await using var tx = await db.Database.BeginTransactionAsync();
      var now = this.Now;
      var n = await db
        .SavedCards.Where(x => x.Id == cardId && (x.Status == Active || x.Status == Invalid))
        .ExecuteUpdateAsync(s =>
          s.SetProperty(x => x.Status, Removed).SetProperty(x => x.UpdatedAt, now)
        );
      if (n == 0)
        return (SavedCard?)null;
      var row = await db.SavedCards.AsNoTracking().FirstAsync(x => x.Id == cardId);
      await this.QueueDisable(row.ConsentId, row.Id);
      await tx.CommitAsync();
      return row.ToDomain();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to mark card {CardId} removed", cardId);
      return e;
    }
  }

  public async Task<Result<SavedCard?>> MarkInvalid(Guid cardId, string reason, DateTime at)
  {
    try
    {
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
      return n == 0 ? null : (await db.SavedCards.AsNoTracking().FirstAsync(x => x.Id == cardId)).ToDomain();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to mark card {CardId} invalid", cardId);
      return e;
    }
  }

  public async Task<Result<SavedCard?>> Reactivate(Guid cardId, DateTime? expectedInvalidAt, int max)
  {
    try
    {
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
        )
        .ExecuteUpdateAsync(s =>
          s.SetProperty(x => x.Status, Active)
            .SetProperty(x => x.Reactivations, x => x.Reactivations + 1)
            .SetProperty(x => x.InvalidReason, (string?)null)
            .SetProperty(x => x.InvalidAt, (DateTime?)null)
            .SetProperty(x => x.UpdatedAt, now)
        );
      return n == 0 ? null : (await db.SavedCards.AsNoTracking().FirstAsync(x => x.Id == cardId)).ToDomain();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to reactivate card {CardId}", cardId);
      return e;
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
      CreatedAt = DateTime.SpecifyKind(d.CreatedAt, DateTimeKind.Utc),
      UpdatedAt = DateTime.SpecifyKind(d.UpdatedAt, DateTimeKind.Utc),
    };
}
