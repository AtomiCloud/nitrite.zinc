namespace Domain.Exceptions;

// A webhook poke named a withdrawal that does not exist, or that is not a PayNow payout (e.g. a card refund): a poke
// only ever re-reads PayNow payouts, so the caller falls back to the bounded open-payout recheck. Carries no id.
public class NotAPayNowPayoutException() : Exception("The poke target is not a PayNow payout of ours");
