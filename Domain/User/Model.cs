using Domain.Wallet;

namespace Domain.User;

public record UserSearch
{
  public string? Id { get; init; }

  public string? Username { get; init; }

  public string? Email { get; init; }

  public int Limit { get; init; }

  public int Skip { get; init; }
}

public record User
{
  public required UserPrincipal Principal { get; init; }

  public required WalletPrincipal Wallet { get; init; }
}

public record UserPrincipal
{
  public required string Id { get; init; }
  public required UserRecord Record { get; init; }

  // PDPA erasure audit stamp: set exactly once by the account wipe; a
  // non-null WipedAt marks the row as anonymized (PII gone, id retained for
  // financial linkage) and blocks re-wipe and token-sync resurrection
  public DateTime? WipedAt { get; init; }

  // the acting admin's sub that performed the wipe
  public string? WipedById { get; init; }
}

// result of a PDPA account wipe (the pinned wire contract carries these two)
public record UserWipe
{
  public required string Id { get; init; }
  public required DateTime WipedAt { get; init; }
}

public record UserRecord
{
  public required string Username { get; init; }
  public string? Email { get; init; }
  public bool? EmailVerified { get; init; }

  // iat of the validated ID token the Email/EmailVerified pair was taken from. NULL on a record = no
  // ID token was supplied (a token sync then keeps the stored pair); non-null = authoritative snapshot
  // (even with an absent email, which clears it). Stored so an older same-sub token cannot roll back
  // a newer snapshot.
  public DateTime? EmailSnapshotAt { get; init; }
  public string[]? Roles { get; init; }

  // Admin-managed roles for discount/pricing targeting. Roles above mirrors
  // the Logto JWT and is overwritten by the frontend token sync, so
  // admin-granted roles live here instead; only mutated via the dedicated
  // add/remove role flows (the data-layer Update preserves it) and never
  // used for authorization
  public string[] ExtraRoles { get; init; } = [];

  // user-controlled opt-out of booking emails (default ON). Like ExtraRoles it
  // is NOT part of the token sync: only the dedicated email-notifications
  // flow writes it. The ticket-bought (Completed) email ignores it and is
  // always sent — it carries the ticket.
  public bool EmailNotifications { get; init; } = true;

  // opt-in (default OFF) consent to marketing about OTHER products by
  // DurianCloud and its network. Separate from Terms and from the transactional
  // EmailNotifications. Like ExtraRoles it is NOT part of the token sync: only
  // registration (create) and the dedicated marketing-consent flow write it.
  public bool MarketingConsent { get; init; } = false;

  // when MarketingConsent last changed (UTC); null = never decided
  public DateTime? MarketingConsentAt { get; init; }
}
