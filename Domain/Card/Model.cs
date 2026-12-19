using CSharp_Result;

namespace Domain.Card;

// CARD-V1 section 1: a saved card's life. One CURRENT card per user (Active or
// Invalid); a newer card replaces it.
public enum SavedCardStatus : byte
{
  // setup started, 3DS not finished
  Pending = 0,

  // verified, usable
  Active = 1,

  // the last authorisation was declined
  Invalid = 2,

  // the customer removed it, or a newer card replaced it
  Removed = 3,

  // setup failed, was replaced by a newer setup, or 3DS failed
  Failed = 4,
}

public record SavedCard
{
  public required Guid Id { get; init; }
  public required string UserId { get; init; }
  public required SavedCardStatus Status { get; init; }

  // null until the consent is verified
  public string? ConsentId { get; init; }
  public string? PaymentMethodId { get; init; }
  public string? Brand { get; init; }
  public string? Last4 { get; init; }
  public int? ExpMonth { get; init; }
  public int? ExpYear { get; init; }
  public string? ThreeDsResult { get; init; }
  public string? InvalidReason { get; init; }
  public DateTime? InvalidAt { get; init; }

  // times "I have updated my card" revived this card after a decline
  public int Reactivations { get; init; }

  // random id minted at setup start; the browser must put it on the consent it creates
  // (metadata.setup_ref). It is what binds a consent to THIS setup. Null for old rows.
  public string? SetupRef { get; init; }

  // the amount-0 payment intent zinc created for this setup: the gateway's hosted page confirms it, which creates the
  // consent. Complete reads the consent from THIS intent (the browser names nothing). Null for old rows.
  public string? IntentId { get; init; }
  public required DateTime CreatedAt { get; init; }
  public required DateTime UpdatedAt { get; init; }
}

// what the browser needs to open the gateway's hosted page that saves a card (no charge is made)
public record CardSetup
{
  public required Guid SetupId { get; init; }
  public required string CustomerId { get; init; }

  // the amount-0 intent the hosted page confirms, and ITS client secret
  public required string IntentId { get; init; }
  public required string ClientSecret { get; init; }

  // minted by zinc and carried by the intent (and so by the consent): what binds a consent to THIS setup
  public required string SetupRef { get; init; }
  public string Currency { get; init; } = "SGD";
  public string CountryCode { get; init; } = "SG";
}

// the amount-0 intent zinc creates for a setup
public record SetupIntent
{
  public required string Id { get; init; }
  public required string ClientSecret { get; init; }
}

// what the gateway says about a setup intent (the hosted page confirmed it, or not yet)
public record SetupIntentView
{
  public required string Id { get; init; }

  // REQUIRES_PAYMENT_METHOD | REQUIRES_CUSTOMER_ACTION | SUCCEEDED | CANCELLED ...
  public required string Status { get; init; }
  // null = the gateway did not say: never taken for 0
  public decimal? Amount { get; init; }
  public string? CustomerId { get; init; }

  // metadata.setup_ref of the intent
  public string? SetupRef { get; init; }

  // the consent the confirmed intent created (null until then)
  public string? ConsentId { get; init; }

  // the customer really tried a card on this intent (a payment attempt exists, or the intent moved past
  // REQUIRES_PAYMENT_METHOD). false = the hosted page was opened and left: it never reached the card network.
  // Unknown is taken as true: the daily limit never loosens on a guess
  public bool HasAttempt { get; init; } = true;

  // the gateway cancelled it (by us, when a newer setup replaced it): a hosted page opened on it can no longer take a card
  public bool Cancelled => this.Status.Equals("CANCELLED", StringComparison.OrdinalIgnoreCase);

  public bool Succeeded => this.Status.Equals("SUCCEEDED", StringComparison.OrdinalIgnoreCase);

  // still being worked on by the customer (not an error: the browser may retry)
  public bool InProgress =>
    this.Status.ToUpperInvariant() is "REQUIRES_PAYMENT_METHOD" or "REQUIRES_CUSTOMER_ACTION" or "PENDING" or "PENDING_REVIEW" or "REQUIRES_CAPTURE";
}

