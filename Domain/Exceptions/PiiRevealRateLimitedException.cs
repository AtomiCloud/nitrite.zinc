namespace Domain.Exceptions;

// Too many reveal attempts by this staff member inside the window.
public class PiiRevealRateLimitedException(int retryAfterSeconds, int limit, int windowMinutes)
  : Exception("Too many reveal attempts, try again later")
{
  public int RetryAfterSeconds { get; } = retryAfterSeconds;

  public int Limit { get; } = limit;

  public int WindowMinutes { get; } = windowMinutes;
}
