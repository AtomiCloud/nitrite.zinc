using System.ComponentModel;
using System.Text.Json.Serialization;

namespace App.Error.V1;

[Description(
  "Too many attempts to reveal users' personal details by this staff member in the window. The attempt is written to the PII audit log."
)]
public class PiiRevealRateLimited : IDomainProblem
{
  public PiiRevealRateLimited() { }

  public PiiRevealRateLimited(string detail, int retryAfterSeconds, int limit, int windowMinutes)
  {
    this.Detail = detail;
    this.RetryAfterSeconds = retryAfterSeconds;
    this.Limit = limit;
    this.WindowMinutes = windowMinutes;
  }

  [JsonIgnore]
  public string Id { get; } = "reveal_rate_limited";

  [JsonIgnore]
  public string Title { get; } = "Reveal Rate Limited";

  [JsonIgnore]
  public string Version { get; } = "v1";

  public string Detail { get; } = string.Empty;

  [Description("Stable machine code of the refusal")]
  public string Code { get; } = "reveal_rate_limited";

  [Description("Seconds until the oldest counted attempt leaves the window")]
  public int RetryAfterSeconds { get; }

  [Description("Attempts allowed per window")]
  public int Limit { get; }

  [Description("Window length in minutes")]
  public int WindowMinutes { get; }
}