// a new live setup, and the Pending setups it replaced (as they were before: still Pending, intent open)
public record PendingSetup(SavedCard Created, IReadOnlyList<SavedCard> Replaced);

// what the gateway says about a consent (the only source of truth for activation)
public record ConsentView
{
  public required string ConsentId { get; init; }
  public string? CustomerId { get; init; }

  // PENDING_VERIFICATION | VERIFIED | DISABLED ...
  public required string Status { get; init; }
  public string? PaymentMethodId { get; init; }
  public string? Brand { get; init; }
  public string? Last4 { get; init; }
  public int? ExpMonth { get; init; }
  public int? ExpYear { get; init; }
  public string? ThreeDsResult { get; init; }

  // "merchant" / "unscheduled" for our card-on-file consents (unconfirmed names: WP11)
  public string? NextTriggeredBy { get; init; }
  public string? MerchantTriggerReason { get; init; }

  // metadata.setup_ref of the consent: which of OUR setups it was created for
  public string? SetupRef { get; init; }

  // when the gateway created the consent (null when it did not say)
  public DateTime? CreatedAt { get; init; }

  // the payment intent that created the consent (the hosted page's amount-0 setup intent)
  public string? InitialPaymentIntentId { get; init; }

  public bool IsVerified => this.Status.Equals("VERIFIED", StringComparison.OrdinalIgnoreCase);
}

// what a card is verified with, once the gateway agrees
public record VerifiedCard
{
  public required string ConsentId { get; init; }
  public string? PaymentMethodId { get; init; }
  public string? Brand { get; init; }
  public string? Last4 { get; init; }
  public int? ExpMonth { get; init; }
  public int? ExpYear { get; init; }
  public string? ThreeDsResult { get; init; }
}

// result of making a verified card the current one
public record CardActivation
{
  public required SavedCard Card { get; init; }

  // the previously current card that was replaced (its consent is disabled after commit)
  public SavedCard? Replaced { get; init; }

  // false when this very consent was already activated (a webhook or a retry got there first)
  public required bool Changed { get; init; }
}

// What the gateway consent that arrived (browser call or webhook) is asked to do, decided by the
// repository UNDER the per-user lock, from freshly re-read rows.
public record ConsentClaim
{
  public required string UserId { get; init; }
  public required string ConsentId { get; init; }

  // browser path: the exact setup the caller named
  public Guid? SetupId { get; init; }

  // webhook path: the setup ref the consent carries; null (non-strict sandbox only) = newest pending
  public string? SetupRef { get; init; }

  public required ConsentVerdict Verdict { get; init; }

  // the verified card details; required for Verdict.Verified
  public VerifiedCard? Card { get; init; }

  // a rejected consent fails the setup (the browser's call); a webhook only records it
  public bool FailSetupOnReject { get; init; }

  // is this consent really THIS setup's? run on the re-read row, under the lock
  public Func<SavedCard, CardOperationException?>? BoundTo { get; init; }

  // when the gateway snapshot behind this claim was read; an older snapshot never overrides a newer one
  public DateTime ReadAt { get; init; }

  // the gateway says this consent is DISABLED (terminal: nothing later can make it usable again)
  public bool Disabled { get; init; }

  // strict mode and the consent names no setup: record it (so an erasure revokes it), never act on it
  public bool RequireSetupRef { get; init; }
}

public enum ConsentOutcome
{
  Activated,
  AlreadyActive,
  // remembered on the pending setup; nothing else to do yet
  Recorded,
  // the setup was failed because its consent can never be used
  Rejected,
  // no live setup (or the user is gone): the consent was queued for revocation
  Revoked,
  // the gateway disabled it: the active card became Invalid, or an activation was blocked
  Disabled,
  UserGone,
  NotBound,
}

public record ConsentResolution
{
  public required ConsentOutcome Outcome { get; init; }
  public SavedCard? Card { get; init; }
  public SavedCard? Replaced { get; init; }
  public CardOperationException? Error { get; init; }
}

