using App.Utility;
using CSharp_Result;
using Domain.Booking;
using Domain.Exceptions;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Bookings.Data;

public partial class BookingRepository
{
  private static async Task<Result<T>> SafetyRun<T>(Func<Task<Result<T>>> work)
  {
    try { return await work(); }
    catch (Exception e) { return e; }
  }

  public Task<Result<Booking?>> GetForTransition(string? userId, Guid id) => SafetyRun<Booking?>(async () =>
  {
    var row = await BookingMultiSlotSafety.Lock(db, id);
    if (row == null || (userId != null && row.UserId != userId))
      return (Booking?)null;
    return await this.Get(userId, id);
  });

  public Task<Result<Unit>> CheckBuying(Guid id, TimeOnly? time, DateTimeOffset now) => SafetyRun<Unit>(async () =>
  {
    var row = await db.Bookings.Include(x => x.Party).SingleOrDefaultAsync(x => x.Id == id);
    if (row == null)
      return new NotFoundException(typeof(BookingPrincipal), id.ToString());
    return await BookingMultiSlotSafety.CheckClaim(db, row, time, now);
  });

  public Task<Result<BookingPrincipal?>> StartBuying(Guid id, TimeOnly? time, Guid attemptId) =>
    SafetyRun<BookingPrincipal?>(async () =>
    {
      var row = await BookingMultiSlotSafety.Lock(db, id);
      var lockedNow = (safetyClock ?? TimeProvider.System).GetUtcNow();
      if (row == null)
        return (BookingPrincipal?)null;
      var acceptable = await BookingMultiSlotSafety.CheckClaim(db, row, time, lockedNow);
      if (acceptable.IsFailure())
        return acceptable.FailureOrDefault()!;
      if (BookingMultiSlotSafety.IsFeature(row) && time is { } train
        && !BookingSlotRules.IsOpen(row.Date, train, (safetyClock ?? TimeProvider.System).GetUtcNow()))
        return MultiSlotBooking.Refuse("slot_not_acceptable", "This time passed its closing cutoff before adoption");
      await BookingMultiSlotSafety.StartBuying(db, row, time, attemptId);
      row.UpdateData(new BookingStatus { Status = BookStatus.Buying, CompletedAt = null });
      await db.SaveChangesAsync();
      return row.ToPrincipal();
    });

  public Task<Result<Unit>> RecomputeParty(Guid id) => SafetyRun<Unit>(async () =>
  {
    var row = await BookingMultiSlotSafety.Lock(db, id);
    if (row != null)
    {
      await BookingMultiSlotSafety.RecomputePin(db, row);
      await db.SaveChangesAsync();
    }
    return new Unit();
  });

  public Task<Result<bool>> RecomputePartyChanged(Guid id) => SafetyRun<bool>(async () =>
  {
    var row = await BookingMultiSlotSafety.Lock(db, id);
    if (row == null)
      return false;
    var changed = await BookingMultiSlotSafety.RecomputePin(db, row);
    await db.SaveChangesAsync();
    return changed;
  });

  public Task<Result<BookingPrincipal?>> WritePayFence(Guid id, Guid attemptId, Guid payToken, DateTimeOffset now) =>
    SafetyRun<BookingPrincipal?>(async () =>
    {
      var row = await BookingMultiSlotSafety.Lock(db, id);
      var lockedNow = (safetyClock ?? TimeProvider.System).GetUtcNow();
      if (row == null)
        return new NotFoundException(typeof(BookingPrincipal), id.ToString());
      if (!BookingMultiSlotSafety.IsFeature(row) || attemptId == Guid.Empty || payToken == Guid.Empty
        || row.BuyAttemptId != attemptId || row.Status != (byte)BookStatus.Buying || row.BookingNo != null)
        return MultiSlotBooking.Refuse("stale", "The pay grant requires the current uncaptured buying attempt");
      if (row.PayToken != null || row.PayStartedAt != null)
        return MultiSlotBooking.Refuse(row.PayToken == payToken ? "already_granted" : "pay_started",
          "The pay grant has already been issued");
      var protectedPassenger = await BookingMultiSlotSafety.CheckPassengerProtection(db, row, lockedNow);
      if (protectedPassenger.IsFailure())
        return protectedPassenger.FailureOrDefault()!;
      var grantNow = (safetyClock ?? TimeProvider.System).GetUtcNow();
      if (!BookingSlotRules.IsOpen(row.Date, row.Time, grantNow)
        || !BookingSlotRules.EffectiveOptions(row.Time, row.SlotOptions, row.Party?.PinnedTime).Contains(row.Time))
        return MultiSlotBooking.Refuse("slot_not_acceptable", "The attempt time is no longer open");
      row.PayStartedAt = grantNow.UtcDateTime;
      row.PayToken = payToken;
      await db.SaveChangesAsync();
      return row.ToPrincipal();
    });

