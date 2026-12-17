using System.ComponentModel;
using System.Text.Json.Serialization;

namespace App.Error.V1;

[Description(
  "The username typed to reveal a user's personal details does not match that user (or the user does not exist; the two are indistinguishable on purpose). The attempt is written to the PII audit log."
)]
public class PiiRevealUsernameMismatch : IDomainProblem
{
  public PiiRevealUsernameMismatch() { }

  public PiiRevealUsernameMismatch(string detail)
  {
    this.Detail = detail;
  }

  [JsonIgnore]
  public string Id { get; } = "reveal_username_mismatch";

  [JsonIgnore]
  public string Title { get; } = "Reveal Username Mismatch";

  [JsonIgnore]
  public string Version { get; } = "v1";

  public string Detail { get; } = string.Empty;

  [Description("Stable machine code of the refusal")]
  public string Code { get; } = "reveal_username_mismatch";
}