public enum CardFailureKind
{
  NotFound,
  Conflict,
  Invalid,
  TooManyRequests,
  Unauthenticated,
  Unavailable,

  // 402: the card was declined (tin: hand the seat to the next booking)
  PaymentRequired,

  // 422: the request is well formed but cannot be done (e.g. no active card)
  Unprocessable,
}

// A card operation the caller must be told about (mapped to 404/409/400/429/401/503).
// Code is a stable machine string for argon.
public class CardOperationException(
  CardFailureKind kind,
  string code,
  string message,
  Exception? cause = null,
  DateTimeOffset? retryAfter = null
) : Exception(message, cause)
{
  public CardFailureKind Kind { get; } = kind;
  public string Code { get; } = code;

  // TooManyRequests only: when the caller may try again (UTC)
  public DateTimeOffset? RetryAfter { get; } = retryAfter;
}

public static class CardCodes
{
  public const string NoCard = "no_card";
  public const string UserNotRegistered = "user_not_registered";
  public const string SetupNotFound = "setup_not_found";
  public const string SetupNotPending = "setup_not_pending";
  public const string SetupLimit = "setup_limit";
  public const string NotVerified = "consent_not_verified";
  public const string ConsentMismatch = "consent_mismatch";
  public const string NotInvalid = "card_not_invalid";
  public const string ReactivationLimit = "reactivation_limit";
  public const string TokenInvalid = "token_invalid";
  public const string TokenExpired = "token_expired";
  public const string TokenUsed = "token_used";
  public const string Disabled = "card_disabled";
  public const string ConsentPredatesSetup = "consent_predates_setup";
  public const string SetupMismatch = "setup_mismatch";
  // InvalidReason of a card whose consent the gateway disabled: it can never be revived by the customer
  public const string ConsentDisabled = "consent_disabled";

  public const string UserUnavailable = "user_unavailable";
  public const string GatewayUnavailable = "gateway_unavailable";

  // a database / infrastructure dependency failed (the cause is kept on the exception, never shown to the caller)
  public const string DependencyUnavailable = "dependency_unavailable";

  // booking buying (CARD-V1 section 2.5)
  public const string CardDeclined = "card_declined";
  public const string CardAuthUnknown = "card_auth_unknown";
  public const string Stale = "stale";

  // a robot transition carries the buy attempt it was decided for; the booking has moved on to another one
  public const string StaleAttempt = "stale_attempt";

  // a robot transition on a card booking that did not say which buy attempt it was decided for
  public const string AttemptRequired = "attempt_required";

  // the payment's refunds already cover the amount a retry would send
  public const string RefundOutstanding = "refund_outstanding";

  // tin's KTMB-cancellation confirmation: no such booking / the booking is not Terminated
  public const string BookingNotFound = "booking_not_found";
  public const string BookingNotTerminated = "booking_not_terminated";

  // a robot transition carries the status it was decided for; the booking is no longer in it
  public const string StaleStatus = "stale_status";
  public const string CardRequired = "card_required";
  public const string CardExpiresBeforeTrip = "card_expires_before_trip";
}

public static class CardExpiry
{
  // a card is good through the LAST day of its expiry month; a trip in a later month cannot be charged
  public static bool ExpiresBefore(SavedCard card, DateOnly travel)
  {
    if (card.ExpYear is not { } y || card.ExpMonth is not { } m)
      return false;
    return travel.Year > y || (travel.Year == y && travel.Month > m);
  }
}

public enum ConsentVerdict
{
  // verified, 3DS passed, merchant/unscheduled: may be activated
  Verified,

  // the customer is still in 3DS / verification: nothing is wrong, try again later
  Pending,

  // disabled / failed / not 3DS-verified / wrong kind of consent: never usable
  Rejected,
}

