using App.Modules.Payments.Airwallex;
using CSharp_Result;
using Domain.Withdrawal;

namespace App.Modules.Withdrawals.Data;

public class AirwallexPayoutGateway(AirWallexClient client) : IPayoutGateway
{
  private const string Currency = "SGD";

  public Task<Result<PayoutConfirmation>> CreatePayout(PayoutRequest request)
  {
    // refused before anything is sent: nothing exists at the gateway, so this is a definitive rejection
    if (!AirwallexMoney.IsWireSafe(request.Amount))
      return Task.FromResult<Result<PayoutConfirmation>>(new Domain.Exceptions.PayoutRejectedException(
        $"Payout amount {request.Amount} is not a positive amount in whole cents; nothing was sent."));
    var req = new AirwallexCreateTransferReq
    {
      RequestId = request.RequestId,
      SourceCurrency = Currency,
      TransferCurrency = Currency,
      TransferAmount = request.Amount,
      TransferMethod = "LOCAL",
      Reason = "personal_funds_transfer",
      Reference = request.Reference ?? $"{(global::Domain.Brand.Name)} Withdrawal",
      Beneficiary = new AirwallexTransferBeneficiary
      {
        EntityType = "PERSONAL",
        BankDetails = new AirwallexTransferBankDetails
        {
          AccountCurrency = Currency,
          BankCountryCode = "SG",
          // Sandbox-verified 18 Dec 2026: the gateway rejects "paynow_id" ("not a valid type"); a PayNow mobile is
          // routing type "phone_number" with the value "+65-XXXXXXXX" (other forms: error 092)
          AccountRoutingType1 = "phone_number",
          AccountRoutingValue1 = ToPayNowId(request.PayNowNumber),
          AccountName = string.IsNullOrWhiteSpace(request.LegalName) ? "PayNow recipient" : request.LegalName,
          LocalClearingSystem = "FAST",
        },
      },
    };
    return client
      .CreateTransfer(req, request.NotAfter, request.StillOwned)
      .Then(res => new PayoutConfirmation { Id = res.Id }, Errors.MapNone);
  }

  public async Task<Result<PayoutStatus>> GetPayoutStatus(string requestId, string? confirmationNumber)
  {
    var lookup = await (
      confirmationNumber != null
        ? client.GetTransfer(confirmationNumber)
        : client.GetTransferByRequestId(requestId)
    );
    // addressed by transfer id: the answer must BE that transfer; a transfer id the gateway does not know is not proof
    // that nothing was sent, so the request id decides
    if (confirmationNumber != null && lookup.IsSuccess())
    {
      if (lookup.Get() == null)
        lookup = await client.GetTransferByRequestId(requestId);
      else if (lookup.Get()!.Id != confirmationNumber)
        return new InvalidOperationException("The gateway answered a transfer lookup with another transfer");
    }
    // a transfer naming another request id is never an answer about ours (one with none is left to the caller)
    if (lookup.IsSuccess() && lookup.Get() is { RequestId: { } named } && named != requestId)
      return new InvalidOperationException("The gateway answered a payout lookup with another transfer");
    return lookup.Then(
      transfer =>
      {
        if (transfer == null)
          return new PayoutStatus { Outcome = PayoutOutcome.NotFound, ConfirmationNumber = null };
        var status = transfer.Status.ToUpperInvariant();
        var outcome = AirwallexTransferStatuses.Settled.Contains(status) ? PayoutOutcome.Settled
          : AirwallexTransferStatuses.Failed.Contains(status) ? PayoutOutcome.Failed
          : PayoutOutcome.InFlight;
        return new PayoutStatus { Outcome = outcome, ConfirmationNumber = transfer.Id, RequestId = transfer.RequestId };
      },
      Errors.MapNone
    );
  }

  // PayNow mobile IDs are addressed in E.164 form; local 8-digit numbers get
  // the Singapore country prefix
  public static string ToPayNowId(string payNowNumber)
  {
    var digits = new string(payNowNumber.Where(char.IsDigit).ToArray());
    if (digits.Length == 10 && digits.StartsWith("65", StringComparison.Ordinal))
      digits = digits[2..];
    return "+65-" + digits;
  }
}
