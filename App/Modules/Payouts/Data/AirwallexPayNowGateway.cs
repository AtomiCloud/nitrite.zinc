using App.Modules.Payments.Airwallex;
using CSharp_Result;
using Domain.Exceptions;
using Domain.Payout;

namespace App.Modules.Payouts.Data;

// IPayNowPayoutGateway over the Airwallex client (POC). The gateway's definitive 4xx rejections become
// PayoutRejectedException (no transfer was created); everything else stays ambiguous.
public class AirwallexPayNowGateway(AirWallexClient client, PayNowPayoutOptions? options = null) : IPayNowPayoutGateway
{
  private readonly PayNowPayoutOptions o = options ?? new PayNowPayoutOptions();

  // a definitive validation rejection proves nothing was created; 408/429/5xx/transport/replay prove nothing
  private static Exception Classify(Exception? e) =>
    e is AirwallexCardApiException { Ambiguous: false, NotSent: false, Status: >= 400 and < 500 } x
      ? new PayoutRejectedException($"Airwallex rejected the request ({x.Status}, {x.Code ?? "other"})")
      : e ?? new InvalidOperationException("unknown payout failure");

  public async Task<Result<string>> CreateBeneficiary(PayNowPayee payee)
  {
    var parts = payee.LegalName.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
    var r = await client.CreatePayoutBeneficiary(
      new AirwallexCreateBeneficiaryReq
      {
        Beneficiary = new AirwallexPayoutBeneficiary
        {
          FirstName = parts[0],
          // one-word legal names exist: the gateway wants both
          LastName = parts.Length > 1 ? parts[1] : parts[0],
          BankDetails = new AirwallexPayoutBankDetails
          {
            AccountName = payee.LegalName,
            AccountRoutingType1 = o.RoutingType,
            AccountRoutingValue1 = PayNowMobile.ToProxy(payee.Mobile),
            LocalClearingSystem = o.LocalClearingSystem,
          },
        },
      }
    );
    if (r.IsFailure())
      return Classify(r.FailureOrDefault());
    return r.SuccessOrDefault()!.ResolvedId is { } id ? id : new InvalidOperationException("Airwallex returned a beneficiary without an id");
  }

  public async Task<Result<PayNowTransfer?>> FindTransfer(string requestId)
  {
    var r = await client.FindPayoutByRequestId(requestId);
    return r.IsFailure() ? r.FailureOrDefault()! : Map(r.SuccessOrDefault());
  }

  public async Task<Result<PayNowTransfer>> CreateTransfer(string requestId, string beneficiaryId, decimal amount, string reference, string? remarks)
  {
    var r = await client.CreatePayout(
      new AirwallexPayoutReq
      {
        RequestId = requestId,
        BeneficiaryId = beneficiaryId,
        TransferAmount = amount,
        Reason = o.Reason,
        Reference = reference,
        Remarks = remarks,
      }
    );
    if (r.IsFailure())
      return Classify(r.FailureOrDefault());
    return Map(r.SuccessOrDefault())!;
  }

  public async Task<Result<PayNowTransfer?>> GetTransfer(string transferId)
  {
    var r = await client.GetPayout(transferId);
    return r.IsFailure() ? r.FailureOrDefault()! : Map(r.SuccessOrDefault());
  }

  public static PayNowTransfer? Map(AirwallexPayoutRes? t) =>
    t == null
      ? null
      : new PayNowTransfer
      {
        Id = t.Id,
        RequestId = t.RequestId,
        Status = t.Status,
        Outcome = PayNowStatuses.Map(t.Status),
        FailureCode = PayNowStatuses.Map(t.Status) == PayoutOutcome.Failed ? t.FailureCode ?? "unknown" : null,
        FailureDetail = PayNowStatuses.Map(t.Status) == PayoutOutcome.Failed ? t.FailureReason : null,
        Fee = t.FeeAmount,
      };

  // A payout.transfer.* / transfer.* webhook: our request id (ssp_{payoutKey}_{attempt}) + the transfer's status.
  // null for events that are not ours (a transfer made by hand in the portal, BunnyBooker-style ids, ...).
  public static (string PayoutKey, int Attempt, PayNowTransfer Transfer)? FromEvent(AirwallexEvent evt)
  {
    var name = evt.Name ?? "";
    if (!name.StartsWith("transfer", StringComparison.OrdinalIgnoreCase) && !name.StartsWith("payout.transfer", StringComparison.OrdinalIgnoreCase))
      return null;
    var o = evt.Data?.Object;
    if (o == null || PayNowPayoutClient.Parse(o.RequestId) is not { } key)
      return null;
    var status = string.IsNullOrWhiteSpace(o.Status) ? name[(name.LastIndexOf('.') + 1)..] : o.Status;
    return (key.PayoutKey, key.Attempt, new PayNowTransfer { Id = o.Id, RequestId = o.RequestId, Status = status, Outcome = PayNowStatuses.Map(status) });
  }
}

// what must be agreed with the account (confirmed by the beneficiary form schema once the key may read it)
public class PayNowPayoutOptions
{
  // Sandbox-verified 17 Dec 2026 (and the owner's live portal payouts): phone_number + "+65-XXXXXXXX" + FAST.
  // "paynow_id" (BunnyBooker's API rail) is rejected: "paynow_id is not a valid type".
  public string RoutingType { get; set; } = "phone_number";

  public string? LocalClearingSystem { get; set; } = "FAST";

  // the API value of the portal's 'Business expenses'
  public string Reason { get; set; } = "business_expenses";
}
