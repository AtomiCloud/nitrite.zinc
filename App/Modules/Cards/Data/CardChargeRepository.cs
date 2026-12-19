using App.Modules.Bookings.Data;
using App.StartUp.Database;
using CSharp_Result;
using Domain.Booking;
using Domain.Card;
using EntityFramework.Exceptions.Common;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Cards.Data;

public class CardChargeRepository(
  MainDbContext db,
  TimeProvider clock,
  ILogger<CardChargeRepository> logger,
  IBookingCdcRepository? bookingCdc = null
) : ICardChargeRepository
{
  private DateTime Now => clock.GetUtcNow().UtcDateTime;

  private static readonly byte[] Live = CardChargeStates.Live.Select(x => (byte)x).ToArray();

  public async Task<Result<CardCharge?>> OpenAuthorizing(
    Guid bookingId,
    Guid savedCardId,
    string userId,
    decimal amount
  )
  {
    try
    {
      var now = this.Now;
      // Touch the card row we are about to charge. A wipe of this user updates the SAME row in its
      // own transaction, so the two cannot both commit; and a card that is no longer Active (removed,
      // declined, wiped) refuses the charge.
      // the per-user guard shared with erasure (the user row), then the card row
      var live = await db.Database.ExecuteSqlRawAsync(
        "UPDATE \"Users\" SET \"Id\" = \"Id\" WHERE \"Id\" = {0} AND \"WipedAt\" IS NULL",
        userId
      );
      if (live != 1)
        return new CardOperationException(
          CardFailureKind.Conflict,
          CardCodes.UserUnavailable,
          "This account is no longer available"
        );
      var touched = await db
        .SavedCards.Where(x => x.Id == savedCardId && x.UserId == userId && x.Status == 1)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.UpdatedAt, now));
      if (touched != 1)
        return new CardOperationException(
          CardFailureKind.Conflict,
          CardCodes.Stale,
          "The booking's card is not usable any more"
        );
      var row = new CardChargeData
      {
        Id = Guid.NewGuid(),
        BookingId = bookingId,
        SavedCardId = savedCardId,
        UserId = userId,
        Amount = amount,
        State = (byte)CardChargeState.Authorizing,
        CreatedAt = now,
        UpdatedAt = now,
      };
      db.CardCharges.Add(row);
      await db.SaveChangesAsync();
      return row.ToDomain();
    }
    catch (Exception e) when (IsUnique(e))
    {
      // a live charge already exists for this booking: that is the guard working
      db.ChangeTracker.Clear();
      return (CardCharge?)null;
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to open a card charge for booking {BookingId}", bookingId);
      db.ChangeTracker.Clear();
      return CardDependency.From(e);
    }
  }

  private static bool IsUnique(Exception e) =>
    e is UniqueConstraintException
    || e.GetBaseException() is Npgsql.PostgresException { SqlState: "23505" };

  public async Task<Result<CardCharge?>> Get(Guid id)
  {
    try
    {
      return (await db.CardCharges.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id))?.ToDomain();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to read card charge {ChargeId}", id);
      return CardDependency.From(e);
    }
  }

  public async Task<Result<CardCharge?>> GetCurrentLocked(Guid bookingId)
  {
    try
    {
      await this.LockUserOfBooking(bookingId);
      return (
        await db
          .CardCharges.AsNoTracking()
          .Where(x => x.BookingId == bookingId && Live.Contains(x.State))
          .OrderByDescending(x => x.CreatedAt)
          .FirstOrDefaultAsync()
      )?.ToDomain();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to read the current charge of booking {BookingId}", bookingId);
      db.ChangeTracker.Clear();
      return CardDependency.From(e);
    }
  }

  public async Task<Result<CardCharge?>> GetLiveForBooking(Guid bookingId)
  {
    try
    {
      return (
        await db
          .CardCharges.AsNoTracking()
          .FirstOrDefaultAsync(x => x.BookingId == bookingId && Live.Contains(x.State))
      )?.ToDomain();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to read the live charge of booking {BookingId}", bookingId);
      return CardDependency.From(e);
    }
  }

  public async Task<Result<bool>> Transition(
    Guid id,
    CardChargeState from,
    CardChargeState to,
    string? intentId = null,
    string? declineCode = null,
    string? declineMessage = null
  )
  {
    try
    {
      var now = this.Now;
      var f = (byte)from;
      var t = (byte)to;
      // only a fixed code is stored, never the gateway's own text
      var code = DeclineCodes.Safe(declineCode);
      var msg = declineMessage is { Length: > 512 } ? declineMessage[..512] : declineMessage;
      // ONE guarded statement: only the caller that sees `from` wins
      var n = await db
        .CardCharges.Where(x => x.Id == id && x.State == f)
        .ExecuteUpdateAsync(s =>
          s.SetProperty(x => x.State, t)
            .SetProperty(x => x.IntentId, x => intentId ?? x.IntentId)
            .SetProperty(x => x.DeclineCode, x => code ?? x.DeclineCode)
            .SetProperty(x => x.DeclineMessage, x => msg ?? x.DeclineMessage)
            .SetProperty(x => x.UpdatedAt, now)
        );
      return n == 1;
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to move card charge {ChargeId} {From}->{To}", id, from, to);
      return CardDependency.From(e);
    }
  }

  public Task<Result<bool>> AuthorizeAndStartBuying(Guid chargeId, Guid bookingId, string intentId) =>
    this.AuthorizeAndStartBuying(chargeId, bookingId, intentId, null);

  public async Task<Result<bool>> AuthorizeAndStartBuying(Guid chargeId, Guid bookingId, string intentId, TimeOnly? time)
  {
    try
    {
      var now = this.Now;
      await using var tx = await db.Database.BeginTransactionAsync();
      // the per-user guard FIRST (shared with erasure and every card/consent decision): the card and
      // the user are re-read under it, so a disabled consent or a wipe cannot slip in between
      var live = await db.Database.ExecuteSqlRawAsync(
        "UPDATE \"Users\" SET \"Id\" = \"Id\" WHERE \"Id\" = (SELECT \"UserId\" FROM \"Bookings\" WHERE \"Id\" = {0}) AND \"WipedAt\" IS NULL",
        bookingId
      );
      if (live != 1)
      {
        await tx.RollbackAsync();
        return false;
      }
      // Re-read every decision after user -> party -> passport -> booking
      // locks. The card gateway ran outside this transaction.
      var booking = await BookingMultiSlotSafety.Lock(db, bookingId);
      if (booking == null)
        return false;
      var acceptable = await BookingMultiSlotSafety.CheckClaim(db, booking, time, clock.GetUtcNow());
      if (acceptable.IsFailure())
      {
        await tx.RollbackAsync();
        return BookingMultiSlotSafety.IsFeature(booking) || acceptable.FailureOrDefault() is BookingSubmitException
          ? acceptable.FailureOrDefault()! : false;
      }
      // the hold we are about to adopt, read in the same transaction
      var charge = await db
        .CardCharges.AsNoTracking()
        .FirstOrDefaultAsync(x =>
          x.Id == chargeId && x.BookingId == bookingId && x.State == (byte)CardChargeState.Authorizing
        );
      if (charge == null)
      {
        await tx.RollbackAsync();
        return false;
      }
      var amount = charge.Amount;
      var savedCardId = charge.SavedCardId;
      var active = (byte)1;
      // guarded on the CURRENT rows in the database (never a tracked/stale copy): still Pending, no
      // ticket, and what we authorised is STILL what the booking costs (price + priority fee) on the
      // very card the booking will be charged to
      var moved = await db
        .Bookings.Where(x =>
          x.Id == bookingId
          && x.Status == (byte)Domain.Booking.BookStatus.Pending
          && x.BookingNo == null
          && x.PaymentMethod == (byte)Domain.Booking.PaymentMethod.Card
          && db.Transactions.Where(t => t.Id == x.TransactionId).Select(t => t.Amount).FirstOrDefault()
            + (x.PriorityFee ?? 0m)
            == amount
          && db.SavedCards.Any(c => c.Id == savedCardId && c.UserId == x.UserId && c.Status == active)
        )
        .ExecuteUpdateAsync(s =>
          s.SetProperty(x => x.Status, (byte)Domain.Booking.BookStatus.Buying)
            .SetProperty(x => x.CompletedAt, (DateTime?)null)
            .SetProperty(x => x.LastBuyingAt, now)
        );
      if (moved != 1)
      {
        await tx.RollbackAsync();
        return false;
      }
      var a = (byte)CardChargeState.Authorizing;
      var b = (byte)CardChargeState.Authorized;
      var charged = await db
        .CardCharges.Where(x => x.Id == chargeId && x.BookingId == bookingId && x.State == a)
        .ExecuteUpdateAsync(s =>
          s.SetProperty(x => x.State, b).SetProperty(x => x.IntentId, intentId).SetProperty(x => x.UpdatedAt, now)
        );
      if (charged != 1)
      {
        await tx.RollbackAsync();
        return false;
      }
      var pinChanged = await BookingMultiSlotSafety.StartBuying(db, booking, time, chargeId);
      // ExecuteUpdate bypasses tracking; only persist the feature fields the
      // helper changed, without writing the stale pre-transition status.
      booking.Status = (byte)BookStatus.Buying;
      booking.LastBuyingAt = now;
      booking.CompletedAt = null;
      await db.SaveChangesAsync();
      await tx.CommitAsync();
      db.ChangeTracker.Clear();
      if (pinChanged && bookingCdc != null)
      {
        for (var attempt = 1; attempt <= 3; attempt++)
        {
          try
          {
            var notified = await bookingCdc.Add("pin");
            if (notified.IsSuccess())
              break;
            logger.LogError(notified.FailureOrDefault(), "Failed to publish the committed pin change for booking {BookingId} (attempt {Attempt})", bookingId, attempt);
          }
          catch (Exception e)
          {
            logger.LogError(e, "Failed to publish the committed pin change for booking {BookingId} (attempt {Attempt})", bookingId, attempt);
          }
        }
      }
      return true;
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to authorise charge {ChargeId} and start buying {BookingId}", chargeId, bookingId);
      db.ChangeTracker.Clear();
      return CardDependency.From(e);
    }
  }

  public async Task<Result<IReadOnlyList<UnresolvedCharge>>> ListUnresolved(DateTime olderThan, int limit)
  {
    try
    {
      var unknown = (byte)CardChargeState.Unknown;
      var authorized = (byte)CardChargeState.Authorized;
      var buying = (byte)Domain.Booking.BookStatus.Buying;
      var recovering = (byte)Domain.Booking.BookStatus.Recovering;
      var manual = (byte)Domain.Booking.BookStatus.RequireManualIntervention;
      var now = this.Now;
      // the capture-owned holds are filtered out HERE, before the limit, so they can never fill the page
      var rows = await (
        from c in db.CardCharges.AsNoTracking()
        join b in db.Bookings.AsNoTracking() on c.BookingId equals b.Id
        where
          c.UpdatedAt < olderThan
          && (c.NextAttemptAt == null || c.NextAttemptAt <= now)
          && (
            c.State == unknown
            || (c.State == authorized && b.Status != buying && b.Status != recovering && b.Status != manual)
          )
        orderby c.NextAttemptAt ?? c.UpdatedAt
        select new { c, b.Status }
      )
        .Take(limit)
        .ToListAsync();
      IReadOnlyList<UnresolvedCharge> list = rows.Select(x => new UnresolvedCharge
        {
          Charge = x.c.ToDomain(),
          BookingStatus = (Domain.Booking.BookStatus)x.Status,
        })
        .ToList();
      return list.ToResult();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to list unresolved card charges");
      return CardDependency.From(e);
    }
  }

  public async Task<Result<Unit>> Backoff(Guid chargeId, CardChargeState? expectedState = null)
  {
    try
    {
      var now = this.Now;
      var c = await db.CardCharges.AsNoTracking().FirstOrDefaultAsync(x => x.Id == chargeId);
      if (c == null || (expectedState != null && c.State != (byte)expectedState))
        return new Unit();
      var minutes = Math.Min(Math.Pow(2, Math.Min(c.ReconcileAttempts + 1, 10)), 60);
      var next = now.AddMinutes(minutes);
      // guarded on the state the caller read: a charge that moved on (e.g. captured by the worker) keeps ITS schedule
      var only = expectedState == null ? (byte?)null : (byte)expectedState;
      await db
        .CardCharges.Where(x => x.Id == chargeId && (only == null || x.State == only))
        .ExecuteUpdateAsync(s =>
          s.SetProperty(x => x.ReconcileAttempts, x => x.ReconcileAttempts + 1).SetProperty(x => x.NextAttemptAt, next)
        );
      return new Unit();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to back off charge {ChargeId}", chargeId);
      return CardDependency.From(e);
    }
  }

  public async Task<Result<int>> PromoteStaleAuthorizing(DateTime cutoff)
  {
    try
    {
      var now = this.Now;
      var a = (byte)CardChargeState.Authorizing;
      var u = (byte)CardChargeState.Unknown;
      return await db
        .CardCharges.Where(x => x.State == a && x.UpdatedAt < cutoff)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.State, u).SetProperty(x => x.UpdatedAt, now));
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to promote stale Authorizing charges");
      return CardDependency.From(e);
    }
  }

  public async Task<Result<CardCharge?>> StartCapture(Guid bookingId, Guid? attemptId)
  {
    try
    {
      // the per-user lock first (shared with erasure and every card decision); no WipedAt predicate:
      // the ticket is delivered either way, the erasure refuses while a charge is unsettled
      await db.Database.ExecuteSqlRawAsync(
        "UPDATE \"Users\" SET \"Id\" = \"Id\" WHERE \"Id\" = (SELECT \"UserId\" FROM \"Bookings\" WHERE \"Id\" = {0})",
        bookingId
      );
      var now = this.Now;
      var authorized = (byte)CardChargeState.Authorized;
      var capturing = (byte)CardChargeState.Capturing;
      var n = await db
        .CardCharges.Where(x =>
          x.BookingId == bookingId
          && x.State == authorized
          && x.IntentId != null
          && (attemptId == null || x.Id == attemptId)
        )
        .ExecuteUpdateAsync(s =>
          s.SetProperty(x => x.State, capturing)
            .SetProperty(x => x.UpdatedAt, now)
            .SetProperty(x => x.NextAttemptAt, (DateTime?)null)
            .SetProperty(x => x.ReconcileAttempts, 0)
        );
      if (n == 0)
        return (CardCharge?)null;
      var row = await db.CardCharges.AsNoTracking().Where(x => x.BookingId == bookingId && x.State == capturing && (attemptId == null || x.Id == attemptId)).FirstAsync();
      return row.ToDomain();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to start the capture of booking {BookingId}", bookingId);
      db.ChangeTracker.Clear();
      return CardDependency.From(e);
    }
  }

  private Task<int> LockUserOfBooking(Guid bookingId) =>
    db.Database.ExecuteSqlRawAsync(
      "UPDATE \"Users\" SET \"Id\" = \"Id\" WHERE \"Id\" = (SELECT \"UserId\" FROM \"Bookings\" WHERE \"Id\" = {0})",
      bookingId
    );

  private Task<int> LockUserOfCharge(Guid chargeId) =>
    db.Database.ExecuteSqlRawAsync(
      "UPDATE \"Users\" SET \"Id\" = \"Id\" WHERE \"Id\" = (SELECT \"UserId\" FROM \"CardCharges\" WHERE \"Id\" = {0})",
      chargeId
    );

  public async Task<Result<CardCharge?>> RecordUnpaid(Guid bookingId, Guid? attemptId)
  {
    try
    {
      await this.LockUserOfBooking(bookingId);
      var failed = (byte)CardChargeState.CaptureFailed;
      var have = await db.CardCharges.AsNoTracking().FirstOrDefaultAsync(x => x.BookingId == bookingId && x.State == failed && x.DeclineCode == "late_ticket_unpaid");
      if (have != null)
        return have.ToDomain();
      var src = await db
        .CardCharges.AsNoTracking()
        .Where(x => x.BookingId == bookingId && (attemptId == null || x.Id == attemptId))
        .OrderByDescending(x => x.CreatedAt)
        .FirstOrDefaultAsync();
      src ??= await db.CardCharges.AsNoTracking().Where(x => x.BookingId == bookingId).OrderByDescending(x => x.CreatedAt).FirstOrDefaultAsync();
      // no charge was ever opened for the booking: the debt still has to be visible, so it is built from the
      // booking itself (frozen total = price + priority fee) and the user's most recent saved card
      Guid? cardId = src?.SavedCardId;
      string? userId = src?.UserId;
      decimal? amount = src?.Amount;
      if (src == null)
      {
        var bk = await db
          .Bookings.AsNoTracking()
          .Where(x => x.Id == bookingId && x.PaymentMethod == (byte)Domain.Booking.PaymentMethod.Card)
          .Select(x => new { x.UserId, Total = x.Transaction.Amount + (x.PriorityFee ?? 0m) })
          .FirstOrDefaultAsync();
        var card =
          bk == null
            ? null
            : await db
              .SavedCards.AsNoTracking()
              .Where(x => x.UserId == bk.UserId)
              .OrderByDescending(x => x.CreatedAt)
              .Select(x => (Guid?)x.Id)
              .FirstOrDefaultAsync();
        if (bk == null || card == null)
        {
          logger.LogError("Booking {BookingId} was delivered unpaid and has no card to charge; an admin must chase it", bookingId);
          return (CardCharge?)null;
        }
        cardId = card;
        userId = bk.UserId;
        amount = bk.Total;
      }
      var now = this.Now;
      var row = new CardChargeData
      {
        Id = Guid.NewGuid(),
        BookingId = bookingId,
        SavedCardId = cardId!.Value,
        UserId = userId!,
        Amount = amount!.Value,
        State = failed,
        DeclineCode = "late_ticket_unpaid",
        CreatedAt = now,
        UpdatedAt = now,
      };
      db.CardCharges.Add(row);
      await db.SaveChangesAsync();
      db.Entry(row).State = EntityState.Detached;
      return row.ToDomain();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to record the unpaid ticket of booking {BookingId}", bookingId);
      db.ChangeTracker.Clear();
      return CardDependency.From(e);
    }
  }

  public async Task<Result<CardCharge?>> StartVoid(Guid bookingId)
  {
    try
    {
      await this.LockUserOfBooking(bookingId);
      var now = this.Now;
      var authorized = (byte)CardChargeState.Authorized;
      var voiding = (byte)CardChargeState.Voiding;
      var n = await db
        .CardCharges.Where(x => x.BookingId == bookingId && x.State == authorized && x.IntentId != null)
        .ExecuteUpdateAsync(s =>
          s.SetProperty(x => x.State, voiding).SetProperty(x => x.NextAttemptAt, (DateTime?)null).SetProperty(x => x.UpdatedAt, now)
        );
      if (n == 0)
        return (CardCharge?)null;
      var row = await db.CardCharges.AsNoTracking().Where(x => x.BookingId == bookingId && x.State == voiding).OrderByDescending(x => x.UpdatedAt).FirstAsync();
      return row.ToDomain();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to claim the void of booking {BookingId}", bookingId);
      db.ChangeTracker.Clear();
      return CardDependency.From(e);
    }
  }

  public async Task<Result<bool>> ClaimVoid(Guid chargeId, CardChargeState from, string? intentId, bool bookingMustBeIdle)
  {
    try
    {
      // ONE transaction: the per-user lock is held until the claim commits, so a parker (which takes the same
      // lock before it moves the booking) can never change the status between our status check and our claim
      await using var tx = global::System.Transactions.Transaction.Current == null
        ? await db.Database.BeginTransactionAsync()
        : null;
      await this.LockUserOfCharge(chargeId);
      var now = this.Now;
      var f = (byte)from;
      var voiding = (byte)CardChargeState.Voiding;
      var buying = (byte)Domain.Booking.BookStatus.Buying;
      var recovering = (byte)Domain.Booking.BookStatus.Recovering;
      var manual = (byte)Domain.Booking.BookStatus.RequireManualIntervention;
      var n = await db
        .CardCharges.Where(x =>
          x.Id == chargeId
          && x.State == f
          && (intentId != null || x.IntentId != null)
          && (
            !bookingMustBeIdle
            || !db.Bookings.Any(b => b.Id == x.BookingId && (b.Status == buying || b.Status == recovering || b.Status == manual))
          )
        )
        .ExecuteUpdateAsync(s =>
          s.SetProperty(x => x.State, voiding)
            .SetProperty(x => x.IntentId, x => intentId ?? x.IntentId)
            .SetProperty(x => x.NextAttemptAt, (DateTime?)null)
            .SetProperty(x => x.UpdatedAt, now)
        );
      if (tx != null)
        await tx.CommitAsync();
      return n == 1;
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to claim the void of charge {ChargeId}", chargeId);
      db.ChangeTracker.Clear();
      return CardDependency.From(e);
    }
  }

  public async Task<Result<bool>> MarkVoided(Guid id)
  {
    try
    {
      var now = this.Now;
      var from = (byte)CardChargeState.Voiding;
      var to = (byte)CardChargeState.Voided;
      var n = await db
        .CardCharges.Where(x => x.Id == id && x.State == from)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.State, to).SetProperty(x => x.UpdatedAt, now));
      return n == 1;
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to mark charge {ChargeId} voided", id);
      return CardDependency.From(e);
    }
  }

  public async Task<Result<IReadOnlyList<CardCharge>>> ListVoiding(DateTime olderThan, int limit)
  {
    try
    {
      var now = this.Now;
      var st = (byte)CardChargeState.Voiding;
      var rows = await db
        .CardCharges.AsNoTracking()
        .Where(x => x.State == st && x.UpdatedAt < olderThan && (x.NextAttemptAt == null || x.NextAttemptAt <= now))
        .OrderBy(x => x.NextAttemptAt ?? x.UpdatedAt)
        .Take(limit)
        .ToListAsync();
      IReadOnlyList<CardCharge> list = rows.Select(x => x.ToDomain()).ToList();
      return list.ToResult();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to list voiding charges");
      return CardDependency.From(e);
    }
  }

  public async Task<Result<IReadOnlyList<CardCharge>>> ListReleasePending(DateTime olderThan, int limit)
  {
    try
    {
      var now = this.Now;
      var st = (byte)CardChargeState.CaptureFailed;
      var rows = await db
        .CardCharges.AsNoTracking()
        .Where(x => x.State == st && x.ReleasePending && x.UpdatedAt < olderThan && (x.NextAttemptAt == null || x.NextAttemptAt <= now))
        .OrderBy(x => x.NextAttemptAt ?? x.UpdatedAt)
        .Take(limit)
        .ToListAsync();
      IReadOnlyList<CardCharge> list = rows.Select(x => x.ToDomain()).ToList();
      return list.ToResult();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to list charges whose hold is to be released");
      return CardDependency.From(e);
    }
  }

  public async Task<Result<bool>> MarkReleased(Guid id)
  {
    try
    {
      var now = this.Now;
      var st = (byte)CardChargeState.CaptureFailed;
      var n = await db
        .CardCharges.Where(x => x.Id == id && x.State == st && x.ReleasePending)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.ReleasePending, false).SetProperty(x => x.UpdatedAt, now));
      return n == 1;
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to mark the hold of charge {ChargeId} released", id);
      return CardDependency.From(e);
    }
  }

  public async Task<Result<bool>> Resolve(Guid id)
  {
    try
    {
      var now = this.Now;
      var from = (byte)CardChargeState.CaptureFailed;
      var to = (byte)CardChargeState.Voided;
      var n = await db
        .CardCharges.Where(x => x.Id == id && x.State == from && !x.ReleasePending)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.State, to).SetProperty(x => x.UpdatedAt, now));
      return n == 1;
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to resolve charge {ChargeId}", id);
      return CardDependency.From(e);
    }
  }

  public async Task<Result<UnresolvedCharge?>> GetWithBookingStatus(Guid id)
  {
    try
    {
      var row = await (
        from c in db.CardCharges.AsNoTracking()
        join b in db.Bookings.AsNoTracking() on c.BookingId equals b.Id
        where c.Id == id
        select new { c, b.Status }
      ).FirstOrDefaultAsync();
      return row == null
        ? (UnresolvedCharge?)null
        : new UnresolvedCharge { Charge = row.c.ToDomain(), BookingStatus = (Domain.Booking.BookStatus)row.Status };
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to read charge {ChargeId}", id);
      return CardDependency.From(e);
    }
  }

  public async Task<Result<bool>> MarkCaptured(Guid id, decimal amount)
  {
    try
    {
      var now = this.Now;
      var from = (byte)CardChargeState.Capturing;
      var to = (byte)CardChargeState.Captured;
      // one transaction: the capture and, when it took less than owed, the residual's collection row commit together
      await using var tx = global::System.Transactions.Transaction.Current == null
        ? await db.Database.BeginTransactionAsync()
        : null;
      var n = await db
        .CardCharges.Where(x => x.Id == id && x.State == from)
        .ExecuteUpdateAsync(s =>
          s.SetProperty(x => x.State, to).SetProperty(x => x.CapturedAmount, amount).SetProperty(x => x.UpdatedAt, now)
        );
      if (n == 1)
      {
        var src = await db.CardCharges.AsNoTracking().FirstAsync(x => x.Id == id);
        if (amount < src.Amount)
        {
          db.CardCharges.Add(
            new CardChargeData
            {
              Id = Guid.NewGuid(),
              BookingId = src.BookingId,
              SavedCardId = src.SavedCardId,
              UserId = src.UserId,
              Amount = src.Amount - amount,
              State = (byte)CardChargeState.CaptureFailed,
              DeclineCode = "capture_shortfall",
              CreatedAt = now,
              UpdatedAt = now,
            }
          );
          await db.SaveChangesAsync();
          db.ChangeTracker.Clear();
        }
      }
      if (tx != null)
        await tx.CommitAsync();
      return n == 1;
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to mark charge {ChargeId} captured", id);
      return CardDependency.From(e);
    }
  }

  public async Task<Result<bool>> MarkCaptureFailed(Guid id, string? code, bool releasePending)
  {
    try
    {
      var now = this.Now;
      var from = (byte)CardChargeState.Capturing;
      var to = (byte)CardChargeState.CaptureFailed;
      var c = DeclineCodes.Safe(code);
      var n = await db
        .CardCharges.Where(x => x.Id == id && x.State == from)
        .ExecuteUpdateAsync(s =>
          s.SetProperty(x => x.State, to)
            .SetProperty(x => x.DeclineCode, c)
            .SetProperty(x => x.ReleasePending, releasePending)
            .SetProperty(x => x.UpdatedAt, now)
        );
      return n == 1;
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to mark charge {ChargeId} capture-failed", id);
      return CardDependency.From(e);
    }
  }

  public async Task<Result<IReadOnlyList<CardCharge>>> ListCapturing(DateTime olderThan, int limit)
  {
    try
    {
      var now = this.Now;
      var capturing = (byte)CardChargeState.Capturing;
      var rows = await db
        .CardCharges.AsNoTracking()
        .Where(x => x.State == capturing && x.UpdatedAt < olderThan && (x.NextAttemptAt == null || x.NextAttemptAt <= now))
        .OrderBy(x => x.NextAttemptAt ?? x.UpdatedAt)
        .Take(limit)
        .ToListAsync();
      IReadOnlyList<CardCharge> list = rows.Select(x => x.ToDomain()).ToList();
      return list.ToResult();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to list capturing charges");
      return CardDependency.From(e);
    }
  }

  public async Task<Result<IReadOnlyList<CardCharge>>> ListByState(CardChargeState state, int limit)
  {
    try
    {
      var st = (byte)state;
      var rows = await db.CardCharges.AsNoTracking().Where(x => x.State == st).OrderBy(x => x.UpdatedAt).Take(limit).ToListAsync();
      IReadOnlyList<CardCharge> list = rows.Select(x => x.ToDomain()).ToList();
      return list.ToResult();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to list charges by state");
      return CardDependency.From(e);
    }
  }

  public async Task<Result<bool>> ClaimDeclineEmail(Guid chargeId, string userId, DateTime since)
  {
    try
    {
      var now = this.Now;
      // concurrent claims for DIFFERENT charges of one user must not both pass the
      // "nobody sent recently" check (READ COMMITTED): serialise them per user
      await using var tx = await db.Database.BeginTransactionAsync();
      await db.Database.ExecuteSqlRawAsync(
        "SELECT pg_advisory_xact_lock(hashtextextended({0}, 0))",
        userId
      );
      var n = await db
        .CardCharges.Where(x =>
          x.Id == chargeId
          && x.DeclineEmailSentAt == null
          && !db.CardCharges.Any(o =>
            o.UserId == userId && o.DeclineEmailSentAt != null && o.DeclineEmailSentAt >= since
          )
        )
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.DeclineEmailSentAt, now));
      await tx.CommitAsync();
      return n == 1;
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to claim the decline email of charge {ChargeId}", chargeId);
      return CardDependency.From(e);
    }
  }
}

public static class CardChargeMapper
{
  public static CardCharge ToDomain(this CardChargeData d) =>
    new()
    {
      Id = d.Id,
      BookingId = d.BookingId,
      SavedCardId = d.SavedCardId,
      UserId = d.UserId,
      Amount = d.Amount,
      IntentId = d.IntentId,
      State = (CardChargeState)d.State,
      DeclineCode = d.DeclineCode,
      DeclineMessage = d.DeclineMessage,
      CapturedAmount = d.CapturedAmount,
      ReleasePending = d.ReleasePending,
      DeclineEmailSentAt = d.DeclineEmailSentAt is { } t ? DateTime.SpecifyKind(t, DateTimeKind.Utc) : null,
      CreatedAt = DateTime.SpecifyKind(d.CreatedAt, DateTimeKind.Utc),
      UpdatedAt = DateTime.SpecifyKind(d.UpdatedAt, DateTimeKind.Utc),
    };
}