// THE single place that decides whether a gateway consent may become a usable card.
// The exact Airwallex field names/values for the 3DS outcome and the consent kind
// are NOT confirmed yet (the WP11 sandbox run settles them): fix them here, and
// only here. Payment:Card:StrictConsentChecks=false falls back to "status is
// VERIFIED" alone, for a sandbox that does not return those fields.
public static class ConsentVerification
{
  // The 3DS outcome is NOT on the consent: it is on the consent's initial payment attempt
  // (authentication_data.ds_data), summarised by ThreeDs.Summarize to the EMV status letter. Configurable via
  // Payment:Card:ThreeDsSuccessValues: Y = authenticated, A = attempted (the issuer took liability).
  public static readonly string[] DefaultThreeDsSuccess = ["Y", "A"];

  // Strict mode FAILS CLOSED: only a 3DS outcome we KNOW is a success, plus an explicit
  // merchant-initiated + unscheduled consent, is verified. A missing or unrecognised value is
  // Rejected, never waved through. Only the non-strict sandbox fallback relaxes this.
  // require3ds is its own switch (Payment:Card:Require3ds): ops may relax the 3DS outcome alone, keeping the
  // merchant/unscheduled/setup_ref checks.
  public static ConsentVerdict Evaluate(
    ConsentView v,
    bool strict,
    IReadOnlyCollection<string>? threeDsSuccess = null,
    bool require3ds = true
  )
  {
    var status = v.Status.Trim().ToUpperInvariant();
    if (status.Contains("PENDING") || status == "REQUIRES_CUSTOMER_ACTION")
      return ConsentVerdict.Pending;
    if (status != "VERIFIED")
      return ConsentVerdict.Rejected;
    if (!strict)
      return ConsentVerdict.Verified;

    if (require3ds)
    {
      var ok = (threeDsSuccess ?? DefaultThreeDsSuccess).Select(x => x.Trim().ToUpperInvariant()).ToArray();
      if (string.IsNullOrWhiteSpace(v.ThreeDsResult))
        return ConsentVerdict.Rejected;
      if (!ok.Contains(v.ThreeDsResult.Trim().ToUpperInvariant()))
        return ConsentVerdict.Rejected;
    }
    if (!string.Equals(v.NextTriggeredBy?.Trim(), "merchant", StringComparison.OrdinalIgnoreCase))
      return ConsentVerdict.Rejected;
    if (!string.Equals(v.MerchantTriggerReason?.Trim(), "unscheduled", StringComparison.OrdinalIgnoreCase))
      return ConsentVerdict.Rejected;
    return ConsentVerdict.Verified;
  }
}

// The 3DS outcome of a payment attempt, as Airwallex reports it in authentication_data.ds_data
// (https://www.airwallex.com/docs/api/payments/payment_attempts/retrieve). pa_res_status is the EMV
// status: Y authenticated, A attempted, N failed, U could not be performed, C challenge required, R rejected.
// eci is the fallback when it is absent: 05 / 02 (Mastercard) = authenticated, 06 / 01 (Mastercard) = attempted,
// 00 = failed. 07 is "failed or exempted" and means nothing here. null = 3DS did not run (a ds_data with only
// retry_count_for_auth_decline, as the sandbox API path returns).
public static class ThreeDs
{
  public static string? Summarize(string? paResStatus, string? eci)
  {
    var s = paResStatus?.Trim().ToUpperInvariant();
    if (s is "Y" or "A" or "N" or "U" or "C" or "R")
      return s;
    return eci?.Trim() switch
    {
      "05" or "02" => "Y",
      "06" or "01" => "A",
      "00" => "N",
      _ => null,
    };
  }
}

// The purchase-eligibility rule of a card booking, one place (CardService and tests share it)
public static class CardEligibility
{
  public static Result<SavedCard> Check(SavedCard? card, DateOnly tripDate)
  {
    if (card is not { Status: SavedCardStatus.Active })
      return new CardOperationException(
        CardFailureKind.Unprocessable,
        CardCodes.CardRequired,
        "Save a card before booking with a card"
      );
    if (CardExpiry.ExpiresBefore(card, tripDate))
      return new CardOperationException(
        CardFailureKind.Unprocessable,
        CardCodes.CardExpiresBeforeTrip,
        "Your card expires before this trip"
      );
    return card;
  }
}
