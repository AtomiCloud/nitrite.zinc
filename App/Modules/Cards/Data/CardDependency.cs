using Domain.Card;

namespace App.Modules.Cards.Data;

// Translates an infrastructure failure at the data boundary into a domain-owned dependency failure that keeps
// its cause (for logs and traces) but carries no driver text for the caller.
internal static class CardDependency
{
  public static Exception From(Exception e) =>
    e is CardOperationException or OperationCanceledException
      ? e
      : new CardOperationException(
        CardFailureKind.Unavailable,
        CardCodes.DependencyUnavailable,
        "The card service is unavailable: try again shortly",
        e
      );
}
