using System.ComponentModel;
using System.Text.Json.Serialization;

namespace App.Error.V1;

[Description(
  "The admin hard delete was refused: the account owns a booking, or another kept row still references it. Erase its personal data with POST /api/v1/User/{id}/wipe instead"
)]
public class UserHasRecords : IDomainProblem
{
  // The shared error portal discovers problem types with Activator.CreateInstance.
  public UserHasRecords() { }

  public UserHasRecords(string detail, string userId)
  {
    this.Detail = detail;
    this.UserId = userId;
  }

  [JsonIgnore]
  public string Id { get; } = "user_has_records";

  [JsonIgnore]
  public string Title { get; } = "Account has records";

  [JsonIgnore]
  public string Version { get; } = "v1";

  public string Detail { get; } = string.Empty;

  // the same for every caller of this problem, so tooling can branch on data.code
  [Description("Always user_has_records")]
  public string Code { get; } = "user_has_records";

  [Description("The account that could not be deleted")]
  public string UserId { get; } = string.Empty;
}
