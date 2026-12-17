using CSharp_Result;

namespace App.Modules.Payments.Airwallex;

// Payouts (POC): beneficiary + transfer calls, over the same hardened call path as the card API (never throws, a
// failed Result holds an AirwallexCardApiException that says whether the gateway may have acted).
public partial class AirWallexClient
{
  public Task<Result<AirwallexBeneficiaryRes>> CreatePayoutBeneficiary(AirwallexCreateBeneficiaryReq req, CancellationToken ct = default) =>
    this.CardCall<AirwallexBeneficiaryRes>("create beneficiary", HttpMethod.Post, "api/v1/beneficiaries/create", req, ct);

  public Task<Result<AirwallexPayoutRes>> CreatePayout(AirwallexPayoutReq req, CancellationToken ct = default) =>
    this.CardCall<AirwallexPayoutRes>("create transfer", HttpMethod.Post, "api/v1/transfers/create", req, ct);

  // null (not an error) when the gateway has no such transfer
  public async Task<Result<AirwallexPayoutRes?>> GetPayout(string transferId, CancellationToken ct = default)
  {
    var r = await this.CardCall<AirwallexPayoutRes>(
      "get transfer",
      HttpMethod.Get,
      $"api/v1/transfers/{Uri.EscapeDataString(transferId)}",
      null,
      ct,
      notFoundIsNull: true
    );
    return r.IsFailure() ? r.FailureOrDefault()! : (AirwallexPayoutRes?)r.SuccessOrDefault();
  }

  // the transfer created under one of our request ids (the listing filters on request_id), or null
  public async Task<Result<AirwallexPayoutRes?>> FindPayoutByRequestId(string requestId, CancellationToken ct = default)
  {
    var r = await this.CardCall<AirwallexPayoutListRes>(
      "list transfers",
      HttpMethod.Get,
      $"api/v1/transfers?request_id={Uri.EscapeDataString(requestId)}",
      null,
      ct
    );
    if (r.IsFailure())
      return r.FailureOrDefault()!;
    // trust only an exact request id match, never "the first transfer"
    return r.SuccessOrDefault()!.Items.FirstOrDefault(t => string.Equals(t.RequestId, requestId, StringComparison.Ordinal));
  }
}
