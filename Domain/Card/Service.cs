using CSharp_Result;
using Microsoft.Extensions.Logging;

namespace Domain.Card;

public class CardService(
  ICardRepository repo,
  ICardGateway gateway,
  CardTokenSigner tokens,
  CardSettings settings,
  TimeProvider clock,
  ILogger<CardService> logger
) : ICardService
{
  private const int SetupClockSkewSeconds = 5;

  private static Result<T> Fail<T>(CardFailureKind kind, string code, string message) =>
    new CardOperationException(kind, code, message);

  public Task<Result<SavedCard?>> GetCurrent(string userId) => repo.GetCurrent(userId);

  public bool CanReactivate(SavedCard card) => card.Reactivations < settings.ReactivationsPerCard && card.InvalidReason != CardCodes.ConsentDisabled;

  public string CreateReactivationToken(SavedCard card) =>
    tokens.Create(card.UserId, card.Id, card.InvalidAt ?? card.UpdatedAt);

  // ---- setup ----

  // A setup whose hosted page was opened and left never reached the card network, so it does not use up the daily
  // allowance (MaxSetupsPerDay counts real card attempts: the card-testing guard). When a newer setup replaces an
  // unattempted one, the old intent is CANCELLED at the gateway, so a stale hosted-page tab cannot confirm it later:
  // at most one unattempted intent (the live one) is ever open. One that could not be cancelled still counts.
  // Setups STARTED stay capped at StartCapFactor x the allowance as a loose safety valve (gateway calls per user).
  private const int StartCapFactor = 2;

  private async Task<Result<CardOperationException?>> SetupRefusal(string userId, DateTime now)
  {
    var max = settings.MaxSetupsPerDay;
    var listed = await repo.ListSetupsSince(userId, now.AddDays(-1));
    if (listed.IsFailure())
      return listed.FailureOrDefault()!;
    var started = listed.SuccessOrDefault()!.OrderBy(x => x.CreatedAt).ToList();
    // fewer started than the allowance: nothing to decide, and no gateway call is made
    if (started.Count < max)
      return (CardOperationException?)null;

    var customer = await repo.GetCustomerId(userId);
    if (customer.IsFailure())
      return customer.FailureOrDefault()!;
    var customerId = customer.SuccessOrDefault() ?? "";
    var verdicts = await Task.WhenAll(started.Select(x => this.CardWasAttempted(x, customerId)));
    var attempted = started.Where((_, i) => verdicts[i]).ToList();

    // a window that is full frees up when its (n - limit + 1)-th oldest member ages out
    DateTime? until = null;
    var cap = max * StartCapFactor;
    if (attempted.Count >= max)
      until = attempted[attempted.Count - max].CreatedAt.AddDays(1);
    if (started.Count >= cap && started[started.Count - cap].CreatedAt.AddDays(1) is var capUntil && (until == null || capUntil > until))
      until = capUntil;
    if (until == null)
      return (CardOperationException?)null;
    return new CardOperationException(
      CardFailureKind.TooManyRequests,
      CardCodes.SetupLimit,
      $"At most {max} card setups per day",
      retryAfter: new DateTimeOffset(DateTime.SpecifyKind(until.Value, DateTimeKind.Utc))
    );
  }

  // true when the setup used up allowance: it ended in a card, its intent saw a payment attempt, or it is a replaced
  // setup whose intent is still open (the cancel failed or never ran: a stale tab could still confirm it). Free: the
  // live setup nobody tried a card on yet, and an intent cancelled with no attempt. A setup we cannot judge (no intent
  // on record, the gateway is down or does not know it) counts: the limit never loosens on a guess
  private async Task<bool> CardWasAttempted(SavedCard setup, string customerId)
  {
    if (setup.Status is SavedCardStatus.Active or SavedCardStatus.Invalid || !string.IsNullOrWhiteSpace(setup.ConsentId))
      return true;
    if (string.IsNullOrWhiteSpace(setup.IntentId))
      return true;
    var view = await gateway.GetSetupIntent(setup.IntentId, customerId);
    if (view.IsFailure() || view.SuccessOrDefault() is not { } v)
      return true;
    if (v.HasAttempt)
      return true;
    return !v.Cancelled && setup.Status != SavedCardStatus.Pending;
  }

  // a newer setup replaced `previous`: cancel its intent at the gateway if nobody tried a card on it. Best effort: when it
  // cannot be cancelled it stays open, and CardWasAttempted counts it
  private async Task RetireUnattempted(SavedCard previous, string customerId)
  {
    if (string.IsNullOrWhiteSpace(previous.IntentId))
      return;
    var view = await gateway.GetSetupIntent(previous.IntentId, customerId);
    if (view.IsFailure() || view.SuccessOrDefault() is not { HasAttempt: false, Cancelled: false })
      return;
    var cancelled = await gateway.CancelSetupIntent(previous.IntentId);
    if (cancelled.IsFailure())
      logger.LogWarning("Could not cancel the replaced card setup intent of {UserId}", previous.UserId);
  }

  public async Task<Result<CardSetup>> Setup(string userId)
  {
    var now = clock.GetUtcNow().UtcDateTime;
    var refusal = await this.SetupRefusal(userId, now);
    if (refusal.IsFailure())
      return refusal.FailureOrDefault()!;
    if (refusal.SuccessOrDefault() is { } refused)
      return refused;

    // a signed-in user with no row here (never registered): refused BEFORE any gateway call, so no customer is created
    var exists = await repo.UserExists(userId);
    if (exists.IsFailure())
      return exists.FailureOrDefault()!;
    if (!exists.SuccessOrDefault())
      return Fail<CardSetup>(CardFailureKind.Conflict, CardCodes.UserNotRegistered, "Register your account before adding a card");

    var customer = await this.CustomerOf(userId);
    if (customer.IsFailure())
      return customer.FailureOrDefault()!;
    var customerId = customer.SuccessOrDefault()!;

    // the amount-0 intent the hosted page confirms (no charge): it carries setup_ref, so the consent it creates does too
    var setupRef = Convert.ToHexString(global::System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    var template = new CardSetup { SetupId = Guid.Empty, CustomerId = customerId, IntentId = "", ClientSecret = "", SetupRef = setupRef };
    var intent = await gateway.CreateSetupIntent(customerId, setupRef, template.Currency);
    if (intent.IsFailure())
      return intent.FailureOrDefault()!;
    var made = intent.SuccessOrDefault()!;

    // the live setup this one replaces (read before the insert retires it)
    var previous = await repo.GetLatestPending(userId);

    // the row is created after the gateway calls, so a gateway outage does not
    // burn the daily allowance or leave stray Pending rows. Start-cap check + insert
    // are ONE atomic repository call: parallel requests cannot bypass the cap
    // or leave two live Pending rows.
    var pending = await repo.TryCreatePending(
      userId,
      now.AddDays(-1),
      settings.MaxSetupsPerDay * StartCapFactor,
      setupRef,
      made.Id
    );
    if (pending.IsFailure())
      return pending.FailureOrDefault()!;
    if (pending.SuccessOrDefault() is not { } created)
    {
      // lost a race at the cap: say when it frees up (the same rule as above), else the plain refusal
      var late = await this.SetupRefusal(userId, now);
      if (late.IsFailure())
        return late.FailureOrDefault()!;
      return late.SuccessOrDefault()
        ?? new CardOperationException(CardFailureKind.TooManyRequests, CardCodes.SetupLimit, $"At most {settings.MaxSetupsPerDay} card setups per day");
    }

    if (previous.SuccessOrDefault() is { } replaced && replaced.Id != created.Id)
      await this.RetireUnattempted(replaced, customerId);

    return template with { SetupId = created.Id, IntentId = made.Id, ClientSecret = made.ClientSecret };
  }

  private async Task<Result<string>> CustomerOf(string userId)
  {
    var known = await repo.GetCustomerId(userId);
    if (known.IsFailure())
      return known.FailureOrDefault()!;
    if (known.SuccessOrDefault() is { } id)
      return id;
    var made = await gateway.EnsureCustomer(userId);
    if (made.IsFailure())
      return made.FailureOrDefault()!;
    return await repo.SaveCustomer(userId, made.SuccessOrDefault()!);
  }

  // ---- complete ----

  public async Task<Result<SavedCard>> Complete(string userId, Guid setupId)
  {
    var found = await repo.GetById(setupId);
    if (found.IsFailure())
      return found.FailureOrDefault()!;
    var card = found.SuccessOrDefault();
    if (card == null || card.UserId != userId)
      return Fail<SavedCard>(CardFailureKind.NotFound, CardCodes.SetupNotFound, "Card setup not found");

    // the setup as it is NOW, read under the per-user lock: a webhook may have activated it, or a newer setup replaced it
    var now = await repo.GetSetupLocked(userId, setupId);
    if (now.IsFailure())
      return now.FailureOrDefault()!;
    var live = now.SuccessOrDefault();
    if (live is { Status: SavedCardStatus.Active or SavedCardStatus.Invalid })
      return live;
    // a setup that is no longer pending (replaced, failed, its user erased) is still looked up: when the customer DID
    // finish the hosted page for it, its consent must be revoked, which the claim below does
    var dead = live is not { Status: SavedCardStatus.Pending };
    var notPending = Fail<SavedCard>(CardFailureKind.Conflict, CardCodes.SetupNotPending, "This card setup is no longer pending");
    if (string.IsNullOrWhiteSpace(card.IntentId))
      return dead ? notPending : Fail<SavedCard>(CardFailureKind.Conflict, CardCodes.SetupNotPending, "This card setup cannot be completed: start a new one");

    var customer = await repo.GetCustomerId(userId);
    if (customer.IsFailure())
      return customer.FailureOrDefault()!;
    if (customer.SuccessOrDefault() is not { Length: > 0 } customerId)
      return Fail<SavedCard>(CardFailureKind.Invalid, CardCodes.ConsentMismatch, "This setup does not belong to you");

    // the ONLY consent this setup may activate is the one its OWN intent created; nothing the browser sends is read
    var intent = await gateway.GetSetupIntent(card.IntentId, customerId);
    if (intent.IsFailure())
      return intent.FailureOrDefault()!;
    if (intent.SuccessOrDefault() is not { } view)
      return Fail<SavedCard>(CardFailureKind.NotFound, CardCodes.NotVerified, "No such card setup at the payment provider");
    if (view.CustomerId != customerId)
      return Fail<SavedCard>(CardFailureKind.Invalid, CardCodes.ConsentMismatch, "This setup does not belong to you");
    if (view.Amount != 0m || !string.Equals(view.SetupRef, card.SetupRef, StringComparison.Ordinal) || card.SetupRef == null)
      return Fail<SavedCard>(CardFailureKind.Invalid, CardCodes.SetupMismatch, "This is not the payment of this card setup");
    if (dead && (!view.Succeeded || string.IsNullOrWhiteSpace(view.ConsentId)))
      return notPending;
    if (view.InProgress)
      return Fail<SavedCard>(CardFailureKind.Conflict, CardCodes.NotVerified, "The card is not verified yet");
    if (!view.Succeeded)
      return Fail<SavedCard>(CardFailureKind.Invalid, CardCodes.NotVerified, "The card could not be verified");
    // the payment went through but its consent is not visible yet: retryable, not a failure
    if (string.IsNullOrWhiteSpace(view.ConsentId))
      return Fail<SavedCard>(CardFailureKind.Conflict, CardCodes.NotVerified, "The card is not verified yet");
    return await this.CompleteWithConsent(userId, card, view.ConsentId);
  }

  private async Task<Result<SavedCard>> CompleteWithConsent(string userId, SavedCard card, string consentId)
  {

    // when the gateway snapshot below is read: an older snapshot never overrides a newer one
    var readAt = clock.GetUtcNow().UtcDateTime;
    var consent = await gateway.GetConsent(consentId, settings.StrictConsentChecks && settings.Require3ds);
    if (consent.IsFailure())
      return consent.FailureOrDefault()!;
    var view = consent.SuccessOrDefault();
    if (view == null)
      return Fail<SavedCard>(CardFailureKind.NotFound, CardCodes.NotVerified, "No such card consent");

    var customer = await repo.GetCustomerId(userId);
    if (customer.IsFailure())
      return customer.FailureOrDefault()!;
    if (view.CustomerId == null || view.CustomerId != customer.SuccessOrDefault())
      return Fail<SavedCard>(
        CardFailureKind.Invalid,
        CardCodes.ConsentMismatch,
        "This consent does not belong to you"
      );

    // a consent that is not THIS setup's can neither activate nor fail it: check that first
    var belongs = this.BoundToSetup(card, view);
    if (belongs != null)
      return belongs;
    // from here ONE locked repository call decides: it takes the per-user guard, re-reads the rows,
    // and records / rejects / activates / revokes. Nothing below rests on the rows read above.
    var verdict = ConsentVerification.Evaluate(view, settings.StrictConsentChecks, settings.ThreeDsSuccessValues, settings.Require3ds);
    var resolved = await repo.ResolveConsent(
      new ConsentClaim
      {
        UserId = userId,
        ConsentId = view.ConsentId,
        SetupId = card.Id,
        Verdict = verdict,
        Card = verdict == ConsentVerdict.Verified ? ToVerified(view) : null,
        FailSetupOnReject = true,
        ReadAt = readAt,
        Disabled = IsDisabled(view),
        BoundTo = s => this.BoundToSetup(s, view),
      }
    );
    if (resolved.IsFailure())
      return resolved.FailureOrDefault()!;
    var r = resolved.SuccessOrDefault()!;
    switch (r.Outcome)
    {
      case ConsentOutcome.Activated:
        // the replaced card's revocation was persisted with the activation: deliver it now
        if (r.Replaced?.ConsentId != null)
          await this.DrainConsentDisables(10);
        return r.Card!;
      case ConsentOutcome.AlreadyActive:
        return r.Card!;
      case ConsentOutcome.Disabled:
        return Fail<SavedCard>(CardFailureKind.Invalid, CardCodes.NotVerified, "The card could not be verified");
      case ConsentOutcome.Recorded:
        // the customer is still in 3DS / action: nothing is wrong, the browser may retry
        return Fail<SavedCard>(CardFailureKind.Conflict, CardCodes.NotVerified, "The card is not verified yet");
      case ConsentOutcome.Rejected:
        return Fail<SavedCard>(CardFailureKind.Invalid, CardCodes.NotVerified, "The card could not be verified");
      case ConsentOutcome.NotBound:
        return r.Error!;
      case ConsentOutcome.UserGone:
        await this.DrainConsentDisables(10);
        return Fail<SavedCard>(CardFailureKind.Conflict, CardCodes.UserUnavailable, "This account is no longer available");
      default:
        await this.DrainConsentDisables(10);
        return Fail<SavedCard>(CardFailureKind.Conflict, CardCodes.SetupNotPending, "This card setup is no longer pending");
    }
  }

  private static bool IsDisabled(ConsentView view) =>
    view.Status.Equals("DISABLED", StringComparison.OrdinalIgnoreCase);

  private static VerifiedCard ToVerified(ConsentView view) =>
    new()
    {
      ConsentId = view.ConsentId,
      PaymentMethodId = view.PaymentMethodId,
      Brand = view.Brand,
      Last4 = view.Last4,
      ExpMonth = view.ExpMonth,
      ExpYear = view.ExpYear,
      ThreeDsResult = view.ThreeDsResult,
    };

  private CardOperationException? BoundToSetup(SavedCard pending, ConsentView view)
  {
    // the consent must come from THIS setup's own amount-0 intent (checked whenever the setup has one)
    if (pending.IntentId != null && !string.Equals(view.InitialPaymentIntentId, pending.IntentId, StringComparison.Ordinal))
      return new CardOperationException(CardFailureKind.Invalid, CardCodes.SetupMismatch, "This consent was not created by this card setup");
    if (view.SetupRef != null)
      return string.Equals(view.SetupRef, pending.SetupRef, StringComparison.Ordinal) && pending.SetupRef != null
        ? null
        : new CardOperationException(CardFailureKind.Invalid, CardCodes.SetupMismatch, "This consent was created for a different card setup");
    if (settings.StrictConsentChecks)
      return new CardOperationException(CardFailureKind.Invalid, CardCodes.SetupMismatch, "This consent does not carry its card setup id");
    if (view.CreatedAt is not { } made)
      return new CardOperationException(CardFailureKind.Invalid, CardCodes.SetupMismatch, "This consent cannot be tied to a card setup");
    return made < pending.CreatedAt.AddSeconds(-SetupClockSkewSeconds)
      ? new CardOperationException(CardFailureKind.Invalid, CardCodes.ConsentPredatesSetup, "This consent belongs to an earlier card setup")
      : null;
  }

  // revocations are persisted with the state change; this just tries to deliver them now
  public async Task<int> DrainConsentDisables(int limit, CancellationToken ct = default)
  {
    var jobs = await repo.ListDisableJobs(limit);
    if (jobs.IsFailure())
    {
      logger.LogWarning(jobs.FailureOrDefault(), "Could not list consent revocations");
      return 0;
    }
    var done = 0;
    foreach (var job in jobs.SuccessOrDefault()!)
    {
      // stopping: the remaining jobs stay durable for the next worker
      ct.ThrowIfCancellationRequested();
      try
      {
        var r = await gateway.DisableConsent(job.ConsentId, $"ssd_{job.Id:N}");
        if (r.IsSuccess())
        {
          await repo.CompleteDisableJob(job.Id);
          done++;
        }
        else
          await repo.FailDisableJob(job.Id, r.FailureOrDefault()?.Message ?? "failed");
      }
      catch (Exception e)
      {
        logger.LogWarning(e, "Consent revocation {ConsentId} failed", job.ConsentId);
        await repo.FailDisableJob(job.Id, e.Message);
      }
    }
    return done;
  }

  public async Task<Result<SavedCard>> EligibleForPurchase(string userId, DateOnly tripDate)
  {
    var cur = await repo.GetCurrent(userId);
    if (cur.IsFailure())
      return cur.FailureOrDefault()!;
    return CardEligibility.Check(cur.SuccessOrDefault(), tripDate);
  }

  // ---- remove ----

  public async Task<Result<Unit>> Remove(string userId)
  {
    // a repeated DELETE with no card still retries revocations that never reached the gateway
    var removed = await repo.RemoveCurrent(userId);
    if (removed.IsFailure())
      return removed.FailureOrDefault()!;
    await this.DrainConsentDisables(10);
    if (removed.SuccessOrDefault() is null)
      return Fail<Unit>(CardFailureKind.NotFound, CardCodes.NoCard, "You have no saved card");
    return new Unit();
  }

  // ---- reactivate ----

  public async Task<Result<SavedCard>> Reactivate(string? userId, string? token)
  {
    if (!string.IsNullOrWhiteSpace(token))
    {
      var pre = await this.CheckToken(token);
      if (pre.IsFailure())
        return pre.FailureOrDefault()!;
      var (tok, _) = pre.SuccessOrDefault();
      return await this.DoReactivate(tok.CardId, tok.InvalidAt);
    }

    if (string.IsNullOrEmpty(userId))
      return Fail<SavedCard>(
        CardFailureKind.Unauthenticated,
        CardCodes.TokenInvalid,
        "Sign in, or use the link from your email"
      );
    var cur = await repo.GetCurrent(userId);
    if (cur.IsFailure())
      return cur.FailureOrDefault()!;
    var card = cur.SuccessOrDefault();
    if (card == null)
      return Fail<SavedCard>(CardFailureKind.NotFound, CardCodes.NoCard, "You have no saved card");
    if (card.Status != SavedCardStatus.Invalid)
      return Fail<SavedCard>(
        CardFailureKind.Conflict,
        CardCodes.NotInvalid,
        "This card is not marked invalid"
      );
    return await this.DoReactivate(card.Id, card.InvalidAt);
  }

  private async Task<Result<SavedCard>> DoReactivate(Guid cardId, DateTime? expectedInvalidAt)
  {
    var done = await repo.Reactivate(cardId, expectedInvalidAt, settings.ReactivationsPerCard);
    if (done.IsFailure())
      return done.FailureOrDefault()!;
    if (done.SuccessOrDefault() is { } ok)
      return ok;

    // the guard failed: say why
    var cur = await repo.GetById(cardId);
    if (cur.IsFailure())
      return cur.FailureOrDefault()!;
    var c = cur.SuccessOrDefault();
    if (
      c is { Status: SavedCardStatus.Invalid }
      && c.InvalidAt == expectedInvalidAt
      && c.Reactivations >= settings.ReactivationsPerCard
    )
      return Fail<SavedCard>(
        CardFailureKind.Conflict,
        CardCodes.ReactivationLimit,
        "This card was already revived once: please add a new card"
      );
    return Fail<SavedCard>(
      CardFailureKind.Conflict,
      CardCodes.TokenUsed,
      "This link was already used, or the card has changed"
    );
  }

  public async Task<Result<SavedCard>> PeekToken(string token)
  {
    var pre = await this.CheckToken(token);
    if (pre.IsFailure())
      return pre.FailureOrDefault()!;
    var (_, card) = pre.SuccessOrDefault();
    if (!this.CanReactivate(card))
      return Fail<SavedCard>(
        CardFailureKind.Conflict,
        CardCodes.ReactivationLimit,
        "This card was already revived once: please add a new card"
      );
    return card;
  }

  // valid signature, not expired, and the card is STILL Invalid at that invalidAt
  private async Task<Result<(CardToken, SavedCard)>> CheckToken(string token)
  {
    var (tok, err) = tokens.Verify(token);
    if (tok == null)
      return err == CardTokenError.Expired
        ? Fail<(CardToken, SavedCard)>(CardFailureKind.Invalid, CardCodes.TokenExpired, "This link has expired")
        : Fail<(CardToken, SavedCard)>(CardFailureKind.Invalid, CardCodes.TokenInvalid, "This link is not valid");

    var got = await repo.GetById(tok.CardId);
    if (got.IsFailure())
      return got.FailureOrDefault()!;
    var card = got.SuccessOrDefault();
    if (card == null || card.UserId != tok.UserId)
      return Fail<(CardToken, SavedCard)>(CardFailureKind.Invalid, CardCodes.TokenInvalid, "This link is not valid");
    if (card.Status != SavedCardStatus.Invalid || card.InvalidAt != tok.InvalidAt)
      return Fail<(CardToken, SavedCard)>(
        CardFailureKind.Conflict,
        CardCodes.TokenUsed,
        "This link was already used, or the card has changed"
      );
    return (tok, card);
  }

  // ---- webhook ----

  public async Task<Result<Unit>> HandleConsentEvent(string consentId)
  {
    if (string.IsNullOrWhiteSpace(consentId))
      return new Unit();

    // never trust the webhook body: read the consent again from the gateway
    var readAt = clock.GetUtcNow().UtcDateTime;
    var consent = await gateway.GetConsent(consentId);
    if (consent.IsFailure())
      return consent.FailureOrDefault()!;
    var view = consent.SuccessOrDefault();
    if (view == null)
      return new Unit();

    if (view.CustomerId == null)
      return new Unit();
    var user = await repo.GetUserIdByCustomer(view.CustomerId);
    if (user.IsFailure())
      return user.FailureOrDefault()!;
    if (user.SuccessOrDefault() is not { } userId)
    {
      logger.LogInformation("Consent {ConsentId} belongs to an unknown customer, ignored", consentId);
      return new Unit();
    }
    var verdict = ConsentVerification.Evaluate(view, settings.StrictConsentChecks, settings.ThreeDsSuccessValues, settings.Require3ds);
    // ONE locked decision (see ICardRepository.ResolveConsent): activate / record / revoke
    var resolved = await repo.ResolveConsent(
      new ConsentClaim
      {
        UserId = userId,
        ConsentId = view.ConsentId,
        SetupRef = view.SetupRef,
        Verdict = verdict,
        Card = verdict == ConsentVerdict.Verified ? ToVerified(view) : null,
        FailSetupOnReject = false,
        ReadAt = readAt,
        Disabled = IsDisabled(view),
        // strict + no setup id: recorded (an erasure still revokes it), left to the browser call
        RequireSetupRef = view.SetupRef == null && settings.StrictConsentChecks,
        BoundTo = s => this.BoundToSetup(s, view),
      }
    );
    if (resolved.IsFailure())
      return resolved.FailureOrDefault()!;
    var outcome = resolved.SuccessOrDefault()!;
    if (outcome.Outcome is ConsentOutcome.Revoked or ConsentOutcome.UserGone || outcome.Replaced?.ConsentId != null)
      await this.DrainConsentDisables(10);
    // a consent that is not ready / not bound is the browser's to finish, never a webhook retry loop
    return new Unit();
  }
}
