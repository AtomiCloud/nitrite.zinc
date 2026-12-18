using App.StartUp.Database;
using CSharp_Result;
using Domain.Pii;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Pii.Data;

// Reads ONLY the username column: the reveal door compares against it and
// nothing else about the user is loaded to do so.
public class PiiSubjectLookup(MainDbContext db) : IPiiSubjectLookup
{
  public async Task<Result<string?>> UsernameOf(string userId)
  {
    try
    {
      // an id that is not even well formed cannot exist; no query for pasted text
      if (!PiiSubject.IsWellFormed(userId))
        return (string?)null;
      return await db.Users.AsNoTracking().Where(x => x.Id == userId).Select(x => x.Username).FirstOrDefaultAsync();
    }
    catch (Exception e)
    {
      return e;
    }
  }
}
