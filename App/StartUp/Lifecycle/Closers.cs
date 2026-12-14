namespace App.StartUp.Lifecycle;

public static class Closers
{
  // Runs EVERY independent closer in order, whatever happens to the earlier ones,
  // and reports all incomplete work together (cache-and-drain.md §2: close the DB
  // pool, close the cache client, exit; one failing closer never skips the rest).
  public static async Task RunAll(params Func<Task>[] closers)
  {
    var problems = new List<Exception>();
    foreach (var close in closers)
    {
      try
      {
        await close();
      }
      catch (Exception e)
      {
        problems.Add(e);
      }
    }
    if (problems.Count > 0)
      throw new AggregateException("one or more closers were incomplete", problems);
  }
}
