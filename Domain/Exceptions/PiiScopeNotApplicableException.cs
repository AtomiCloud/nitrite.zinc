namespace Domain.Exceptions;

// A scoped PII door was asked for a withdrawal / booking whose status does not
// need it (e.g. a payout number for an already-completed withdrawal).
public class PiiScopeNotApplicableException(string scope, string status)
  : Exception("Personal details are not available for this item in its current state")
{
  public string Scope { get; } = scope;

  public string Status { get; } = status;
}
