using App.Modules.Payments.Airwallex;
using CSharp_Result;
using Domain.PayNow;

namespace App.Modules.PayNow.Data;

// IPayNowGateway over Airwallex payment intents. Every request id of an order starts "ssn_<orderId>" so all of its
// payment_intent.* webhooks route to the PayNow handler; merchant_order_id = "ssn_<orderId>" finds a lost intent.
public class AirwallexPayNowGateway(AirWallexClient client, ILogger<AirwallexPayNowGateway> logger) : IPayNowGateway
{
  // the gateway call deadline (the customer is waiting for the QR)
  private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(20);

  public async Task<Result<PayNowQr>> CreateQr(Guid orderId, decimal amount, string currency)
  {
    using var cts = new CancellationTokenSource(Deadline);
    var created = await client.CreatePayNowIntent(
      new AirwallexPayNowCreateReq
      {
        RequestId = PayNowIds.Request(orderId),
        Amount = amount,
        Currency = currency,
        MerchantOrderId = PayNowIds.Request(orderId),
        Metadata = new Dictionary<string, string> { ["kind"] = "paynow_order", ["order_id"] = orderId.ToString() },
      },
      cts.Token
    );
    if (created.IsFailure())
      return created.FailureOrDefault()!;
    var intent = created.Get();
    if (string.IsNullOrWhiteSpace(intent.Id))
      return new InvalidOperationException("The PayNow intent came back without an id");

    // already confirmed (a replay) or already paid: no second confirm
    var confirmed = intent;
    if (intent.Status == "REQUIRES_PAYMENT_METHOD")
    {
      var c = await client.ConfirmPayNowIntent(intent.Id,
        new AirwallexPayNowConfirmReq { RequestId = PayNowIds.Confirm(orderId) }, cts.Token);
      if (c.IsFailure())
        return c.FailureOrDefault()!;
      confirmed = c.Get();
    }
    else if (intent.Status == "REQUIRES_CUSTOMER_ACTION" && intent.NextAction?.QrCode == null)
    {
      var again = await client.GetPayNowIntent(intent.Id, cts.Token);
      if (again.IsFailure())
        return again.FailureOrDefault()!;
      confirmed = again.Get() ?? intent;
    }

    var view = View(confirmed);
    if (view.State == PayNowIntentState.Open && confirmed.NextAction?.Type != "render_qrcode")
      logger.LogWarning("PayNow intent for order {OrderId}: unexpected next_action type '{Type}'", orderId,
        confirmed.NextAction?.Type);
    return new PayNowQr
    {
      Intent = view,
      // the secret is needed only for the Airwallex element fallback: kept with the intent the create returned
      ClientSecret = confirmed.ClientSecret ?? intent.ClientSecret,
      QrCode = view.State == PayNowIntentState.Open ? confirmed.NextAction?.QrCode : null,
      QrPageUrl = view.State == PayNowIntentState.Open ? confirmed.NextAction?.Url : null,
      ExpiresAt = AirwallexTime.Parse(confirmed.LatestPaymentAttempt?.ExpiresAt),
    };
  }

  public async Task<Result<PayNowIntentView?>> Get(string intentId)
  {
    using var cts = new CancellationTokenSource(Deadline);
    var r = await client.GetPayNowIntent(intentId, cts.Token);
    if (r.IsFailure())
      return r.FailureOrDefault()!;
    return r.Get() is { } i ? View(i) : (PayNowIntentView?)null;
  }

  public async Task<Result<PayNowIntentView?>> FindByOrder(Guid orderId)
  {
    using var cts = new CancellationTokenSource(Deadline);
    var r = await client.ListPayNowIntents(PayNowIds.Request(orderId), cts.Token);
    if (r.IsFailure())
      return r.FailureOrDefault()!;
    // a paid intent wins over any other the order may have
    // only an intent the gateway itself ties to THIS order id (the list filter is not trusted alone)
    var mine = PayNowIds.Request(orderId);
    var items = r.Get().Items
      .Where(i => !string.IsNullOrWhiteSpace(i.Id) && i.MerchantOrderId == mine)
      .Select(View)
      .ToList();
    return items.FirstOrDefault(i => i.State == PayNowIntentState.Succeeded)
      ?? items.FirstOrDefault(i => i.State == PayNowIntentState.Open)
      ?? items.FirstOrDefault();
  }

  public async Task<Result<PayNowIntentView>> Cancel(string intentId, Guid orderId)
  {
    using var cts = new CancellationTokenSource(Deadline);
    var r = await client.CancelPayNowIntent(intentId,
      new AirwallexPayNowCancelReq { RequestId = PayNowIds.Cancel(orderId), CancellationReason = "PayNow QR not paid in time" },
      cts.Token);
    if (r.IsFailure())
      return r.FailureOrDefault()!;
    return View(r.Get());
  }

  public static PayNowIntentView View(AirwallexPayNowIntentRes i) =>
    new()
    {
      IntentId = i.Id,
      State = i.Status switch
      {
        "SUCCEEDED" => PayNowIntentState.Succeeded,
        "CANCELLED" => PayNowIntentState.Cancelled,
        _ => PayNowIntentState.Open,
      },
      Amount = i.Amount,
      CapturedAmount = i.CapturedAmount,
      Currency = i.Currency,
      // never null from the gateway: a missing merchant order id matches no order
      OrderRef = i.MerchantOrderId ?? "",
    };
}
