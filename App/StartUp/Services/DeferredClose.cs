namespace App.StartUp.Services;

// Closes a client that may still be opening. If it opens within `wait` it is
// closed asynchronously now; otherwise it is closed the moment it finishes
// opening, so a connection still in flight at shutdown is never leaked.
public static class DeferredClose
{
  public static async Task Close(Task<IAsyncDisposable> opening, TimeSpan wait)
  {
    try
    {
      var client = await opening.WaitAsync(wait);
      await client.DisposeAsync();
    }
    catch (TimeoutException)
    {
      _ = opening.ContinueWith(
        t => t.Result.DisposeAsync().AsTask(),
        CancellationToken.None,
        TaskContinuationOptions.OnlyOnRanToCompletion,
        TaskScheduler.Default
      );
    }
    catch (Exception)
    {
      // the connect itself failed: nothing is open, nothing to close
    }
  }
}
