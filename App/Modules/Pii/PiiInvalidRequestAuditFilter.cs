using Domain.Pii;
using Microsoft.AspNetCore.Mvc.Filters;

namespace App.Modules.Pii;

// Runs BEFORE the automatic 400 for an invalid model (its order is lower than
// ApiBehavior's ModelStateInvalidFilter, -2000): a malformed body or a missing
// field sent by an authenticated admin to a PII door still leaves a counted audit
// row. It never changes the response and never throws.
// `kind` is the scoped door being protected (booking access, or ticket repair).
public class PiiInvalidRequestAuditFilter(
  PiiAccessKind kind,
  IServiceProvider services,
  ILogger<PiiInvalidRequestAuditFilter> logger
) : IAsyncActionFilter
{
  public const int FilterOrder = -3000;

  public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
  {
    if (!context.ModelState.IsValid && context.HttpContext.User.Identity?.Name is { Length: > 0 } actor)
    {
      try
      {
        var ip = context.HttpContext.Connection.RemoteIpAddress;
        if (ip is { IsIPv4MappedToIPv6: true })
          ip = ip.MapToIPv4();
        var route = context.RouteData.Values;
        if (route.TryGetValue("userId", out var user) && user is string userId)
        {
          var service = (IPiiRevealService?)services.GetService(typeof(IPiiRevealService));
          if (service != null)
          {
            var rejected = await service.RecordRejected(actor, userId, ip?.ToString());
            // past the limit a malformed request is throttled like any other attempt
            if (rejected.FailureOrDefault() is Domain.Exceptions.PiiRevealRateLimitedException limited
                && context.Controller is App.Modules.Common.AtomiControllerBase controller)
            {
              context.Result = controller.RateLimited(limited);
              return;
            }
          }
        }
        else
        {
          var scoped = (IPiiScopedAccessService?)services.GetService(typeof(IPiiScopedAccessService));
          Guid? booking = route.TryGetValue("id", out var id) && Guid.TryParse(id?.ToString(), out var g) ? g : null;
          if (scoped != null)
            await scoped.RecordRejected(actor, booking, ip?.ToString(), kind);
        }
      }
      catch (Exception e)
      {
        logger.LogError("Could not audit an invalid PII request ({Type})", e.GetType().Name);
      }
    }
    await next();
  }
}
