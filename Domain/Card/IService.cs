using CSharp_Result;

namespace Domain.Card;

public interface ICardService
{
  // the user's current (Active or Invalid) card, or null
  Task<Result<SavedCard?>> GetCurrent(string userId);

  Task<Result<CardSetup>> Setup(string userId);

  // the customer came back from the hosted page: zinc reads the setup's OWN intent at the gateway, takes the consent
  // that intent created and activates it when every check passes. The browser names nothing (a webhook may already
  // have activated it: then this just reports the card).
  Task<Result<SavedCard>> Complete(string userId, Guid setupId);

  // the current card becomes Removed and its consent is disabled
  Task<Result<Unit>> Remove(string userId);

  // "I have updated my card". Exactly one of userId (logged in) or token (email link).
  Task<Result<SavedCard>> Reactivate(string? userId, string? token);

  // the payment_consent.* webhook: same code as Complete, whichever arrives first wins
  Task<Result<Unit>> HandleConsentEvent(string consentId);

  // retries the pending consent revocations; returns how many reached the gateway
  Task<int> DrainConsentDisables(int limit, CancellationToken ct = default);

  // The ONE purchase-eligibility rule for a card booking: the user has an ACTIVE saved card
  // (422 card_required) that does not expire before the trip (422 card_expires_before_trip).
  Task<Result<SavedCard>> EligibleForPurchase(string userId, DateOnly tripDate);

  // what the email-link landing page may show for a token (changes nothing)
  Task<Result<SavedCard>> PeekToken(string token);

  // the signed email token for a freshly Invalid card (used by the card-declined email)
  string CreateReactivationToken(SavedCard card);

  // whether the card-declined email may offer the "I have updated my card" button
  bool CanReactivate(SavedCard card);
}

public interface ICardRepository
{
  // is there a (not erased) user row? A card setup needs it (the customer row points at it)
  Task<Result<bool>> UserExists(string userId);

  Task<Result<SavedCard?>> GetCurrent(string userId);

  Task<Result<SavedCard?>> GetById(Guid id);

  Task<Result<SavedCard?>> GetByConsentId(string consentId);

  // the user's newest Pending setup
  Task<Result<SavedCard?>> GetLatestPending(string userId);

  // every setup the user started since `since`, oldest first (any status): the daily limit counts only the ones whose
  // card was really attempted, which the service decides
  Task<Result<IReadOnlyList<SavedCard>>> ListSetupsSince(string userId, DateTime since);

  // ATOMIC per user (advisory lock): refuses (null) once `max` setups of ANY kind were started
  // since `since`, else retires older Pending rows and inserts the one live Pending
  Task<Result<SavedCard?>> TryCreatePending(string userId, DateTime since, int max, string setupRef, string intentId);

  // the same atomic call, also naming the Pending setups it retired IN THAT TRANSACTION (their intents are still open
  // at the gateway until the caller cancels them), so parallel starts each cancel exactly what they replaced
  Task<Result<PendingSetup?>> TryReplacePending(string userId, DateTime since, int max, string setupRef, string intentId);

  // the live Pending setup that was started with this ref (null = none / already used)
  Task<Result<SavedCard?>> GetPendingBySetupRef(string setupRef);

  // consent revocations that still have to reach the gateway (written in the same
  // transaction as the local state change, so a crash or a gateway outage loses none)
  Task<Result<IReadOnlyList<ConsentDisableJob>>> ListDisableJobs(int limit);

  Task<Result<Unit>> CompleteDisableJob(Guid id);

  Task<Result<Unit>> FailDisableJob(Guid id, string error);

  // THE decision point for a consent arriving from the browser or the webhook. ONE transaction that
  // first takes the per-user guard (the user row), then RE-READS the cards under that lock and decides:
  // activate, record, reject, or queue the consent for revocation (when the user is wiped, or no live
  // setup wants it and it is not an active card). Nothing is decided from rows read before the lock.
  Task<Result<ConsentResolution>> ResolveConsent(ConsentClaim claim);

  Task<Result<string?>> GetCustomerId(string userId);

  Task<Result<string?>> GetUserIdByCustomer(string customerId);

  // idempotent: returns the stored customer id if the user already has one
  Task<Result<string>> SaveCustomer(string userId, string customerId);

  // the setup row read under the per-user lock
  Task<Result<SavedCard?>> GetSetupLocked(string userId, Guid setupId);

  // current card -> Removed; the removed card, or null when there was none
  Task<Result<SavedCard?>> RemoveCurrent(string userId);

  // CARD-V1 section 2.5 (used by the decline path): Active -> Invalid
  Task<Result<SavedCard?>> MarkInvalid(Guid cardId, string reason, DateTime at);

  // Invalid -> Active only while InvalidAt still equals expectedInvalidAt (so a
  // token is single-use) and Reactivations < max. Null when the guard fails.
  Task<Result<SavedCard?>> Reactivate(Guid cardId, DateTime? expectedInvalidAt, int max);
}

// The payment gateway as the card service sees it.
public interface ICardGateway
{
  // get-or-create the gateway customer for the user (merchant_customer_id = the user id)
  Task<Result<string>> EnsureCustomer(string userId);

  // the amount-0 payment intent the hosted page confirms to save a card (setup_ref in its metadata, 3DS forced)
  Task<Result<SetupIntent>> CreateSetupIntent(string customerId, string setupRef, string currency);

  // null when the gateway has no such intent. The consent it created is found from the intent itself (customerId
  // is only used to look it up when the intent does not name it)
  Task<Result<SetupIntentView?>> GetSetupIntent(string intentId, string customerId);

  // null when the gateway has no such consent. read3ds: also read the 3DS outcome of the consent's initial payment
  // attempt (the consent itself carries none), so ConsentView.ThreeDsResult is filled for a VERIFIED consent
  Task<Result<ConsentView?>> GetConsent(string consentId, bool read3ds = true);

  // cancel a setup intent nobody tried a card on, so a stale hosted-page tab cannot confirm it later. Success = the
  // gateway says CANCELLED; any failure (already attempted, unknown, gateway down) = it may still be usable
  Task<Result<Unit>> CancelSetupIntent(string intentId);

  Task<Result<Unit>> DisableConsent(string consentId, string requestId);
}

public record ConsentDisableJob
{
  public required Guid Id { get; init; }
  public required string ConsentId { get; init; }
  public Guid? CardId { get; init; }
  public int Attempts { get; init; }
}
