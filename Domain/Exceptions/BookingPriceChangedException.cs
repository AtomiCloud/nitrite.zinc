namespace Domain.Exceptions;

public class BookingPriceChangedException(string expected, string actual, string? message = null)
  : Exception(message ?? "The booking price changed. Refresh the quote and confirm again.")
{
  public string Expected { get; } = expected;

  public string Actual { get; } = actual;
}
