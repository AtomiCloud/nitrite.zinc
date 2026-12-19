using CSharp_Result;
using Domain.PayNow;

namespace App.Modules.PayNow;

// A PayNow order's refund target = the user's PayNow profile (legal name + SG mobile)
public class PayNowPayeeSource(IPayNowProfileRepository profiles) : IPayNowPayeeSource
{
  public Task<Result<PayNowPayee?>> Get(string userId) =>
    profiles.Get(userId).Then(p => p == null ? null : new PayNowPayee(p.LegalName, p.Phone), Errors.MapNone);
}
