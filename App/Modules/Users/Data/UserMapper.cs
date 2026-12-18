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
      EmailSnapshotAt = principal.EmailSnapshotAt,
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
      EmailSnapshotAt = record.EmailSnapshotAt,
      Roles = record.Roles,
      ExtraRoles = record.ExtraRoles,
      EmailNotifications = record.EmailNotifications,
      MarketingConsent = record.MarketingConsent,
      MarketingConsentAt = record.MarketingConsentAt,
    };

  public static UserData Update(this UserData data, UserRecord record)
  {
    data.Username = record.Username;
    // The email pair (Email, EmailVerified, EmailSnapshotAt) is deliberately NOT copied here: it is
    // written by UserRepository.Update under the row lock, in the same transaction as the rest of
    // the sync (snapshot ordering and iat rules live there, not in this blind copy).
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