  public Task<Result<Unit>> ClearPayFence(Guid id, Guid attemptId, Guid payToken) => SafetyRun<Unit>(async () =>
  {
    var row = await BookingMultiSlotSafety.Lock(db, id);
    if (row == null || !BookingMultiSlotSafety.IsFeature(row)
      || row.Status != (byte)BookStatus.Buying || row.BookingNo != null || row.BuyAttemptId != attemptId
      || (row.PayToken != null && row.PayToken != payToken))
      return MultiSlotBooking.Refuse("stale", "The pay abort no longer owns a live attempt");
    if (await db.BookingAttemptEvidence.AnyAsync(e => e.BookingId == id
      && e.Kind == "verified" && e.AttemptId == attemptId))
      return MultiSlotBooking.Refuse("stale", "Ticket evidence prevents aborting this attempt");
    row.PayToken = null;
    row.PayStartedAt = null;
    await db.SaveChangesAsync();
    return new Unit();
  });

  public Task<Result<Unit>> CheckFeatureCompletion(Guid id, TimeOnly? train, string bookingNo,
    string ticketNo, Guid? attemptId, Guid? payToken, bool machine) => SafetyRun<Unit>(async () =>
  {
    var row = await BookingMultiSlotSafety.Lock(db, id);
    if (row == null || !BookingMultiSlotSafety.IsFeature(row))
      return new Unit();
    bookingNo = KtmbTicketIdentifier.Normalize(bookingNo);
    ticketNo = KtmbTicketIdentifier.Normalize(ticketNo);
    if ((attemptId != null && attemptId != row.BuyAttemptId) || (machine && attemptId == null))
      return MultiSlotBooking.Refuse("stale", "Completion requires the current buy attempt");
    if (train == null)
      return MultiSlotBooking.Refuse("slot_required", "Completion must name the ticket's train time");
    if (row.Party?.PinnedTime is { } pin && pin != train)
      return MultiSlotBooking.Refuse("party_pinned", "The party is pinned to another train");
    if (!BookingSlotRules.EffectiveOptions(row.Time, row.SlotOptions, row.Party?.PinnedTime).Contains(train.Value))
      return MultiSlotBooking.Refuse("slot_not_acceptable", "The ticket's train is not an accepted time");
    var grantHolder = machine && HoldsPayGrant(row, attemptId, payToken, train.Value);
    var verified = await db.BookingAttemptEvidence.AnyAsync(e => e.BookingId == id
      && e.AttemptId == row.BuyAttemptId && e.Kind == "verified"
      && e.Train == train && e.BookingNumber == bookingNo && e.TicketNumber == ticketNo);
    if (!grantHolder && !verified)
      return MultiSlotBooking.Refuse("evidence_required", "Completion requires verified evidence for this attempt and ticket");
    var owned = await BookingMultiSlotSafety.OwnTicket(db, row, bookingNo, ticketNo, row.BuyAttemptId);
    if (owned.IsFailure())
      return owned.FailureOrDefault()!;
    row.Time = train.Value;
    if (row.Party != null && row.Party.PinnedTime == null)
    {
      row.Party.PinnedTime = train;
      row.Party.PinnedByBookingId = id;
    }
    await db.SaveChangesAsync();
    return new Unit();
  });

