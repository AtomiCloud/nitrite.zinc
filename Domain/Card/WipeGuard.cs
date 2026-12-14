using CSharp_Result;

namespace Domain.Card;

// PDPA erasure vs card activity. Erasing a user whose card money is unsettled would orphan a
// gateway hold we can no longer attribute; leaving a queued card booking pickable would let
// tin buy a seat for a passenger whose details were erased.
public interface ICardWipeGuard
{
  // read-only early refusal (before any blob is removed). Not authoritative: see SettleForWipe.
  Task<Result<Unit>> EnsureSettled(string userId);

  // Runs INSIDE the erasure transaction (same commit): refuses (InvalidUserWipeOperationException,
  // "card_activity_unsettled") while a charge is open or a card booking is mid-flight; otherwise
  // cancels the user's queued card bookings and removes the saved card, queueing the consent
  // revocation. A failed or refused wipe therefore changes nothing.
  // It FIRST updates the user's card row: opening a charge updates that same row in its own
  // transaction, so the two can never both commit (the loser gets a serialization failure).
  Task<Result<Unit>> SettleForWipe(string userId);
}
