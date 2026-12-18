using App.StartUp.Registry;
using App.StartUp.Services.Auth;

namespace App.Modules.Pii;

// Who is looking, for code that runs inside a request but outside the response
// filter (e.g. deciding whether to sign a download link at all). Same rule as
// PiiMaskingFilter: owner or the machine caller see real values.
public interface IPiiViewer
{
  bool SeesRaw(string? subjectUserId);
}

public class PiiViewer(IHttpContextAccessor http, IAuthHelper auth) : IPiiViewer
{
  public bool SeesRaw(string? subjectUserId)
  {
    var context = http.HttpContext;
    // no request (background work): not a staff view
    if (context is null)
      return true;
    var user = context.User;
    if (auth.FieldToScope(user, AuthRoles.Field).Contains(AuthRoles.Tin))
      return true;
    return PiiMasking.SeesRaw(user.Identity?.Name, subjectUserId);
  }
}
