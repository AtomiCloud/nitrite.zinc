using System.Text.Json;
using App.Utility;
using CSharp_Result;
using Domain.Booking;
using Domain.Card;
using Domain.Exceptions;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Bookings.Data;

// The payment-check audit trail of feature rows and the proven "KTMB did not take the money" resolution.
public partial class BookingRepository
{
  // Appends one audit line. No row lock and no status guard: it is a record, never a transition, and it must stay
  // writable whatever the row's status is. Nothing here updates or deletes a line.
  public Task<Result<BookingPaymentCheck>> RecordPaymentCheck(Guid id, Guid attemptId,
    BookingPaymentCheckRequest request) => SafetyRun<BookingPaymentCheck>(async () =>
  {
    var row = await db.Bookings.AsNoTracking().Where(x => x.Id == id)
      .Select(x => new { Feature = x.SlotOptions != null || x.PartyId != null }).FirstOrDefaultAsync();
    if (row == null)
      return new NotFoundException(typeof(BookingPrincipal), id.ToString());
    if (!row.Feature)
      return MultiSlotBooking.Refuse("feature_required", "Payment checks are only supported for multi-slot or party bookings");
    var problem = attemptId == Guid.Empty ? "attemptId must not be empty" : BookingPaymentChecks.Problem(request);
    if (problem != null)
      return BookingPaymentChecks.Invalid(problem);
    // A check that says the money was taken or paid must not interleave with the not-paid resolution: take the same
    // booking row lock it takes (the last lock of its order, held alone here, so no deadlock) until this commits.
    if (request.Outcome is "paid" or "money_taken")
      await db.Database.ExecuteSqlRawAsync("SELECT 1 FROM \"Bookings\" WHERE \"Id\" = {0} FOR UPDATE", [id]);
    var data = new BookingPaymentCheckData
    {
      Id = Guid.NewGuid(), BookingId = id, AttemptId = attemptId,
      CheckedAt = (safetyClock ?? TimeProvider.System).GetUtcNow().UtcDateTime,
      Outcome = request.Outcome!, Reason = request.Reason!, Detail = BookingPaymentChecks.Serialize(request.Detail),
    };
    db.BookingPaymentChecks.Add(data);
    await db.SaveChangesAsync();
    return PaymentCheckPrincipal(data);
  });

  public Task<Result<IReadOnlyList<BookingPaymentCheck>>> PaymentChecks(Guid id, Guid? attemptId) =>
    SafetyRun<IReadOnlyList<BookingPaymentCheck>>(async () =>
    {
      if (!await db.Bookings.AsNoTracking().AnyAsync(x => x.Id == id))
        return new NotFoundException(typeof(BookingPrincipal), id.ToString());
      var rows = await db.BookingPaymentChecks.AsNoTracking()
        .Where(c => c.BookingId == id && (attemptId == null || c.AttemptId == attemptId))
        .OrderBy(c => c.CheckedAt).ThenBy(c => c.Id).ToArrayAsync();
      return rows.Select(PaymentCheckPrincipal).ToArray();
    });

  // The decision that reopens a fenced row KTMB may have charged, so it is the strictest transition of the file.
  // Everything is re-read under the row lock (the same lock every other writer of the attempt takes), in this order:
  // the row still owns the unclear attempt (stale), no ticket evidence of ANY kind exists for the attempt
  // (evidence_exists: a ticket was seen and humans decide), the attempt's train is not about to leave and the fence is not too old (past_cutoff),
  // the proof holds (invalid_proof). Only then, in the one
  // surrounding transaction: the audit line and the cleared fence.
  public Task<Result<Unit>> ResolveKtmbNotPaid(Guid id, Guid attemptId, Guid payToken, KtmbNotPaidProof proof,
    TimeSpan departureBuffer, TimeSpan maxAge) =>
    SafetyRun<Unit>(async () =>
    {
      var row = await BookingMultiSlotSafety.Lock(db, id);
      if (row == null)
        return new NotFoundException(typeof(BookingPrincipal), id.ToString());
      if (!BookingMultiSlotSafety.IsFeature(row) || attemptId == Guid.Empty || payToken == Guid.Empty
        || row.Status != (byte)BookStatus.Recovering || row.BookingNo != null || row.BuyAttemptId != attemptId
        || row.PayStartedAt == null || row.PayToken != payToken)
        return MultiSlotBooking.Refuse("stale", "The row is not a recovering feature booking holding this attempt's pay fence");
      if (await db.BookingAttemptEvidence.AnyAsync(e => e.BookingId == id && e.AttemptId == attemptId))
        return MultiSlotBooking.Refuse("evidence_exists", "Ticket evidence exists for this attempt; staff must decide");
      // tin itself reported the money as paid or taken for this attempt: a later, contradicting proof never wins
      if (await db.BookingPaymentChecks.AnyAsync(c => c.BookingId == id && c.AttemptId == attemptId
        && (c.Outcome == "paid" || c.Outcome == "money_taken")))
        return MultiSlotBooking.Refuse("evidence_exists", "A payment check of this attempt reported the money as paid or taken; staff must decide");
      // a card the gateway captured or started to capture is money that was taken; never reopen over it
      var taken = new[] { CardChargeState.Capturing, CardChargeState.Captured, CardChargeState.CaptureFailed, CardChargeState.Refunded }
        .Select(s => (byte)s).ToArray();
      if (await db.CardCharges.AnyAsync(c => c.BookingId == id && taken.Contains(c.State)))
        return MultiSlotBooking.Refuse("stale", "The card of this booking was captured");
      var now = (safetyClock ?? TimeProvider.System).GetUtcNow();
      // the attempt's train (Date + Time are the attempt's), judged with the server clock under the row lock
      if (KtmbNotPaidRules.PastCutoff(row.Date, row.Time, now, departureBuffer))
        return KtmbNotPaidRules.PastCutoffRefusal();
      var payStartedAt = new DateTimeOffset(DateTime.SpecifyKind(row.PayStartedAt.Value, DateTimeKind.Utc));
      // an unclear payment older than the limit is for humans, whatever tin's own deadline says
      if (KtmbNotPaidRules.TooOld(payStartedAt, now, maxAge))
        return KtmbNotPaidRules.PastCutoffRefusal();
      if (proof.Problem(payStartedAt, now) is { } problem)
        return KtmbNotPaidProof.Invalid(problem);
      db.BookingPaymentChecks.Add(new BookingPaymentCheckData
      {
        Id = Guid.NewGuid(), BookingId = id, AttemptId = attemptId, CheckedAt = now.UtcDateTime,
        Outcome = BookingPaymentChecks.NotPaid, Reason = BookingPaymentChecks.KtmbWalletUnchanged,
        Detail = JsonSerializer.Serialize(proof),
      });
      row.PayToken = null;
      row.PayStartedAt = null;
      await db.SaveChangesAsync();
      return new Unit();
    });

  private static BookingPaymentCheck PaymentCheckPrincipal(BookingPaymentCheckData c) =>
    new(c.Id, c.BookingId, c.AttemptId, new DateTimeOffset(DateTime.SpecifyKind(c.CheckedAt, DateTimeKind.Utc)),
      c.Outcome, c.Reason, BookingPaymentChecks.Parse(c.Detail));
}
