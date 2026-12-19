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
    string[]? callerTokenRoles, int maxLines, bool payNow = false, SlotAdmission? slots = null)
  {
    if (payNow && lines.Any(l => l.IsFeature))
      return Task.FromResult((Result<BookingLinesQuote>)new BookingSubmitException(422, "payment_method_unavailable",
        "Multi-slot and together bookings require the saved card"));
    return Task.FromResult(ValidateCount(lines.Count, maxLines))
      .ThenAwait(_ => this.Evaluate(userId, lines, callerTokenRoles, payNow ? SlotAdmission.Off : slots ?? SlotAdmission.Off, null, payNow));
  }

  public Task<Result<BookingLinesQuote>> Quote(string userId, IReadOnlyList<BookingSubmitLine> lines,
    string[]? callerTokenRoles, int maxLines, SlotAdmission? slots) =>
    this.Quote(userId, lines, callerTokenRoles, maxLines, false, slots);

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

      if (request.Lines.Any(l => l.IsFeature))
        return new BookingSubmitException(422, "payment_method_unavailable", "Multi-slot and together bookings require the saved card");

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
      var quoted = await this.Evaluate(userId, request.Lines, callerTokenRoles, SlotAdmission.Off, payNow: true);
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
    BookingSubmitRequest request, string[]? callerTokenRoles, int maxLines, SlotAdmission? slots = null)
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
      var admission = slots ?? SlotAdmission.Off;
      if (request.Lines.Any(l => l.IsFeature))
      {
        // The database passport guard is read inside THIS transaction under the shared guard lock, so a toggle cannot
        // straddle the admission; the flags alone never admit a feature line (plan 4.3 / 4.6). Off = every feature
        // line is unavailable, ordinary lines are untouched.
        var guard = await submissions.LockPassportGuard();
        if (guard.IsFailure()) return guard.FailureOrDefault()!;
        if (!guard.Get()) admission = SlotAdmission.Off with { CardPayment = admission.CardPayment };
      }
      var quoted = await this.Evaluate(userId, request.Lines, callerTokenRoles, admission, active);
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
      // ONE party row links every together line of this submit (Evaluate proved they share date, direction and times)
      Guid? partyId = null;
      if (request.Lines.Any(l => l.Together))
      {
        var party = await submissions.CreateParty(userId);
        if (party.IsFailure()) return party.FailureOrDefault()!;
        partyId = party.Get();
      }
      for (var i = 0; i < request.Lines.Count; i++)
      {
        var line = request.Lines[i];
        var price = quote.Lines[i];
        // Pricing or an earlier cart write may cross an alternative's cutoff.
        // Recheck every requested train at the final create boundary.
        if (line.RequestedTimes.Any(t => !BookingPurchaseTiming.CanPurchase(line.Booking.Date, t, this.Clock.GetUtcNow())))
        {
          var changed = quote.Lines.Select(q => q.Index == i
            ? q with { Problems = [.. q.Problems, "past_cutoff"] } : q).ToArray();
          return new BookingSubmitException(422, "line_problems", "A requested departure passed its cutoff; quote again", changed);
        }
        // The ledger holds the ticket price; the card buyer adds PriorityFee once. The record carries the requested
        // set and the party, so CreateCore's slot guard applies the same duplicate rule as the quote did.
        var booking = await creator.CreateCore(userId, price.Price.Final, FeatureRecord(line, partyId),
          price.Price, PaymentMethod.Card);
        if (booking.IsFailure())
        {
          if (booking.FailureOrDefault() is BookingSubmitException
            { Code: "multi_slot_unavailable" or "payment_method_unavailable" } admissionFailure)
          {
            var changed = quote.Lines.Select(q => q.Index == i
              ? q with { Problems = [.. q.Problems, admissionFailure.Code] } : q).ToArray();
            return new BookingSubmitException(422, "line_problems", "Feature admission changed; quote again", changed);
          }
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
    if (result.IsSuccess() && created && !request.Lines.Any(l => l.IsFeature))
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
    if (result.IsSuccess() && created && record.SlotOptions == null && record.PartyId == null)
      await cdc.Add("create");
    return result;
  }

  private async Task<Result<BookingLinesQuote>> Evaluate(string userId,
    IReadOnlyList<BookingSubmitLine> lines, string[]? callerTokenRoles, SlotAdmission slots, SavedCard? card = null, bool payNow = false)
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
    var partyMismatch = PartyMismatch(lines);
    var effectiveTimes = lines.Select(l => EvaluationTimes(l, slots)).ToArray();
    for (var i = 0; i < lines.Count; i++)
    {
      var line = lines[i];
      var rec = line.Booking;
      var problems = new List<string>();

      // Plan 4.1.1 gate: the same function as Payment/features. A refused line keeps only its first time below, so a
      // flag that is off never evaluates (or reveals anything about) the extra times.
      var featureOk = true;
      if (line.HasAlternatives && !slots.MultiSlot) { problems.Add("multi_slot_unavailable"); featureOk = false; }
      if (line.Together && !slots.PartyTogether) { problems.Add("party_unavailable"); featureOk = false; }
      var tooMany = featureOk && line.HasAlternatives
        && (line.AlternativeTimes!.Count > MaxAlternatives || line.RequestedTimes.Count > Math.Min(slots.MaxSlotsPerLine, MaxSlotsHardLimit));
      var times = effectiveTimes[i];

      var pastCutoff = times.Any(t => !BookingPurchaseTiming.CanPurchase(rec.Date, t, now));
      if (pastCutoff) problems.Add("past_cutoff");
      var timing = await timings.Get(rec.Direction);
      if (timing.IsFailure()) return timing.FailureOrDefault()!;
      var schedule = await schedules.Get(rec.Date);
      if (schedule.IsFailure()) return schedule.FailureOrDefault()!;
      if (times.Any(t => !BookingTimeslot.Runs(rec with { Time = t }, timing.Get()?.Principal.Record, schedule.Get()?.Principal.Record)))
        problems.Add("not_running");

      if (featureOk && line.IsFeature)
      {
        if (!slots.CardPayment) problems.Add("payment_method_unavailable");
        if (tooMany) problems.Add("too_many_slots");
        if (line.RequestedTimes.Distinct().Count() != line.RequestedTimes.Count) problems.Add("duplicate_line");
        if (partyMismatch.Contains(i)) problems.Add("party_mismatch");
      }
      // two lines of one passenger and day may not share ANY requested time (pairwise inside the cart); two ordinary
      // lines still collide only on the same time, which is the same rule
      if (Enumerable.Range(0, lines.Count).Any(j => j != i && SamePassengerDay(lines[j], line)
        && effectiveTimes[j].Intersect(times).Any()) && !problems.Contains("duplicate_line"))
        problems.Add("duplicate_line");
      // The account's OWN active booking of this passport on this train. Another account's is never looked at, so a
      // quote can reveal nothing about who else booked a passenger (KTMB rejects a duplicate passport at buy time and
      // the terminator handles that conflict). A feature line is checked against the REQUESTED sets of stored rows.
      var existing = await submissions.AlreadyBooked(userId, featureOk ? FeatureRecord(line, QuoteParty) : rec);
      if (existing.IsFailure()) return existing.FailureOrDefault()!;
      if (existing.Get()) problems.Add("already_booked");
      if (card != null && CardExpiry.ExpiresBefore(card, rec.Date)) problems.Add("card_expires_before_trip");

      var cost = await costs.BookingCostDetail(userId, roles, rec);
      if (cost.IsFailure()) return cost.FailureOrDefault()!;
      var price = cost.Get().ToBreakdown();

      // v1 same-price rule: every accepted time must quote the same final price for this user; the quote lists each
      IReadOnlyList<BookingSlotPrice>? slotPrices = null;
      if (featureOk && line.HasAlternatives && !tooMany)
      {
        var prices = new List<BookingSlotPrice> { new(TimeText(rec.Time), BookingPriceQuote.Create(price.Final)) };
        foreach (var t in times.Where(t => t != rec.Time))
        {
          var other = await costs.BookingCostDetail(userId, roles, rec with { Time = t });
          if (other.IsFailure()) return other.FailureOrDefault()!;
          var final = other.Get().ToBreakdown().Final;
          prices.Add(new BookingSlotPrice(TimeText(t), BookingPriceQuote.Create(final)));
          if (final != price.Final && !problems.Contains("slots_price_differs")) problems.Add("slots_price_differs");
        }
        slotPrices = prices;
      }

      var fee = 0m;
      if (line.Priority && line.IsFeature)
        // a multi-slot or party line has no priority boost (plan decision 4)
        problems.Add("priority_unavailable");
      else if (line.Priority)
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
      result.Add(new BookingLineQuote(i, price, fee, BookingPriceQuote.Create(total), problems, slotPrices));
    }
    var sum = result.Sum(l => l.Price.Final + l.PriorityFee);
    return new BookingLinesQuote(result, BookingPriceQuote.Create(sum), $"{lines.Count} separate bookings");
  }

  private static bool SameTrain(BookingRecord a, BookingRecord b) =>
    a.Date == b.Date && a.Time == b.Time && a.Direction == b.Direction;

  // a quote has no party yet: any non-null id marks the line a party line for the duplicate guard
  private static readonly Guid QuoteParty = Guid.Empty;

  // plan 3.0: at most 3 times per line (Booking:MaxSlotsPerLine can only lower it); 0-2 alternatives
  private const int MaxAlternatives = 2;
  private const int MaxSlotsHardLimit = 3;

  private static string TimeText(TimeOnly t) => t.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);

  // two ordinary lines keep today's case-insensitive passport match; once either line is a feature line the passports
  // compare NORMALIZED like the passport key (trim, upper-case, no whitespace or hyphen), so punctuation cannot dodge it
  private static bool SamePassengerDay(BookingSubmitLine a, BookingSubmitLine b) =>
    a.Booking.Date == b.Booking.Date && a.Booking.Direction == b.Booking.Direction
    && (a.IsFeature || b.IsFeature
      ? NormalizedPassport(a.Booking.Passenger.PassportNumber) == NormalizedPassport(b.Booking.Passenger.PassportNumber)
      : string.Equals(a.Booking.Passenger.PassportNumber, b.Booking.Passenger.PassportNumber, StringComparison.OrdinalIgnoreCase));

  // the same function as App PassportKeyer.Normalize (the domain cannot reference it); a test pins the two together
  public static string NormalizedPassport(string passport) =>
    new(passport.Trim().ToUpperInvariant().Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray());

  // The booking record of a line as it is stored: first choice in Time, the requested set in SlotOptions (customer's
  // order, immutable), the latest requested time in LastSlotTime and the party. An ordinary line is returned as is.
  public static BookingRecord FeatureRecord(BookingSubmitLine line, Guid? partyId) =>
    !line.IsFeature
      ? line.Booking
      : line.Booking with
      {
        SlotOptions = line.HasAlternatives ? line.RequestedTimes.ToArray() : null,
        LastSlotTime = line.HasAlternatives ? line.RequestedTimes.Max() : null,
        PartyId = line.Together ? partyId : null,
      };

  private static TimeOnly[] EvaluationTimes(BookingSubmitLine line, SlotAdmission slots)
  {
    var allowed = (!line.HasAlternatives || slots.MultiSlot) && (!line.Together || slots.PartyTogether);
    var tooMany = line.HasAlternatives && (line.AlternativeTimes!.Count > MaxAlternatives
      || line.RequestedTimes.Count > Math.Min(slots.MaxSlotsPerLine, MaxSlotsHardLimit));
    return allowed && !tooMany ? line.RequestedTimes.Distinct().ToArray() : [line.Booking.Time];
  }

  // plan 4.1.7: together lines must share date, direction and the same SET of times; when they do not, every together
  // line is refused (the customer cannot tell which one is the odd one out).
  private static HashSet<int> PartyMismatch(IReadOnlyList<BookingSubmitLine> lines)
  {
    var together = Enumerable.Range(0, lines.Count).Where(i => lines[i].Together).ToArray();

    static string Key(BookingSubmitLine l) => string.Join('|', l.Booking.Date, (int)l.Booking.Direction,
      string.Join(',', l.RequestedTimes.Distinct().Order().Select(TimeText)));
    return together.Select(i => Key(lines[i])).Distinct().Count() > 1 ? [.. together] : [];
  }
}
