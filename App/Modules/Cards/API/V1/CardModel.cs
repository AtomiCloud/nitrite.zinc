using Domain.Card;

namespace App.Modules.Cards.API.V1;

// REQ: none. Completing a card setup takes no body (zinc reads the consent from the setup's own intent).

// token: the signed link from the card-declined email; null = the signed-in user's own card
public record ReactivateCardReq(string? Token);

// RESP
public record CardRes(
  Guid Id,
  string Status,
  string? Brand,
  string? Last4,
  int? ExpMonth,
  int? ExpYear,
  string? InvalidReason,
  // false once the one allowed "I have updated my card" was used up on this card
  bool CanReactivate
);

// What the browser needs to open the gateway's hosted page (redirectToCheckout): IntentId + ClientSecret are the
// amount-0 intent's (no charge is made); CustomerId, Currency and CountryCode go in as they are.
public record CardSetupRes(Guid SetupId, string CustomerId, string IntentId, string ClientSecret, string Currency, string CountryCode, string SetupRef);

// what the email landing page shows before the Confirm click (never changes anything)
public record CardTokenPreviewRes(string? Brand, string? Last4, int? ExpMonth, int? ExpYear);

// admin worklist row: ids and amounts only, never card or personal data
public record CardChargeRes(Guid Id, Guid BookingId, string State, decimal Amount, decimal? CapturedAmount, string? DeclineCode, DateTime UpdatedAt);

// admin worklist row: ids and amounts only, never card or personal data
public record CardRefundRes(Guid Id, Guid BookingId, string Status, decimal Amount, string? FailureReason, int Attempts, DateTime UpdatedAt);

// the real outcome of an admin refund retry: Reopened=false when the refund was not Failed (nothing was sent)
public record CardRefundRetryRes(bool Reopened, string? Status);

public static class CardMapper
{
  public static CardRefundRes ToRes(this CardRefund r) =>
    new(r.Id, r.BookingId, r.Status.ToString(), r.Amount, r.FailureReason, r.Attempts, r.UpdatedAt);

  public static CardChargeRes ToRes(this CardCharge c) =>
    new(c.Id, c.BookingId, c.State.ToString(), c.Amount, c.CapturedAmount, DeclineCodes.Safe(c.DeclineCode), c.UpdatedAt);

  public static CardRes ToRes(this SavedCard c, bool canReactivate) =>
    new(
      c.Id,
      c.Status.ToString(),
      c.Brand,
      c.Last4,
      c.ExpMonth,
      c.ExpYear,
      c.InvalidReason,
      canReactivate
    );

  public static CardSetupRes ToRes(this CardSetup s) =>
    new(s.SetupId, s.CustomerId, s.IntentId, s.ClientSecret, s.Currency, s.CountryCode, s.SetupRef);
}
