using App.StartUp.Database;
using CSharp_Result;
using Domain.Card;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Cards.Data;

public class BookingPaymentReader(MainDbContext db, ILogger<BookingPaymentReader> logger) : IBookingPaymentReader
{
  public async Task<Result<IReadOnlyDictionary<Guid, BookingPaymentSummary>>> Summaries(
    IReadOnlyCollection<(Guid BookingId, string UserId)> bookings
  )
  {
    try
    {
      var owners = bookings.GroupBy(b => b.BookingId).ToDictionary(g => g.Key, g => g.First().UserId);
      if (owners.Count == 0)
        return new Result<IReadOnlyDictionary<Guid, BookingPaymentSummary>>(new Dictionary<Guid, BookingPaymentSummary>());
      var ids = owners.Keys.ToArray();
      // the card is joined on the charge's own SavedCardId (the card actually used), never the user's current card
      var rows = await (
        from c in db.CardCharges.AsNoTracking()
        where ids.Contains(c.BookingId)
        join s in db.SavedCards.AsNoTracking() on c.SavedCardId equals s.Id into cards
        from s in cards.DefaultIfEmpty()
        select new
        {
          Charge = c,
          Card = s,
        }
      ).ToListAsync();
      // the booking's refund to the card (one per booking): the amount shown is what is actually being sent
      var refunds = (
        await db.CardRefunds.AsNoTracking()
          .Where(r => ids.Contains(r.BookingId))
          .Select(r => new { r.BookingId, r.UserId, r.Status, r.Amount, r.RequestedAmount, r.FailureReason })
          .ToListAsync()
      )
        .Where(r => owners[r.BookingId] == r.UserId)
        .ToDictionary(r => r.BookingId, r => new BookingRefundView((CardRefundStatus)r.Status, r.RequestedAmount ?? r.Amount, r.FailureReason));
      var result = rows
        .Where(r => owners[r.Charge.BookingId] == r.Charge.UserId)
        .GroupBy(r => r.Charge.BookingId)
        .ToDictionary(
          g => g.Key,
          g =>
            BookingPaymentSummaries.Summarize(
              g.Select(r =>
                // a card that is not the owner's is never shown
                r.Card?.UserId == r.Charge.UserId
                  ? new ChargedCard(r.Charge.ToDomain(), r.Card.Brand, r.Card.Last4)
                  : new ChargedCard(r.Charge.ToDomain(), null, null)
              ),
              refunds.GetValueOrDefault(g.Key)
            )
        );
      return new Result<IReadOnlyDictionary<Guid, BookingPaymentSummary>>(result);
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to read card payment summaries");
      return e;
    }
  }
}
