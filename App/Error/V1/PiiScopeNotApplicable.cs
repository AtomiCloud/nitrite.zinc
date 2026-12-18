using System.ComponentModel;
using System.Text.Json.Serialization;

namespace App.Error.V1;

[Description(
  "Staff asked for a customer's personal details through a scoped door (manual payout number, booking passenger/ticket for manual work) but the item is not in a state that needs it. The attempt is written to the PII audit log."
)]
public class PiiScopeNotApplicable : IDomainProblem
{
  public PiiScopeNotApplicable() { }

  public PiiScopeNotApplicable(string detail, string scope, string status)
  {
    this.Detail = detail;
    this.Scope = scope;
    this.Status = status;
  }

  [JsonIgnore]
  public string Id { get; } = "pii_scope_not_applicable";

  [JsonIgnore]
  public string Title { get; } = "PII Scope Not Applicable";

  [JsonIgnore]
  public string Version { get; } = "v1";

  public string Detail { get; } = string.Empty;

  [Description("Stable machine code of the refusal")]
  public string Code { get; } = "pii_scope_not_applicable";

  [Description("manual_payout | manual_intervention | ticket_repair | terminate_refund")]
  public string Scope { get; } = string.Empty;

  [Description("The item's current status")]
  public string Status { get; } = string.Empty;
}
