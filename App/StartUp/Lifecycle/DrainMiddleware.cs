namespace App.StartUp.Lifecycle;

public static class DrainMiddleware
{
  // While draining, tell every keep-alive client to leave (`Connection: close`).
  public static IApplicationBuilder UseDrain(this IApplicationBuilder app)
  {
    return app.Use(
      (c, n) =>
      {
        var state = c.RequestServices.GetRequiredService<DrainState>();
        if (state.Draining)
          c.Response.Headers.Connection = "close";
        return n();
      }
    );
  }

  public static IEndpointRouteBuilder MapHealth(this IEndpointRouteBuilder app)
  {
    app.MapGet("/health/live", () => Results.Ok());
    app.MapGet(
      "/health/ready",
      (DrainState state) => state.Draining ? Results.StatusCode(503) : Results.Ok()
    );
    return app;
  }
}
