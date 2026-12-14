using App.StartUp.Database;
using CSharp_Result;
using Domain.Booking;
using Domain.Card;
using Domain.Exceptions;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Cards.Data;

public class CardWipeGuard(MainDbContext db, TimeProvider clock, ILogger<CardWipeGuard> logger)
  : ICardWipeGuard
{
  private static readonly byte[] Unsettled =
  [
    (byte)CardChargeState.Authorizing,
    (byte)CardChargeState.Authorized,
    (byte)CardChargeState.Unknown,
    (byte)CardChargeState.Capturing,
    (byte)CardChargeState.CaptureFailed,
    (byte)CardChargeState.Voiding,
  ];

  private static InvalidUserWipeOperationException Refusal(string userId) =>
    new(
      $"User '{userId}' has unsettled card activity; it must settle before wiping",
      userId,
      "card_activity_unsettled"
    );

  private Task<bool> HasUnsettled(string userId) =>
    db.CardCharges.AnyAsync(x => x.UserId == userId && Unsettled.Contains(x.State))
      .ContinueWith(async t =>
        await t
        // a refund owed to the card (recorded, or requested and not yet accepted, or failed) must settle first
        || await db.CardRefunds.AnyAsync(x => x.UserId == userId && (x.Status == 0 || x.Status == 1 || x.Status == 4))
        || await db.Bookings.AnyAsync(x =>
          x.UserId == userId
          && x.PaymentMethod == (byte)PaymentMethod.Card
          && (x.Status == (byte)BookStatus.Buying || x.Status == (byte)BookStatus.Recovering)
        )
      )
      .Unwrap();

  public async Task<Result<Unit>> EnsureSettled(string userId)
  {
    try
    {
      return await this.HasUnsettled(userId) ? Refusal(userId) : new Unit();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to check card activity before wiping {UserId}", userId);
      return e;
    }
  }

  public async Task<Result<Unit>> SettleForWipe(string userId)
  {
    try
    {
      var now = clock.GetUtcNow().UtcDateTime;
      // FIRST write of the erasure: the per-user guard (the user row). Card setup, activation and
      // charge opening all update this same row (refusing a wiped user), so none of them can
      // commit alongside this erasure; a concurrent one makes this erasure fail and roll back.
      await db.Database.ExecuteSqlRawAsync("UPDATE \"Users\" SET \"Id\" = \"Id\" WHERE \"Id\" = {0}", userId);
      var current = new byte[] { 1, 2 }; // Active, Invalid
      var cards = await db
        .SavedCards.AsNoTracking()
        .Where(x => x.UserId == userId && current.Contains(x.Status))
        .ToListAsync();

      // FIRST write: the card row. Opening a charge updates the very same row (in its own
      // transaction), so exactly one of {this erasure, that charge} can commit.
      await db
        .SavedCards.Where(x => x.UserId == userId && current.Contains(x.Status))
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, (byte)3).SetProperty(x => x.UpdatedAt, now));

      if (await this.HasUnsettled(userId))
        return Refusal(userId); // the surrounding transaction rolls the card removal back

      // queued card bookings are retired: nothing was charged, so nothing is refunded
      await db
        .Bookings.Where(x =>
          x.UserId == userId
          && x.PaymentMethod == (byte)PaymentMethod.Card
          && x.Status == (byte)BookStatus.Pending
        )
        .ExecuteUpdateAsync(s =>
          s.SetProperty(x => x.Status, (byte)BookStatus.Cancelled).SetProperty(x => x.CompletedAt, now)
        );

      // EVERY consent id this user ever put on a setup (the append-only consent ledger, plus every card
      // row's own) is revoked; no consent may outlive the account
      var cardConsents = await db
        .SavedCards.AsNoTracking()
        .Where(x => x.UserId == userId && x.ConsentId != null)
        .Select(x => new { x.Id, ConsentId = x.ConsentId! })
        .ToListAsync();
      var ledger = await db
        .CardConsents.AsNoTracking()
        .Where(x => x.UserId == userId)
        .Select(x => new { Id = x.CardId ?? Guid.Empty, x.ConsentId })
        .ToListAsync();
      var queued = new HashSet<string>();
      foreach (var c in cardConsents.Concat(ledger))
        if (queued.Add(c.ConsentId) && !await db.ConsentDisableJobs.AnyAsync(j => j.ConsentId == c.ConsentId))
          db.ConsentDisableJobs.Add(
            new ConsentDisableJobData
            {
              Id = Guid.NewGuid(),
              ConsentId = c.ConsentId,
              CardId = c.Id == Guid.Empty ? null : c.Id,
              CreatedAt = now,
            }
          );
      await db.SaveChangesAsync();
      // a half-finished setup must not be completable by a wiped user
      await db
        .SavedCards.Where(x => x.UserId == userId && x.Status == 0)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, (byte)4).SetProperty(x => x.UpdatedAt, now));
      db.ChangeTracker.Clear();
      return new Unit();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to settle card activity while wiping {UserId}", userId);
      db.ChangeTracker.Clear();
      return e;
    }
  }
}
