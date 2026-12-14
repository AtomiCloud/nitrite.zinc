using CSharp_Result;
using Domain.Exceptions;

namespace Domain.Withdrawal;

// The wallet's refundable card pool, read from zinc's refund evidence and the
// gateway's own refund record. Withdrawal creation, the method policy and the
// card-refund approval each ask it for the pool, so it lives behind its own
// contract instead of inside the withdrawal workflow.
public interface IRefundablePoolReader
{
  Task<Result<List<RefundablePayment>>> Compute(Guid walletId, int refundWindowDays);

  Task<Result<Dictionary<string, List<GatewayRefund>>>> GatewayRefundsByIntent(
    IEnumerable<string> paymentIntentIds
  );
}

public class RefundablePoolReader(
  IWithdrawalRefundRepository refundRepo,
  IRefundGateway refundGateway
) : IRefundablePoolReader
{
  // The wallet's refundable pool: captured Airwallex card payments inside the
  // window, oldest first, each minus what has already gone back to that card
  // — the gateway's own refund record (which includes refunds an admin issued
  // by hand on the dashboard) plus any active zinc fragment the gateway does
  // not list yet; see RefundPool for the no-double-count rule. Only Failed
  // fragments and failed gateway refunds release their claim on the intent.
  // The gateway is asked for EVERY intent: if it cannot answer, the pool
  // fails rather than falling back to zinc's partial view — planning against
  // a number that ignores hand-issued refunds is how a withdrawal ends up
  // carving a refund the gateway can never create.
  public Task<Result<List<RefundablePayment>>> Compute(Guid walletId, int refundWindowDays)
  {
    var since = DateTime.UtcNow.AddDays(-refundWindowDays);
    return refundRepo
      .ListFundingPayments(walletId, since)
      .ThenAwait(async Task<Result<List<RefundablePayment>>> (payments) =>
      {
        var fragmentsR = await refundRepo.ListActiveRefundsByPayment(
          payments.Select(p => p.PaymentId)
        );
        if (fragmentsR.IsFailure())
          return (Result<List<RefundablePayment>>)fragmentsR.FailureOrDefault();
        var gatewayR = await this.GatewayRefundsByIntent(payments.Select(p => p.PaymentIntentId));
        if (gatewayR.IsFailure())
          return (Result<List<RefundablePayment>>)gatewayR.FailureOrDefault();
        return RefundPool.Compute(payments, fragmentsR.SuccessOrDefault(), gatewayR.SuccessOrDefault());
      });
  }

  // How many per-intent refund listings run at once: a wallet can hold a few
  // dozen funding payments inside the window, so a small fan-out keeps the
  // pool quick without bursting the gateway
  private const int GatewayRefundLookupConcurrency = 4;

  public async Task<Result<Dictionary<string, List<GatewayRefund>>>> GatewayRefundsByIntent(
    IEnumerable<string> paymentIntentIds
  )
  {
    var intents = paymentIntentIds.Distinct(StringComparer.Ordinal);
    var byIntent = new Dictionary<string, List<GatewayRefund>>(StringComparer.Ordinal);
    foreach (var batch in intents.Chunk(GatewayRefundLookupConcurrency))
    {
      var results = await Task.WhenAll(
        batch.Select(async intent =>
          (Intent: intent, Refunds: await refundGateway.ListRefundsByPaymentIntent(intent))
        )
      );
      foreach (var (intent, refunds) in results)
      {
        if (refunds.IsFailure())
          return new RefundGatewayUnavailableException(
            $"Could not read the existing refunds of payment intent '{intent}' from Airwallex, so the refundable pool cannot be trusted — try again later",
            refunds.FailureOrDefault()
          );
        byIntent[intent] = refunds.SuccessOrDefault();
      }
    }
    return byIntent;
  }
}
