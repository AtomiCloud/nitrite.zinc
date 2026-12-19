using App.Modules.Common;
using App.Modules.Wallets.API.V1;
using App.Utility;
using Domain.PayNow;
using Domain.Pii;
using Domain.User;

namespace App.Modules.Users.API.V1;

public static class UserMapper
{
  // RES
  public static UserPrincipalRes ToRes(this UserPrincipal userPrincipal) =>
    new(userPrincipal.Id, userPrincipal.Record.Username, userPrincipal.Record.Email,
      userPrincipal.Record.EmailVerified, userPrincipal.Record.Roles,
      userPrincipal.Record.ExtraRoles, userPrincipal.Record.EmailNotifications,
      userPrincipal.Record.MarketingConsent, userPrincipal.Record.MarketingConsentAt);

  public static UserRes ToRes(this User user) => new(user.Principal.ToRes(), user.Wallet.ToRes());

  public static PartnerUserRes ToRes(this PartnerUser user) =>
    new(user.Id, user.Username, user.Email);

  // the owner sees the stored (normalised) values; staff a masked view that says so
  public static PayNowProfileRes ToRes(this PayNowProfile p, bool masked) =>
    masked
      ? new(PiiMask.PayNowName(p.LegalName), PiiMask.PayNowPhone(p.Phone), p.UpdatedAt, true)
      : new(p.LegalName, p.Phone, p.UpdatedAt, false);

  public static UserWipeRes ToRes(this UserWipe wipe) => new(wipe.Id, wipe.WipedAt);

  public static PartnerPnlRowRes ToRes(this PartnerPnlRow row) =>
    new(
      row.Month,
      row.Bookings,
      row.Collected,
      row.KtmbCost,
      row.Deposits,
      row.WithdrawalGross,
      row.WithdrawalFeeIncome,
      row.BoostCount,
      row.BoostAmount,
      row.DistinctPassengers
    );

  // REQ
  public static UserRecord ToRecord(this CreateUserReq req, UserToken token) =>
    new()
    {
      Username = req.Username,
      Email = token.Email,
      EmailVerified = token.EmailVerified,
      EmailSnapshotAt = token.EmailSnapshotAt,
      Roles = token.Roles,
      // opt-in: absent/null means NOT consented; the stamp is the decision time
      MarketingConsent = req.MarketingConsent ?? false,
      MarketingConsentAt = req.MarketingConsent == true ? DateTime.UtcNow : null,
    };

  public static UserRecord ToRecord(this UpdateUserReq req, UserToken token) =>
    new()
    {
      Username = req.Username,
      Email = token.Email,
      EmailVerified = token.EmailVerified,
      EmailSnapshotAt = token.EmailSnapshotAt,
      Roles = token.Roles,
    };

  public static UserSearch ToDomain(this SearchUserQuery query) =>
    new()
    {
      Id = query.Id,
      Username = query.Username,
      Email = query.Email,
      Limit = query.Limit ?? 20,
      Skip = query.Skip ?? 0,
    };

  public static PartnerPnlQuery ToDomain(this PartnerPnlQueryReq query) =>
    new() { After = query.After?.ToDate(), Before = query.Before?.ToDate() };
}
