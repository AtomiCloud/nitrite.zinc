using App.Modules.Wallets.Data;
using Domain.User;

namespace App.Modules.Users.Data;

public static class UserMapper
{
  public static UserRecord ToRecord(this UserData principal) =>
    new()
    {
      Username = principal.Username,
      Email = principal.Email,
      EmailVerified = principal.EmailVerified,
      Roles = principal.Roles,
      ExtraRoles = principal.ExtraRoles,
      EmailNotifications = principal.EmailNotifications,
      MarketingConsent = principal.MarketingConsent,
      MarketingConsentAt = principal.MarketingConsentAt,
    };

  public static UserPrincipal ToPrincipal(this UserData data) =>
    new()
    {
      Id = data.Id,
      Record = data.ToRecord(),
      WipedAt = data.WipedAt,
      WipedById = data.WipedById,
    };

  public static User ToDomain(this UserData data) =>
    new()
    {
      Principal = data.ToPrincipal(),
      Wallet =
        data.Wallet?.ToPrincipal()
        ?? throw new ApplicationException("Inconsistent Data State: User exist without wallet."),
    };

  public static UserData ToData(this UserRecord record) =>
    new()
    {
      Username = record.Username,
      Email = record.Email,
      EmailVerified = record.EmailVerified,
      Roles = record.Roles,
      ExtraRoles = record.ExtraRoles,
      EmailNotifications = record.EmailNotifications,
      MarketingConsent = record.MarketingConsent,
      MarketingConsentAt = record.MarketingConsentAt,
    };

  public static UserData Update(this UserData data, UserRecord record)
  {
    data.Username = record.Username;
    // The token sync sends no ID token when the frontend's is stale (argon
    // syncBody), so the record then carries NO email information at all: keep
    // the stored address. Blanking it would stop every booking/ticket email
    // (only verified addresses are mailed) until the next fresh sign-in.
    // An ID token with an email (new or changed) always overwrites.
    if (record.Email is not null || record.EmailVerified is not null)
    {
      data.Email = record.Email;
      data.EmailVerified = record.EmailVerified;
    }
    data.Roles = record.Roles;
    // ExtraRoles is deliberately NOT copied: the frontend token sync drives
    // Update with a record built from the JWT (which knows nothing about
    // admin-granted roles) — copying it here would silently wipe them
    // EmailNotifications is likewise never copied: the token sync knows
    // nothing about it and would reset a user's opt-out to the default
    // MarketingConsent/MarketingConsentAt likewise: consent is never inferred
    // from a token sync, only written by registration and the dedicated flow
    return data;
  }
}
