using CSharp_Result;

namespace App.Modules.Payments.Airwallex;

// Provider-absent binding (diene-corpus environments.md §0.7 C5): a data fork
// starts with NO payment provider attached. Every Airwallex adapter reaches the
// provider through IGatewayAuthenticator, so this binding makes payment,
// payout, refund and the fee/top-up sources fail closed without any network call.
public class DisabledGatewayAuthenticator : IGatewayAuthenticator
{
  public const string Reason =
    "Payment provider is not attached (Payment:Airwallex:Enabled is false)";

  public Task<Result<string>> GetToken() =>
    Task.FromResult(new Result<string>(new PaymentProviderAbsentException(Reason)));
}

public class PaymentProviderAbsentException(string message) : InvalidOperationException(message);
