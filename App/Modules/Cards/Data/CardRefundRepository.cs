using App.StartUp.Database;
using CSharp_Result;
using Domain.Card;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Cards.Data;

public class CardRefundRepository(
  MainDbContext db,
  TimeProvider clock,
  ILogger<CardRefundRepository> logger
) : ICardRefundRepository
{
  private DateTime Now => clock.GetUtcNow().UtcDateTime;

  private const byte Due = (byte)CardRefundStatus.Due;
  private const byte Requested = (byte)CardRefundStatus.Requested;
  private const byte Accepted = (byte)CardRefundStatus.Accepted;
  private const byte Settled = (byte)CardRefundStatus.Settled;
  private const byte Failed = (byte)CardRefundStatus.Failed;

  // rows with the intent / saved card of their charge (the refund is made against the captured intent)
  private sealed class Pair
  {
    public CardRefundData R { get; set; } = null!;
    public CardChargeData C { get; set; } = null!;
  }

  private IQueryable<Pair> Joined() =>
    db.CardRefunds.AsNoTracking().Join(db.CardCharges.AsNoTracking(), r => r.CardChargeId, c => c.Id, (r, c) => new Pair { R = r, C = c });

  private static CardRefund Map(CardRefundData r, CardChargeData c) =>
    new()
    {
      Id = r.Id,
      CardChargeId = r.CardChargeId,
      BookingId = r.BookingId,
      UserId = r.UserId,
      Amount = r.Amount,
      Status = (CardRefundStatus)r.Status,
      IntentId = c.IntentId,
      SavedCardId = c.SavedCardId,
      AirwallexRefundId = r.AirwallexRefundId,
      Generation = r.Generation,
      RequestedAmount = r.RequestedAmount,
      CapturedAmount = c.CapturedAmount,
      Arn = r.Arn,
      FailureReason = r.FailureReason,
      EmailSentAt = r.EmailSentAt,
      Attempts = r.Attempts,
      CreatedAt = r.CreatedAt,
      UpdatedAt = r.UpdatedAt,
    };

  // the per-user guard shared with erasure and every card decision; no WipedAt predicate: a refund
  // for an erased user must still be able to settle (the erasure refuses while one is open)
  private Task<int> LockUserOf(Guid bookingId) =>
    db.Database.ExecuteSqlRawAsync(
      "UPDATE \"Users\" SET \"Id\" = \"Id\" WHERE \"Id\" = (SELECT \"UserId\" FROM \"Bookings\" WHERE \"Id\" = {0})",
      bookingId
    );

  private async Task<CardRefund?> Read(Guid id)
  {
    var x = await this.Joined().Where(t => t.R.Id == id).FirstOrDefaultAsync();
    return x == null ? null : Map(x.R, x.C);
  }

  public async Task<Result<CardRefund?>> RecordDue(Guid bookingId, decimal amount)
  {
    try
    {
      await this.LockUserOf(bookingId);
      var existing = await db.CardRefunds.AsNoTracking().FirstOrDefaultAsync(x => x.BookingId == bookingId);
      if (existing != null)
        return await this.Read(existing.Id);
      var captured = (byte)CardChargeState.Captured;
      var charge = await db.CardCharges.AsNoTracking().FirstOrDefaultAsync(x => x.BookingId == bookingId && x.State == captured);
      if (charge == null)
        return (CardRefund?)null;
      // never refund more than was captured
      var capped = Math.Min(amount, charge.CapturedAmount);
      var now = this.Now;
      var row = new CardRefundData
      {
        Id = Guid.NewGuid(),
        CardChargeId = charge.Id,
        BookingId = bookingId,
        UserId = charge.UserId,
        Amount = capped,
        Status = Due,
        CreatedAt = now,
        UpdatedAt = now,
      };
      db.CardRefunds.Add(row);
      await db.SaveChangesAsync();
      db.Entry(row).State = EntityState.Detached;
      return await this.Read(row.Id);
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to record the refund due for booking {BookingId}", bookingId);
      db.ChangeTracker.Clear();
      return e;
    }
  }

  public async Task<Result<CardRefund?>> StartRequest(Guid bookingId, string attemptId)
  {
    try
    {
      await this.LockUserOf(bookingId);
      var now = this.Now;
      var n = await db
        .CardRefunds.Where(x => x.BookingId == bookingId && x.Status == Due)
        .ExecuteUpdateAsync(s =>
          s.SetProperty(x => x.Status, Requested)
            .SetProperty(x => x.KtmbAttemptId, attemptId)
            .SetProperty(x => x.KtmbConfirmedAt, now)
            .SetProperty(x => x.UpdatedAt, now)
        );
      if (n == 0)
        return (CardRefund?)null;
      var id = await db.CardRefunds.AsNoTracking().Where(x => x.BookingId == bookingId).Select(x => x.Id).FirstAsync();
      return await this.Read(id);
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to start the refund of booking {BookingId}", bookingId);
      db.ChangeTracker.Clear();
      return e;
    }
  }

  public async Task<Result<CardRefund?>> Get(Guid id)
  {
    try
    {
      return await this.Read(id);
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to read refund {RefundId}", id);
      return e;
    }
  }

  public async Task<Result<bool>> SetSendAmount(Guid id, int generation, decimal amount)
  {
    try
    {
      var now = this.Now;
      // once per request id, and only while the gateway does not hold the refund yet
      var n = await db
        .CardRefunds.Where(x => x.Id == id && x.Generation == generation && x.Status == Requested && x.AirwallexRefundId == null && x.RequestedAmount == null && amount > 0 && amount < x.Amount)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.RequestedAmount, amount).SetProperty(x => x.UpdatedAt, now));
      return n == 1;
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to fix the amount of refund {RefundId}", id);
      return e;
    }
  }

  public async Task<Result<CardRefund?>> GetForBooking(Guid bookingId)
  {
    try
    {
      var id = await db.CardRefunds.AsNoTracking().Where(x => x.BookingId == bookingId).Select(x => (Guid?)x.Id).FirstOrDefaultAsync();
      return id == null ? null : await this.Read(id.Value);
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to read the refund of booking {BookingId}", bookingId);
      return e;
    }
  }

  public async Task<Result<CardRefund?>> Apply(
    Guid id,
    int generation,
    CardRefundStatus to,
    string? gatewayRefundId,
    string? arn,
    string? reason
  )
  {
    try
    {
      var now = this.Now;
      var target = (byte)to;
      var reasonCut = reason is { Length: > 128 } ? reason[..128] : reason;
      var arnCut = arn is { Length: > 64 } ? arn[..64] : arn;
      // forward only, one guarded statement: Requested -> Accepted | Settled | Failed, Accepted -> Settled | Failed.
      // A webhook and the worker may race: whichever lands second changes nothing.
      var n = await db
        .CardRefunds.Where(x =>
          x.Id == id
          && x.Generation == generation
          // a refund id that differs from the one already recorded is another refund: never merged into this row
          && (gatewayRefundId == null || x.AirwallexRefundId == null || x.AirwallexRefundId == gatewayRefundId)
          && (
            (target == Accepted && x.Status == Requested)
            || (target == Settled && (x.Status == Requested || x.Status == Accepted))
            || (target == Failed && (x.Status == Requested || x.Status == Accepted))
          )
        )
        .ExecuteUpdateAsync(s =>
          s.SetProperty(x => x.Status, target)
            .SetProperty(x => x.AirwallexRefundId, x => gatewayRefundId ?? x.AirwallexRefundId)
            .SetProperty(x => x.Arn, x => arnCut ?? x.Arn)
            .SetProperty(x => x.FailureReason, x => target == Failed ? reasonCut : (target == Settled && reasonCut != null ? reasonCut : x.FailureReason))
            .SetProperty(x => x.NextAttemptAt, (DateTime?)null)
            .SetProperty(x => x.WaitingSince, (DateTime?)null)
            .SetProperty(x => x.StuckAlertedAt, (DateTime?)null)
            .SetProperty(x => x.UpdatedAt, now)
        );
      if (n == 0)
      {
        // a late event may still carry the gateway id / ARN of a refund we already moved past
        if (gatewayRefundId != null || arnCut != null)
          await db
            .CardRefunds.Where(x => x.Id == id && x.Generation == generation && (gatewayRefundId == null || x.AirwallexRefundId == null || x.AirwallexRefundId == gatewayRefundId))
            .ExecuteUpdateAsync(s =>
              s.SetProperty(x => x.AirwallexRefundId, x => x.AirwallexRefundId ?? gatewayRefundId)
                .SetProperty(x => x.Arn, x => x.Arn ?? arnCut)
            );
        return (CardRefund?)null;
      }
      return await this.Read(id);
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to move refund {RefundId} to {Status}", id, to);
      return e;
    }
  }

  public async Task<Result<bool>> Reopen(Guid id, int generation, bool newRequestId = false)
  {
    try
    {
      var now = this.Now;
      var bookingId = await db.CardRefunds.AsNoTracking().Where(x => x.Id == id).Select(x => x.BookingId).FirstOrDefaultAsync();
      if (bookingId == Guid.Empty)
        return false;
      // lock and move in ONE transaction, so the status checked is the status moved
      await using var tx = global::System.Transactions.Transaction.Current == null
        ? await db.Database.BeginTransactionAsync()
        : null;
      await this.LockUserOf(bookingId);
      var n = await db
        .CardRefunds.Where(x => x.Id == id && x.Status == Failed && x.Generation == generation)
        .ExecuteUpdateAsync(s =>
          s.SetProperty(x => x.Status, Requested)
            .SetProperty(x => x.Attempts, 0)
            .SetProperty(x => x.NextAttemptAt, (DateTime?)null)
            .SetProperty(x => x.FailureReason, (string?)null)
            .SetProperty(x => x.WaitingSince, (DateTime?)null)
            .SetProperty(x => x.StuckAlertedAt, (DateTime?)null)
            // a fresh key is a new payout: the customer is told about it too (the amount actually sent)
            .SetProperty(x => x.EmailSentAt, x => newRequestId ? null : x.EmailSentAt)
            // the failed generation's gateway id / ARN do not belong to the next request
            .SetProperty(x => x.Generation, x => newRequestId ? x.Generation + 1 : x.Generation)
            .SetProperty(x => x.AirwallexRefundId, x => newRequestId ? null : x.AirwallexRefundId)
            .SetProperty(x => x.Arn, x => newRequestId ? null : x.Arn)
            // a refund parked because the entitlement changed was never created: the next pass recomputes its amount
            .SetProperty(x => x.RequestedAmount, x => newRequestId || x.FailureReason == "entitlement_changed" ? null : x.RequestedAmount)
            .SetProperty(x => x.UpdatedAt, now)
        );
      if (tx != null)
        await tx.CommitAsync();
      return n == 1;
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to reopen refund {RefundId}", id);
      return e;
    }
  }

  public async Task<Result<bool>> ClaimEmail(Guid id)
  {
    try
    {
      var now = this.Now;
      var n = await db
        .CardRefunds.Where(x => x.Id == id && x.EmailSentAt == null)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.EmailSentAt, now));
      return n == 1;
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to claim the refund email of {RefundId}", id);
      return e;
    }
  }

  public async Task<Result<IReadOnlyList<CardRefund>>> ListOpen(DateTime olderThan, int limit)
  {
    try
    {
      var now = this.Now;
      var rows = await this
        .Joined()
        .Where(t => (t.R.Status == Requested || t.R.Status == Accepted) && t.R.UpdatedAt < olderThan && (t.R.NextAttemptAt == null || t.R.NextAttemptAt <= now))
        .OrderBy(t => t.R.UpdatedAt)
        .Take(limit)
        .ToListAsync();
      IReadOnlyList<CardRefund> l = rows.Select(t => Map(t.R, t.C)).ToList();
      return l.ToResult();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to list open refunds");
      return e;
    }
  }

  public async Task<Result<IReadOnlyList<CardRefund>>> ListByStatus(CardRefundStatus status, int limit)
  {
    try
    {
      var s = (byte)status;
      var rows = await this.Joined().Where(t => t.R.Status == s).OrderBy(t => t.R.UpdatedAt).Take(limit).ToListAsync();
      IReadOnlyList<CardRefund> l = rows.Select(t => Map(t.R, t.C)).ToList();
      return l.ToResult();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to list refunds by status");
      return e;
    }
  }

  public async Task<Result<bool>> Defer(Guid id, int generation, TimeSpan stuckAfter, TimeSpan repeatEvery)
  {
    try
    {
      var now = this.Now;
      // a fixed pause, no attempt counted; the first call records when the wait began
      var n = await db
        .CardRefunds.Where(x => x.Id == id && x.Generation == generation && (x.Status == Requested || x.Status == Accepted))
        .ExecuteUpdateAsync(s =>
          s.SetProperty(x => x.NextAttemptAt, now.AddMinutes(30))
            .SetProperty(x => x.WaitingSince, x => x.WaitingSince ?? now)
            .SetProperty(x => x.UpdatedAt, now)
        );
      if (n != 1)
        return false;
      var cur = await db.CardRefunds.AsNoTracking().Where(x => x.Id == id).Select(x => new { x.WaitingSince, x.StuckAlertedAt }).FirstOrDefaultAsync();
      if (cur?.WaitingSince == null || now - cur.WaitingSince.Value <= stuckAfter)
        return false;
      if (cur.StuckAlertedAt != null && now - cur.StuckAlertedAt.Value < repeatEvery)
        return false;
      // one caller wins the alert (compare-and-set on the value that was read)
      var seen = cur.StuckAlertedAt;
      var won = await db
        .CardRefunds.Where(x => x.Id == id && x.Generation == generation && x.StuckAlertedAt == seen)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.StuckAlertedAt, now));
      return won == 1;
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to defer refund {RefundId}", id);
      return e;
    }
  }

  public async Task<Result<int>> Backoff(Guid id, int generation)
  {
    try
    {
      var now = this.Now;
      var cur = await db.CardRefunds.AsNoTracking().Where(x => x.Id == id).Select(x => x.Attempts).FirstOrDefaultAsync();
      var next = now.AddMinutes(Math.Min(Math.Pow(2, Math.Min(cur + 1, 10)), 60));
      // the count is incremented IN the statement (two concurrent unclear attempts both count)
      await db
        .CardRefunds.Where(x => x.Id == id && x.Generation == generation && (x.Status == Requested || x.Status == Accepted))
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.Attempts, x => x.Attempts + 1).SetProperty(x => x.NextAttemptAt, next).SetProperty(x => x.UpdatedAt, now));
      return await db.CardRefunds.AsNoTracking().Where(x => x.Id == id).Select(x => x.Attempts).FirstOrDefaultAsync();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to back off refund {RefundId}", id);
      return e;
    }
  }
}
