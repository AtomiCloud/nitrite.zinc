using System.ComponentModel;
using System.Text.Json.Serialization;
using Domain.Card;

namespace App.Error.V1;

[Description(
  "A saved-card operation was refused. Code is a stable machine string, e.g. setup_limit, reactivation_limit, token_used, token_expired, card_not_invalid"
)]
public class CardProblem : IDomainProblem
{
  public CardProblem() { }

  public CardProblem(string detail, CardFailureKind kind, string code)
  {
    this.Detail = detail;
    this.Kind = kind.ToString();
    this.Code = code;
  }

  [JsonIgnore]
  public string Id { get; } = "card_problem";

  [JsonIgnore]
  public string Title { get; } = "Card Problem";

  [JsonIgnore]
  public string Version { get; } = "v1";

  public string Detail { get; } = string.Empty;

  [Description("Kind of refusal: NotFound, Conflict, Invalid, TooManyRequests, Unauthenticated, Unavailable")]
  public string Kind { get; } = string.Empty;

  [Description("Stable machine code of the refusal")]
  public string Code { get; } = string.Empty;
}
