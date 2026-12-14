using App.Modules.Cards.Data;
using CSharp_Result;
using Domain.Card;

namespace UnitTest.Cards;

public static class CardTestExtensions
{
  // Activation goes through THE production decision point (ResolveConsent, under the per-user lock):
  // the repository no longer has a separate Activate.
  public static async Task<Result<CardActivation>> Activate(this CardRepository repo, Guid cardId, VerifiedCard v)
  {
    var card = (await repo.GetById(cardId)).SuccessOrDefault();
    if (card == null)
      return new CardOperationException(CardFailureKind.NotFound, CardCodes.SetupNotFound, "Card setup not found");
    var res = await repo.ResolveConsent(
      new ConsentClaim
      {
        UserId = card.UserId,
        ConsentId = v.ConsentId,
        SetupId = cardId,
        Verdict = ConsentVerdict.Verified,
        Card = v,
        FailSetupOnReject = true,
        ReadAt = DateTime.UtcNow,
      }
    );
    if (res.IsFailure())
      return res.FailureOrDefault()!;
    var r = res.SuccessOrDefault()!;
    return r.Outcome switch
    {
      ConsentOutcome.Activated => new CardActivation { Card = r.Card!, Replaced = r.Replaced, Changed = true },
      ConsentOutcome.AlreadyActive => new CardActivation { Card = r.Card!, Changed = false },
      ConsentOutcome.NotBound => r.Error!,
      ConsentOutcome.UserGone => new CardOperationException(CardFailureKind.Conflict, CardCodes.UserUnavailable, "gone"),
      _ => new CardOperationException(CardFailureKind.Conflict, CardCodes.SetupNotPending, "This card setup is no longer pending"),
    };
  }
}