  public Task<Result<BookingAttemptEvidence>> RecordAttemptEvidence(Guid id, Guid attemptId,
    Guid? payToken, BookingAttemptEvidenceRequest request) => SafetyRun<BookingAttemptEvidence>(async () =>
  {
    var row = await BookingMultiSlotSafety.Lock(db, id);
    if (row == null)
      return new NotFoundException(typeof(BookingPrincipal), id.ToString());
    if (!BookingMultiSlotSafety.IsFeature(row))
      return MultiSlotBooking.Refuse("feature_required", "Attempt evidence is only supported for multi-slot or party bookings");
    if (attemptId == Guid.Empty || string.IsNullOrWhiteSpace(request.BookingNumber)
      || string.IsNullOrWhiteSpace(request.TicketNumber)
      || request.BookingNumber.Length > 128 || request.TicketNumber.Length > 128
      || request.Kind is not ("observed" or "verified"))
      return new BookingSubmitException(400, "invalid_evidence", "Evidence requires an attempt, train and bounded ticket identifiers");
    request = request with
    { BookingNumber = KtmbTicketIdentifier.Normalize(request.BookingNumber), TicketNumber = KtmbTicketIdentifier.Normalize(request.TicketNumber) };
    var terminal = row.Status is (byte)BookStatus.Completed or (byte)BookStatus.Terminated
      or (byte)BookStatus.Refunded or (byte)BookStatus.Cancelled or (byte)BookStatus.Duplicate;
    var alreadyRecorded = row.BuyAttemptId == attemptId && KtmbTicketIdentifier.Normalize(row.BookingNo) == request.BookingNumber
      && KtmbTicketIdentifier.Normalize(row.TicketNo) == request.TicketNumber && row.Time == request.Train;
    // A retained grant on an ended booking proves only its already recorded
    // ticket. A late report must never reserve an unrelated ticket's ownership.
    var verified = request.Kind == "verified" && HoldsPayGrant(row, attemptId, payToken, request.Train)
      && (!terminal || alreadyRecorded);
    var contested = false;
    if (verified)
    {
      var owned = await BookingMultiSlotSafety.OwnTicket(db, row, request.BookingNumber,
        request.TicketNumber, attemptId);
      if (owned.IsFailure())
      {
        if (owned.FailureOrDefault() is not BookingSubmitException { Code: "ticket_owned" })
          return owned.FailureOrDefault()!;
        // Keep a disputed proof as an observation. The caller can acknowledge
        // durable evidence, while completion still refuses the ownership clash.
        contested = true;
        verified = false;
      }
    }
    var kind = verified ? "verified" : "observed";
    var stale = attemptId != row.BuyAttemptId || terminal
      || (row.Status == (byte)BookStatus.Pending && row.LastBuyingAt != null);
    var evidenceNow = (safetyClock ?? TimeProvider.System).GetUtcNow();
    var unresolved = (contested || (stale && !alreadyRecorded))
      && BookingPurchaseTiming.LeadTime(row.Date, row.LastSlotTime ?? row.Time, evidenceNow) > TimeSpan.Zero;
    // A live observation can become stale later. Preserve the original and
    // append one unresolved marker; never mutate append-only proof or lose a
    // later incident merely because the ticket numbers were seen before.
    var existing = await db.BookingAttemptEvidence.AsNoTracking().FirstOrDefaultAsync(e =>
      e.BookingId == id && e.AttemptId == attemptId && e.Train == request.Train
      && e.BookingNumber == request.BookingNumber && e.TicketNumber == request.TicketNumber && e.Kind == kind
      && (!unresolved || e.Unreconciled));
    if (existing != null)
      return EvidencePrincipal(existing);
    var evidence = new BookingAttemptEvidenceData
    {
      Id = Guid.NewGuid(), BookingId = id, AttemptId = attemptId,
      PayToken = verified ? payToken : null, Kind = kind, Train = request.Train,
      BookingNumber = request.BookingNumber, TicketNumber = request.TicketNumber,
      CreatedAt = evidenceNow.UtcDateTime, Unreconciled = unresolved,
    };
    db.BookingAttemptEvidence.Add(evidence);
    if (unresolved) BookingCdcOutbox.Enqueue(db, row.Id, "pin");
    await db.SaveChangesAsync();
    await BookingMultiSlotSafety.RecomputePin(db, row);
    await db.SaveChangesAsync();
    if (unresolved)
      logger.LogError("Unreconciled ticket evidence recorded for booking {BookingId}, attempt {AttemptId}; staff review required",
        id, attemptId);
    return EvidencePrincipal(evidence);
  });

  public Task<Result<IReadOnlyList<BookingAttemptEvidence>>> AttemptEvidence(Guid id, Guid attemptId) =>
    SafetyRun<IReadOnlyList<BookingAttemptEvidence>>(async () =>
      (await db.BookingAttemptEvidence.AsNoTracking().Where(e => e.BookingId == id && e.AttemptId == attemptId)
        .OrderBy(e => e.CreatedAt).ThenBy(e => e.Id).ToArrayAsync()).Select(EvidencePrincipal).ToArray());

  private static BookingAttemptEvidence EvidencePrincipal(BookingAttemptEvidenceData e) =>
    new(e.Id, e.BookingId, e.AttemptId, e.Train, e.BookingNumber, e.TicketNumber,
      e.Kind, new DateTimeOffset(DateTime.SpecifyKind(e.CreatedAt, DateTimeKind.Utc)), e.Unreconciled);

  private static bool HoldsPayGrant(BookingData row, Guid? attempt, Guid? token, TimeOnly train) =>
    attempt != null && attempt == row.BuyAttemptId && token != null && token == row.PayToken
    && row.PayStartedAt != null && train == row.Time;
}
