namespace App.StartUp.Options;

// environments §0.7 C5: external effects depend on the serving coordinate.
// Only a serving landscape may attach live providers or notify arbitrary
// recipients; every other landscape stays on sandbox/fixtures and allowlists.
public static class LandscapePolicy
{
  public static readonly string[] Local = ["local", "lapras", "tauros"];

  public static readonly string[] Serving = ["raichu"];

  public static bool IsLocal(string landscape) =>
    Local.Contains(landscape, StringComparer.OrdinalIgnoreCase);

  public static bool IsServing(string landscape) =>
    Serving.Contains(landscape, StringComparer.OrdinalIgnoreCase);
}
