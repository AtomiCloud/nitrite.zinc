using System.Text.Json;
using CSharp_Result;
using Domain.Card;
using Domain.Cost;
using Domain.Schedule;
using Domain.Timings;
using Domain.User;

namespace Domain.Booking;

public class SubmitService(
  IBookingSubmissionRepository submissions,
  IBookingCreateCore creator,
  IBookingRepository bookings,
  ICardRepository cards,
  IUserRepository users,
  ICostCalculator costs,
  ITimingRepository timings,
  IScheduleRepository schedules,
  IPrioritySettingsRepository prioritySettings,
  ITransactionManager transaction,
  IBookingCdcRepository cdc,
  TimeProvider? timeProvider = null,
  Domain.PayNow.IPayNowOrderRepository? payNowOrders = null
) : IBookingSubmitService
{
  private TimeProvider Clock { get; } = timeProvider ?? TimeProvider.System;

  public static Result<Unit> ValidateCount(int count, int maxLines) =>
    count >= 1 && count <= Math.Min(10, maxLines)
      ? new Unit()
      : new BookingSubmitException(400, "too_many_lines", "Submit between 1 and 10 separate bookings");

  public Task<Result<BookingLinesQuote>> Quote(string userId, IReadOnlyList<BookingSubmitLine> lines,
    string[]? callerTokenRoles, int maxLines, bool payNow = false) =>
    Task.FromResult(ValidateCount(lines.Count, maxLines))
      .ThenAwait(_ => this.Evaluate(userId, lines, callerTokenRoles, null, payNow));

  public async Task<Result<PayNowSubmitted>> SubmitPayNow(string userId, string key, string requestHash,
    BookingSubmitRequest request, string[]? callerTokenRoles, int maxLines, Func<Task<Result<Domain.PayNow.PayNowPayee?>>> payee,
    TimeSpan ttl, string currency)
  {
    var validKey = ValidateKey(key);
    if (validKey.IsFailure()) return validKey.FailureOrDefault()!;
    if (payNowOrders == null)
      return new BookingSubmitException(404, "paynow_unavailable", "PayNow is not available");

    // the same transaction shape as Submit: READ COMMITTED under the user row lock, then the sorted slot locks.
    // Nothing is told to tin: the bookings join the queue (and wake it) only when the order is paid.
    return await transaction.StartReadCommitted<PayNowSubmitted>(async () =>
    {
      var live = await submissions.LockUser(userId);
      if (live.IsFailure()) return live.FailureOrDefault()!;
      if (!live.Get()) return new BookingSubmitException(422, "user_unavailable", "Account is unavailable");

      var previous = await submissions.Get(userId, key);
      if (previous.IsFailure()) return previous.FailureOrDefault()!;
      if (previous.Get() is { } stored)
        return Replayed(stored, requestHash)
          .Then(r => new PayNowSubmitted(r.Deserialize<BookingSubmitResponse>()!.SubmissionId, false), Errors.MapNone);

      // a NEW order needs somewhere to send refunds; read only now (a replay keeps the payee snapshotted on its
      // order, and never depends on the profile, nor on reading it)
      var profile = await payee();
      if (profile.IsFailure()) return profile.FailureOrDefault()!;
      if (profile.Get() is not { } target)
        return new BookingSubmitException(422, "paynow_profile_required",
          "Add your PayNow details (legal name and mobile number) first: refunds are sent there");

      var count = ValidateCount(request.Lines.Count, maxLines);
      if (count.IsFailure()) return count.FailureOrDefault()!;
      if (!BookingPriceQuote.IsCanonical(request.ExpectedTotal)
        || request.Lines.Any(l => l.ExpectedCost == null || !BookingPriceQuote.IsCanonical(l.ExpectedCost)))
        return new BookingSubmitException(400, "invalid_quote", "Confirm the cost of each separate booking and the total");

      var locked = await submissions.LockSlots(request.Lines);
      if (locked.IsFailure()) return locked.FailureOrDefault()!;
      var quoted = await this.Evaluate(userId, request.Lines, callerTokenRoles, null, payNow: true);
      if (quoted.IsFailure()) return quoted.FailureOrDefault()!;
      var quote = quoted.Get();
      if (quote.Lines.Any(l => l.Problems.Count > 0))
        return new BookingSubmitException(422, "line_problems", "Cannot create these separate bookings", quote.Lines);
      var total = decimal.Parse(quote.Total, System.Globalization.CultureInfo.InvariantCulture);
      if (BookingPriceQuote.Validate(total, request.ExpectedTotal).IsFailure())
        return new BookingSubmitException(422, "price_changed", "The total for these separate bookings has changed", quote.Lines);
      if (total <= 0)
        return new BookingSubmitException(422, "invalid_quote", "A PayNow order needs an amount to pay");

      var id = Guid.NewGuid();
      var ids = new List<Guid>();
      var response = new BookingSubmitResponse(id, ids, request.Lines.Count, quote.Total,
        $"{request.Lines.Count} separate bookings");
      var envelope = new StoredBookingSubmission(requestHash, response);
      var saved = await submissions.Create(id, userId, key, null, envelope);
      if (saved.IsFailure()) return saved.FailureOrDefault()!;
      for (var i = 0; i < request.Lines.Count; i++)
      {
        var line = request.Lines[i];
        var price = quote.Lines[i];
        // the ledger holds the ticket price; the order's amount adds each line's PriorityFee once
        var booking = await creator.CreateCore(userId, price.Price.Final, line.Booking,
          price.Price, PaymentMethod.PayNow);
        if (booking.IsFailure())
        {
          if (booking.FailureOrDefault() is Domain.Exceptions.InvalidBookingOperationException)
          {
            var changed = quote.Lines.Select(q => q.Index == i
              ? q with { Problems = [.. q.Problems, "past_cutoff"] } : q).ToArray();
            return new BookingSubmitException(422, "line_problems", "Cannot create these separate bookings", changed);
          }
          return booking.FailureOrDefault()!;
        }
        var attached = await submissions.Attach(booking.Get().Id, id, line.Priority, price.PriorityFee);
        if (attached.IsFailure()) return attached.FailureOrDefault()!;
        ids.Add(booking.Get().Id);
      }
      saved = await submissions.StoreResponse(id, envelope);
      if (saved.IsFailure()) return saved.FailureOrDefault()!;

      var now = this.Clock.GetUtcNow().UtcDateTime;
      var order = await payNowOrders.Create(new Domain.PayNow.PayNowOrderCreate
      {
        Id = id,
        UserId = userId,
        Amount = total,
        Currency = currency,
        ExpiresAt = Domain.PayNow.PayNowExpiry.For(now, ttl, request.Lines.Select(l => l.Booking)),
        Payee = target,
      });
      if (order.IsFailure()) return order.FailureOrDefault()!;
      return new PayNowSubmitted(id, true);
    });
  }

  public async Task<Result<BookingSubmitResponse>> Submit(string userId, string key, string requestHash,
    BookingSubmitRequest request, string[]? callerTokenRoles, int maxLines)
  {
    var validKey = ValidateKey(key);
    if (validKey.IsFailure()) return validKey.FailureOrDefault()!;

    var created = false;
    // READ COMMITTED is essential: a waiter re-reads the committed submission/card/slot
    // after acquiring the user/slot lock, rather than keeping an older RR snapshot.
    var result = await transaction.StartReadCommitted<BookingSubmitResponse>(async () =>
    {
      var live = await submissions.LockUser(userId);
      if (live.IsFailure()) return live.FailureOrDefault()!;
      if (!live.Get()) return new BookingSubmitException(422, "user_unavailable", "Account is unavailable");

      var previous = await submissions.Get(userId, key);
      if (previous.IsFailure()) return previous.FailureOrDefault()!;
      if (previous.Get() is { } stored)
        return Replayed(stored, requestHash).Then(r => r.Deserialize<BookingSubmitResponse>()!, Errors.MapNone);

      var count = ValidateCount(request.Lines.Count, maxLines);
      if (count.IsFailure()) return count.FailureOrDefault()!;
      if (!BookingPriceQuote.IsCanonical(request.ExpectedTotal)
        || request.Lines.Any(l => l.ExpectedCost == null || !BookingPriceQuote.IsCanonical(l.ExpectedCost)))
        return new BookingSubmitException(400, "invalid_quote", "Confirm the cost of each separate booking and the total");
      var card = await cards.GetCurrent(userId);
      if (card.IsFailure()) return card.FailureOrDefault()!;
      if (card.Get() is not { Status: SavedCardStatus.Active } active)
        return new BookingSubmitException(422, "card_required", "Save an active card before submitting separate bookings");

      var locked = await submissions.LockSlots(request.Lines);
      if (locked.IsFailure()) return locked.FailureOrDefault()!;
      var quoted = await this.Evaluate(userId, request.Lines, callerTokenRoles, active);
      if (quoted.IsFailure()) return quoted.FailureOrDefault()!;
      var quote = quoted.Get();
      if (quote.Lines.Any(l => l.Problems.Count > 0))
        return new BookingSubmitException(422, "line_problems", "Cannot create these separate bookings", quote.Lines);
      if (BookingPriceQuote.Validate(decimal.Parse(quote.Total, System.Globalization.CultureInfo.InvariantCulture), request.ExpectedTotal).IsFailure())
        return new BookingSubmitException(422, "price_changed", "The total for these separate bookings has changed", quote.Lines);

      var id = Guid.NewGuid();
      var ids = new List<Guid>();
      var response = new BookingSubmitResponse(id, ids, request.Lines.Count, quote.Total,
        $"{request.Lines.Count} separate bookings");
      var envelope = new StoredBookingSubmission(requestHash, response);
      var saved = await submissions.Create(id, userId, key, active.Id, envelope);
      if (saved.IsFailure()) return saved.FailureOrDefault()!;
      for (var i = 0; i < request.Lines.Count; i++)
      {
        var line = request.Lines[i];
        var price = quote.Lines[i];
        // The ledger holds the ticket price; the card buyer adds PriorityFee once.
        var booking = await creator.CreateCore(userId, price.Price.Final, line.Booking,
          price.Price, PaymentMethod.Card);
        if (booking.IsFailure())
        {
          if (booking.FailureOrDefault() is Domain.Exceptions.InvalidBookingOperationException)
          {
            var changed = quote.Lines.Select(q => q.Index == i
              ? q with { Problems = [.. q.Problems, "past_cutoff"] } : q).ToArray();
            return new BookingSubmitException(422, "line_problems", "Cannot create these separate bookings", changed);
          }
          return booking.FailureOrDefault()!;
        }
        var attached = await submissions.Attach(booking.Get().Id, id, line.Priority, price.PriorityFee);
        if (attached.IsFailure()) return attached.FailureOrDefault()!;
        ids.Add(booking.Get().Id);
      }
      saved = await submissions.StoreResponse(id, envelope);
      if (saved.IsFailure()) return saved.FailureOrDefault()!;
      created = true;
      return response;
    });
    // Post-commit hook. Receipt email delivery is deliberately outside this release.
    if (result.IsSuccess() && created)
      await cdc.Add("create");
    return result;
  }

  public async Task<Result<bool>> KeyReusedWithDifferentRequest(string userId, string key, string requestHash)
  {
    if (string.IsNullOrWhiteSpace(key) || key.Length > 128)
      return false;
    var previous = await submissions.Get(userId, key);
    if (previous.IsFailure()) return previous.FailureOrDefault()!;
    return previous.Get() is { } stored && stored.RequestHash != requestHash;
  }

  // 1-128 characters, shared by submit-lines and purchase.
  public static Result<Unit> ValidateKey(string? key) =>
    string.IsNullOrWhiteSpace(key) || key.Length > 128
      ? new BookingSubmitException(400, "invalid_idempotency_key", "Supply an Idempotency-Key of 1 to 128 characters")
      : new Unit();

  // Same key and same request body: the stored result. Same key, different body: 409.
  private static Result<JsonElement> Replayed(StoredIdempotency stored, string requestHash) =>
    stored.RequestHash == requestHash
      ? stored.Result
      : new BookingSubmitException(409, "idempotency_conflict", "Idempotency-Key was used for a different request");

  public async Task<Result<BookingPrincipal?>> FindPurchase(string userId, string key, string requestHash)
  {
    var validKey = ValidateKey(key);
    if (validKey.IsFailure()) return validKey.FailureOrDefault()!;
    var previous = await submissions.Get(userId, key);
    if (previous.IsFailure()) return previous.FailureOrDefault()!;
    return previous.Get() is { } stored
      ? await this.ReplayPurchase(userId, stored, requestHash)
      : (BookingPrincipal?)null;
  }

  private async Task<Result<BookingPrincipal?>> ReplayPurchase(string userId, StoredIdempotency stored, string requestHash)
  {
    var replay = Replayed(stored, requestHash);
    if (replay.IsFailure()) return replay.FailureOrDefault()!;
    var bookingId = replay.Get().Deserialize<PurchaseResponse>()!.BookingId;
    var booking = await bookings.Get(userId, bookingId);
    if (booking.IsFailure()) return booking.FailureOrDefault()!;
    return booking.Get() is { } found
      ? found.Principal
      : new Domain.Exceptions.NotFoundException(typeof(BookingPrincipal), bookingId.ToString());
  }

  public async Task<Result<BookingPrincipal>> Purchase(string userId, string key, string requestHash,
    decimal cost, BookingRecord record, BookingPriceBreakdown? breakdown, PaymentMethod paymentMethod)
  {
    var validKey = ValidateKey(key);
    if (validKey.IsFailure()) return validKey.FailureOrDefault()!;
    var timing = BookingPurchaseTiming.Validate(record, this.Clock.GetUtcNow());
    if (timing.IsFailure()) return timing.FailureOrDefault()!;

    var created = false;
    // Same transaction shape as Submit: READ COMMITTED under the live user row lock, so a concurrent identical
    // retry waits, then re-reads the committed key and replays instead of creating a second booking.
    var result = await transaction.StartReadCommitted<BookingPrincipal>(async () =>
    {
      var live = await submissions.LockUser(userId);
      if (live.IsFailure()) return live.FailureOrDefault()!;
      if (!live.Get()) return new BookingSubmitException(422, "user_unavailable", "Account is unavailable");

      var previous = await submissions.Get(userId, key);
      if (previous.IsFailure()) return previous.FailureOrDefault()!;
      if (previous.Get() is { } stored)
      {
        var replay = await this.ReplayPurchase(userId, stored, requestHash);
        if (replay.IsFailure()) return replay.FailureOrDefault()!;
        return replay.Get()!;
      }

      if (paymentMethod == PaymentMethod.Wallet)
      {
        var wallet = await submissions.LockWallet(userId);
        if (wallet.IsFailure()) return wallet.FailureOrDefault()!;
      }
      var booking = await creator.CreateCore(userId, cost, record, breakdown, paymentMethod);
      if (booking.IsFailure()) return booking.FailureOrDefault()!;
      Guid? cardId = null;
      if (paymentMethod == PaymentMethod.Card)
      {
        var current = await cards.GetCurrent(userId);
        if (current.IsFailure()) return current.FailureOrDefault()!;
        cardId = current.Get()?.Id;
      }
      var saved = await submissions.CreatePurchase(Guid.NewGuid(), userId, key, cardId, cost,
        new StoredPurchase(requestHash, new PurchaseResponse(booking.Get().Id)));
      if (saved.IsFailure()) return saved.FailureOrDefault()!;
      created = true;
      return booking.Get();
    });
    // Post-commit hook, like Create.
    if (result.IsSuccess() && created)
      await cdc.Add("create");
    return result;
  }

  private async Task<Result<BookingLinesQuote>> Evaluate(string userId,
    IReadOnlyList<BookingSubmitLine> lines, string[]? callerTokenRoles, SavedCard? card = null, bool payNow = false)
  {
    var user = await users.GetById(userId);
    if (user.IsFailure()) return user.FailureOrDefault()!;
    if (user.Get() is not { Principal.WipedAt: null })
      return new BookingSubmitException(422, "user_unavailable", "Account is unavailable");
    var roles = PurchasePricingRoles.For(callerTokenRoles != null, callerTokenRoles ?? [], user.Get()?.Principal.Record);
    // a PayNow order never touches the saved card
    if (card == null && !payNow)
    {
      var current = await cards.GetCurrent(userId);
      if (current.IsFailure()) return current.FailureOrDefault()!;
      card = current.Get();
    }
    var policies = await prioritySettings.GetCurrent();
    if (policies.IsFailure()) return policies.FailureOrDefault()!;
    var now = this.Clock.GetUtcNow();
    var nowSgt = TimeOnly.FromDateTime(now.UtcDateTime.AddHours(8));
    var result = new List<BookingLineQuote>();
    for (var i = 0; i < lines.Count; i++)
    {
      var line = lines[i];
      var rec = line.Booking;
      var problems = new List<string>();
      if (!BookingPurchaseTiming.CanPurchase(rec.Date, rec.Time, now)) problems.Add("past_cutoff");
      var timing = await timings.Get(rec.Direction);
      if (timing.IsFailure()) return timing.FailureOrDefault()!;
      var schedule = await schedules.Get(rec.Date);
      if (schedule.IsFailure()) return schedule.FailureOrDefault()!;
      if (!BookingTimeslot.Runs(rec, timing.Get()?.Principal.Record, schedule.Get()?.Principal.Record)) problems.Add("not_running");
      if (lines.Count(l => SameTrain(l.Booking, rec) && string.Equals(l.Booking.Passenger.PassportNumber,
        rec.Passenger.PassportNumber, StringComparison.OrdinalIgnoreCase)) > 1) problems.Add("duplicate_line");
      // The account's OWN active booking of this passport on this train. Another account's is never looked at, so a
      // quote can reveal nothing about who else booked a passenger (KTMB rejects a duplicate passport at buy time and
      // the terminator handles that conflict).
      var existing = await submissions.AlreadyBooked(userId, rec);
      if (existing.IsFailure()) return existing.FailureOrDefault()!;
      if (existing.Get()) problems.Add("already_booked");
      if (card != null && CardExpiry.ExpiresBefore(card, rec.Date)) problems.Add("card_expires_before_trip");

      var cost = await costs.BookingCostDetail(userId, roles, rec);
      if (cost.IsFailure()) return cost.FailureOrDefault()!;
      var price = cost.Get().ToBreakdown();
      var fee = 0m;
      if (line.Priority)
      {
        var rule = PriorityRules.Match(policies.Get().Policies, nowSgt,
          (decimal)BookingPurchaseTiming.LeadTime(rec.Date, rec.Time, now).TotalHours, userId, roles);
        if (rule is not { Allow: true }) problems.Add("priority_unavailable");
        else
        {
          // the stored precision (numeric(16,8), rounded away from zero like PostgreSQL): the quote, the price check,
          // the stored fee and what the card is charged are then all the same number
          fee = decimal.Round(PriorityRules.Fee(rule, price.Final) ?? 0m, 8, MidpointRounding.AwayFromZero);
          if (rule.SlotCap is { } cap)
          {
            var used = await bookings.CountSlotPriority(rec.Direction, rec.Date, rec.Time);
            if (used.IsFailure()) return used.FailureOrDefault()!;
            if (used.Get() + lines.Count(l => l.Priority && SameTrain(l.Booking, rec)) > cap)
              problems.Add("priority_full");
          }
        }
      }
      var total = price.Final + fee;
      if (BookingPriceQuote.Validate(total, line.ExpectedCost).IsFailure()) problems.Add("price_changed");
      result.Add(new BookingLineQuote(i, price, fee, BookingPriceQuote.Create(total), problems));
    }
    var sum = result.Sum(l => l.Price.Final + l.PriorityFee);
    return new BookingLinesQuote(result, BookingPriceQuote.Create(sum), $"{lines.Count} separate bookings");
  }

  private static bool SameTrain(BookingRecord a, BookingRecord b) =>
    a.Date == b.Date && a.Time == b.Time && a.Direction == b.Direction;
}
