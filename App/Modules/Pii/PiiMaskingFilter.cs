using App.StartUp.Registry;
using App.StartUp.Services.Auth;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace App.Modules.Pii;

// Server-side PII masking for EVERY endpoint, in one place. After an action
// has produced its response, any known personal-data shape is masked unless
// the caller is the data's owner or the machine caller class (tin), which
// needs real values to buy tickets. Because it works on the response type,
// not on each action, a new endpoint that returns one of these shapes is
// masked without anyone remembering to do it.
public class PiiMaskingFilter(IAuthHelper auth) : IResultFilter
{
  public void OnResultExecuting(ResultExecutingContext context)
  {
    if (context.Result is not ObjectResult { Value: { } value } result)
      return;

    var user = context.HttpContext.User;
    // machine endpoints are unchanged: tin keeps getting the real values
    if (auth.FieldToScope(user, AuthRoles.Field).Contains(AuthRoles.Tin))
      return;

    var viewer = user.Identity?.Name;
    result.Value = PiiMasking.Apply(value, viewer, SubjectHint(context));
  }

  public void OnResultExecuted(ResultExecutedContext context) { }

  // for rows that carry no user id (withdrawals): the userId the request was
  // scoped to, if any
  private static string? SubjectHint(ResultExecutingContext context)
  {
    if (context.RouteData.Values.TryGetValue("userId", out var route) && route is string r)
      return r;
    var query = context.HttpContext.Request.Query["userId"].FirstOrDefault();
    return string.IsNullOrEmpty(query) ? null : query;
  }
}
