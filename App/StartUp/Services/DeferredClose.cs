namespace App.StartUp.Services;

public enum CloseOutcome
{
  // closed now, or there was nothing open (the connect itself failed)
  Closed,

  // still opening when the wait ran out: it will be closed the moment it opens, but
  // THIS close is incomplete and the caller must report it
  Deferred,
}

// Closes a client that may still be opening. A disposal failure propagates to the
// caller (never swallowed); a client still opening at the deadline is closed the
// moment it opens and reported as Deferred so the drain is not declared complete.
public static class DeferredClose
{
  public static async Task<CloseOutcome> Close(Task<IAsyncDisposable> opening, TimeSpan wait)
  {
    IAsyncDisposable client;
    try
    {
      client = await opening.WaitAsync(wait);
    }
    catch (TimeoutException)
    {
      _ = opening.ContinueWith(
        t => t.Result.DisposeAsync().AsTask(),
        CancellationToken.None,
        TaskContinuationOptions.OnlyOnRanToCompletion,
        TaskScheduler.Default
      );
      return CloseOutcome.Deferred;
    }
    catch (Exception)
    {
      return CloseOutcome.Closed; // the connect failed: nothing is open
    }

    await client.DisposeAsync(); // a failure here propagates
    return CloseOutcome.Closed;
  }
}
