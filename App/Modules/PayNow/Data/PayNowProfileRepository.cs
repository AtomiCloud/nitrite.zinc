using App.StartUp.Database;
using CSharp_Result;
using Domain.Exceptions;
using Domain.PayNow;
using EntityFramework.Exceptions.Common;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace App.Modules.PayNow.Data;

public class PayNowProfileRepository(MainDbContext db, TimeProvider clock, ILogger<PayNowProfileRepository> logger)
  : IPayNowProfileRepository
{
  public async Task<Result<PayNowProfile?>> Get(string userId)
  {
    try
    {
      var row = await db.PayNowProfiles.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == userId);
      return row?.ToDomain();
    }
    catch (Exception e)
    {
      // never log the profile (name / phone), only that it failed
      logger.LogError(e, "Failed retrieving the PayNow profile");
      return e;
    }
  }

  public async Task<Result<PayNowProfile>> Upsert(string userId, string legalName, string phone)
  {
    try
    {
      // Postgres keeps microseconds: return exactly what a later read will show
      var utc = clock.GetUtcNow().UtcDateTime;
      var now = new DateTime(utc.Ticks - utc.Ticks % 10, DateTimeKind.Utc);
      // one atomic statement: two concurrent saves can never both insert (a PK clash) or interleave
      // into a half-old, half-new row
      await db.Database.ExecuteSqlInterpolatedAsync(
        $"""
        INSERT INTO user_paynow_profiles (user_id, legal_name, phone, updated_at)
        VALUES ({userId}, {legalName}, {phone}, {now})
        ON CONFLICT (user_id) DO UPDATE
          SET legal_name = EXCLUDED.legal_name, phone = EXCLUDED.phone, updated_at = EXCLUDED.updated_at
        """
      );
      return new PayNowProfile
      {
        UserId = userId,
        LegalName = legalName,
        Phone = phone,
        UpdatedAt = now,
      };
    }
    // a signed-in user zinc has not created yet (POST User) has no row to hang a profile on
    catch (Exception e) when (IsMissingUser(e))
    {
      return new NotFoundException("User Not Found", typeof(PayNowProfile), userId);
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed saving the PayNow profile");
      return e;
    }
  }

  private static bool IsMissingUser(Exception e) =>
    e is ReferenceConstraintException
    || e is PostgresException { SqlState: PostgresErrorCodes.ForeignKeyViolation }
    || e.InnerException is PostgresException { SqlState: PostgresErrorCodes.ForeignKeyViolation };

  public async Task<Result<Unit>> Delete(string userId)
  {
    try
    {
      await db.PayNowProfiles.Where(x => x.UserId == userId).ExecuteDeleteAsync();
      return new Unit();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed deleting the PayNow profile");
      return e;
    }
  }
}

public static class PayNowProfileMapper
{
  public static PayNowProfile ToDomain(this PayNowProfileData d) =>
    new()
    {
      UserId = d.UserId,
      LegalName = d.LegalName,
      Phone = d.Phone,
      UpdatedAt = DateTime.SpecifyKind(d.UpdatedAt, DateTimeKind.Utc),
    };
}
