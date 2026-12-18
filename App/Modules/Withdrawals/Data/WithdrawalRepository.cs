using App.Error.V1;
using App.StartUp.Database;
using App.Utility;
using CSharp_Result;
using Domain;
using Domain.Wallet;
using Domain.Withdrawal;
using EntityFramework.Exceptions.Common;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Withdrawals.Data;

public class WithdrawalRepository(MainDbContext db, ILogger<WithdrawalRepository> logger)
  : IWithdrawalRepository, IWithdrawalExportRepository
{
  public async Task<Result<IEnumerable<WithdrawalPrincipal>>> Search(WithdrawalSearch search)
  {
    try
    {
      logger.LogInformation("Searching for Withdrawal with '{@Search}'", search.ToJson());
      // the wallet is always loaded: its owner decides who may see the PayNow number
      var query = db.Withdrawals.Include(x => x.Wallet).AsQueryable();
      query = this.Filter(query, search);

      var result = await query
        .OrderByDescending(x => x.CreatedAt)
        .Skip(search.Skip)
        .Take(search.Limit)
        .ToArrayAsync();

      return result.Select(x => x.ToPrincipal()).ToResult();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed search for Withdrawal with {@Search}", search.ToJson());
      throw;
    }
  }

  public async Task<Result<IReadOnlyList<Withdrawal>>> SearchExport(
    WithdrawalSearch search,
    int limit,
    WithdrawalExportCursor? cursor = null,
    CancellationToken cancellationToken = default
  )
  {
    try
    {
      logger.LogInformation("Exporting Withdrawals with '{@Search}'", search.ToJson());
      var query = this.Filter(db.Withdrawals.AsNoTracking(), search);
      if (cursor is not null)
        query = query.Where(x =>
          x.CreatedAt > cursor.CreatedAt
          || (x.CreatedAt == cursor.CreatedAt && x.Id.CompareTo(cursor.Id) > 0)
        );

      var result = await query
        .Include(x => x.Wallet)
        .ThenInclude(x => x.User)
        .Include(x => x.Completer)
        .Include(x => x.Refunds)
        // One statement keeps each page and its refund evidence on the same snapshot.
        .OrderBy(x => x.CreatedAt)
        .ThenBy(x => x.Id)
        .Take(limit)
        .ToArrayAsync(cancellationToken);

      return result.Select(x => x.ToDomain()).ToArray();
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed exporting Withdrawals with {@Search}", search.ToJson());
      return e;
    }
  }

  private IQueryable<WithdrawalData> Filter(
    IQueryable<WithdrawalData> query,
    WithdrawalSearch search
  )
  {
    var tz = TimeZoneInfo.FindSystemTimeZoneById("Asia/Singapore");
    if (!string.IsNullOrWhiteSpace(search.UserId))
      query = query.Where(x => search.UserId == x.Wallet.UserId);
    if (search.CompleterId is not null)
      query = query.Where(x => x.CompleterId == search.CompleterId);
    if (search.Id is not null)
      query = query.Where(x => search.Id == x.Id);

    if (search.Min is not null)
      query = query.Where(x => x.Amount >= search.Min);
    if (search.Max is not null)
      query = query.Where(x => x.Amount <= search.Max);

    if (search.Status is not null)
      query = query.Where(x => x.Status == (byte)search.Status);

    if (search.Before != null)
    {
      var dt = search.Before?.ToZonedDateTime(TimeOnly.MaxValue, tz);
      query = query.Where(x => x.CreatedAt <= dt);
    }

    if (search.After != null)
    {
      var dt = search.After?.ToZonedDateTime(TimeOnly.MinValue, tz);
      query = query.Where(x => x.CreatedAt >= dt);
    }

    return query;
  }

  public async Task<Result<Withdrawal?>> Get(Guid id, string? userId)
  {
    try
    {
      logger.LogInformation("Get for withdrawal with {id} by optional user {userId}", id, userId);
      var wallet = await db
        .Withdrawals.Include(x => x.Wallet)
        .ThenInclude(x => x.User)
        .Include(x => x.Completer)
        .Include(x => x.Refunds)
        .Where(x => x.Id == id && (userId == null || userId == x.Wallet.UserId))
        .FirstOrDefaultAsync();
      return wallet?.ToDomain();
    }
    catch (Exception e)
    {
      logger.LogError(
        e,
        "Failed Get for Withdrawal with {id} by optional user {userId}",
        id,
        userId
      );
      throw;
    }
  }

  public async Task<Result<WithdrawalPrincipal>> Create(Guid walletId, WithdrawalRecord record)
  {
    try
    {
      logger.LogInformation(
        "Creating {Method} Withdrawal from wallet '{walletId}'",
        record.Method,
        walletId
      );
      var data = new WithdrawalData
      {
        CreatedAt = DateTime.UtcNow,

        // record
        Status = (byte)WithdrawStatus.Pending,
        CompletedAt = null,
        Note = null,
        Receipt = null,
        WalletId = walletId,
      };

      data = data.Update(record);

      var r = db.Withdrawals.Add(data);
      await db.SaveChangesAsync();

      var owner = await db.Wallets.Where(x => x.Id == walletId).Select(x => x.UserId).FirstOrDefaultAsync();
      return r.Entity.ToPrincipal() with { OwnerUserId = owner };
    }
    catch (UniqueConstraintException e)
    {
      logger.LogError(
        e,
        "Failed to create Withdrawal under Wallet '{WalletId}' due to conflict with existing record",
        walletId
      );
      return new EntityConflict(
        $"Failed to create Withdrawal under Wallet '{walletId}' due to conflicting with existing record",
        typeof(WalletPrincipal)
      ).ToException();
    }
    catch (Exception e)
    {
      logger.LogError(
        e,
        "Failed creating withdrawal with wallet '{WalletId}'",
        walletId
      );
      throw;
    }
  }

  public async Task<Result<WithdrawalPrincipal?>> Update(
    string? userId,
    Guid id,
    WithdrawalRecord? record,
    WithdrawalStatus? status,
    WithdrawalComplete? complete,
    WithdrawalPayout? payout = null
  )
  {
    try
    {
      logger.LogInformation(
        "Updating Withdrawal '{Id}' under User '{UserId}' (status {Status}, record: {HasRecord}, complete: {HasComplete}, payout: {HasPayout})",
        id,
        userId ?? "null",
        status?.Status.ToString() ?? "unchanged",
        record is not null,
        complete is not null,
        payout is not null
      );
      var v1 = await db
        .Withdrawals.Include(x => x.Wallet)
        .Where(x => x.Id == id && (userId == null || x.Wallet.UserId == userId))
        .FirstOrDefaultAsync();

      if (v1 == null)
        return (WithdrawalPrincipal?)null;

      if (record is not null)
        v1 = v1.Update(record);
      if (status is not null)
        v1 = v1.Update(status);
      if (complete is not null)
        v1 = v1.Update(complete);
      if (payout is not null)
        v1 = v1.Update(payout);

      var updated = db.Withdrawals.Update(v1);
      await db.SaveChangesAsync();
      return updated.Entity.ToPrincipal();
    }
    catch (Exception e)
    {
      logger.LogError(
        e,
        "Failed to update Withdrawal '{Id}' from User {UserId}",
        id,
        userId
      );
      return e;
    }
  }

  public async Task<Result<int>> ClearReconcileAttempts(Guid id, int attempt)
  {
    try
    {
      var processing = (byte)WithdrawStatus.Processing;
      var changed = await db
        .Withdrawals.Where(x =>
          x.Id == id
          && x.Status == processing
          && x.PayoutAttempt == attempt
          && x.ReconcileAttempts > 0
        )
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.ReconcileAttempts, 0));
      // ExecuteUpdate bypasses the change tracker: refresh any tracked copy so
      // a later whole-row save in this request cannot write stale values back
      var tracked = db.ChangeTracker.Entries<WithdrawalData>().FirstOrDefault(e => e.Entity.Id == id);
      if (tracked != null)
        await tracked.ReloadAsync();
      return changed;
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed clearing reconcile attempts on Withdrawal '{Id}'", id);
      return e;
    }
  }

  public async Task<Result<Unit?>> Delete(Guid id)
  {
    try
    {
      logger.LogInformation("Deleting Withdrawal '{Id}'", id);
      var a = await db.Withdrawals.Where(x => x.Id == id).FirstOrDefaultAsync();
      if (a == null)
        return (Unit?)null;

      db.Withdrawals.Remove(a);
      await db.SaveChangesAsync();

      return new Unit();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to delete Withdrawal '{Id}'", id);
      return e;
    }
  }
}
