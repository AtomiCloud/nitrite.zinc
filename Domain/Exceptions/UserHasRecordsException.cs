namespace Domain.Exceptions;

// the admin hard delete was refused: the account owns a booking, or another
// kept row still references it — maps to 409 at the edge
public class UserHasRecordsException(string? message, string userId)
  : Exception(message)
{
  public string UserId { get; init; } = userId;
}
