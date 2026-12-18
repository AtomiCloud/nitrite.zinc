namespace App.Modules.Payments.Airwallex;

public enum WebhookRoute
{
  // anything we do not own: acknowledge (200) and ignore
  Ignore = 0,

  // transfer.*: payout, resolves a Withdrawal
  Transfer = 1,

  // refund.* minted for a withdrawal (or foreign): existing refund handler
  WithdrawalRefund = 2,

  // refund.* whose request id starts "ssr_": card refund
  CardRefund = 3,

  // payment_intent.* with a bare Guid request id: wallet deposit
  Deposit = 4,

  // payment_intent.* whose request id starts "ssa_": card charge (seat auth)
  CardCharge = 5,

  // payment_consent.*: saved-card lifecycle
  CardConsent = 6,

  // payout.transfer.* (the names Airwallex really sends; confirmed on the sandbox 18 Dec 2026): a POKE, never a
  // source of money state: the payout is re-read from the gateway (see AirwallexWebhookService.ProcessPayoutTransfer)
  PayoutTransfer = 7,

  // payment_intent.* whose request id starts "ssn_": a PayNow order (one QR, one or many bookings). Never a wallet
  // deposit, whatever the rest of the id looks like.
  PayNowOrder = 8,
}

// Pure routing of Airwallex webhook events by name + request id. Never
// throws: anything unrecognised routes to Ignore so the webhook answers 200
// (a non-2xx makes Airwallex redeliver for about 3 days).
public static class AirwallexWebhookRouter
{
  public const string CardChargePrefix = "ssa_";
  public const string CardRefundPrefix = "ssr_";
  public const string PayNowOrderPrefix = "ssn_";

  public static WebhookRoute Classify(AirwallexEvent evt)
  {
    var name = evt.Name ?? string.Empty;
    var requestId = evt.Data?.Object?.RequestId ?? string.Empty;

    // payout.transfer.funding.* is the funding sub-lifecycle of a transfer, not its outcome
    if (name.StartsWith("payout.transfer.funding", StringComparison.OrdinalIgnoreCase))
      return WebhookRoute.Ignore;

    if (name.StartsWith("payout.transfer.", StringComparison.OrdinalIgnoreCase))
      return WebhookRoute.PayoutTransfer;

    if (name.StartsWith("transfer", StringComparison.OrdinalIgnoreCase))
      return WebhookRoute.Transfer;

    if (name.StartsWith("refund.", StringComparison.OrdinalIgnoreCase))
      return requestId.StartsWith(CardRefundPrefix, StringComparison.Ordinal)
        ? WebhookRoute.CardRefund
        : WebhookRoute.WithdrawalRefund;

    if (name.StartsWith("payment_intent.", StringComparison.OrdinalIgnoreCase))
    {
      if (requestId.StartsWith(CardChargePrefix, StringComparison.Ordinal))
        return WebhookRoute.CardCharge;
      if (requestId.StartsWith(PayNowOrderPrefix, StringComparison.Ordinal))
        return WebhookRoute.PayNowOrder;
      return Guid.TryParse(requestId, out _) ? WebhookRoute.Deposit : WebhookRoute.Ignore;
    }

    if (name.StartsWith("payment_consent.", StringComparison.OrdinalIgnoreCase))
      return WebhookRoute.CardConsent;

    return WebhookRoute.Ignore;
  }
}
