namespace App.StartUp.Services;

// Owns a lazily-connected client through acquisition, swap and shutdown. The
// client is STARTED and captured under the same lock that records its ownership,
// so a swap or shutdown can never miss a client that is about to start: a client
// either is owned (and so closed or retired) or never started.
public sealed class ClientOwner<T>(Func<Task<T>> connect, TimeSpan retireGrace)
  where T : class, IAsyncDisposable
{
  private readonly object gate = new();
  private readonly List<Task<Exception?>> retired = [];
  private Task<T>? current;
  private bool closed;

  public bool Closed
  {
    get
    {
      lock (this.gate)
        return this.closed;
    }
  }

  // the current client, started on first use, atomically with ownership
  public Task<T> Acquire()
  {
    lock (this.gate)
    {
      if (this.closed)
        throw new ObjectDisposedException(nameof(ClientOwner<T>));
      return this.current ??= connect();
    }
  }

  // throw the current client away; the next Acquire starts a fresh one
  public void Replace()
  {
    lock (this.gate)
    {
      if (this.closed)
        return;
      var old = this.current;
      this.current = null;
      if (old is not null)
        this.retired.Add(this.Retire(old));
    }
  }

  private async Task<Exception?> Retire(Task<T> old)
  {
    try
    {
      await Task.Delay(retireGrace); // let in-flight calls on the old client finish
      var client = await old;
      await client.DisposeAsync();
      return null;
    }
    catch (Exception e) when (old.IsFaulted)
    {
      _ = e;
      return null; // the connect itself failed: nothing was opened
    }
    catch (Exception e)
    {
      return e;
    }
  }

  // closes every client this owner ever started; throws if any close was
  // incomplete or failed (so the drain reports it)
  public async Task CloseAsync(TimeSpan retiredWait, TimeSpan currentWait)
  {
    Task<T>? now;
    Task<Exception?>[] swapped;
    lock (this.gate)
    {
      if (this.closed)
        return;
      this.closed = true;
      now = this.current;
      this.current = null;
      swapped = [.. this.retired];
    }

    var problems = new List<Exception>();
    try
    {
      foreach (var failure in await Task.WhenAll(swapped).WaitAsync(retiredWait))
        if (failure is not null)
          problems.Add(failure);
    }
    catch (TimeoutException)
    {
      problems.Add(new TimeoutException("a replaced client was still closing at shutdown"));
    }

    if (now is not null)
    {
      try
      {
        var widened = Widen(now);
        if (await DeferredClose.Close(widened, currentWait) == CloseOutcome.Deferred)
          problems.Add(new TimeoutException("a client was still opening at shutdown; closed when it opens"));
      }
      catch (Exception e)
      {
        problems.Add(e);
      }
    }

    if (problems.Count > 0)
      throw new AggregateException("client close incomplete", problems);
  }

  private static async Task<IAsyncDisposable> Widen(Task<T> t) => await t;
}
