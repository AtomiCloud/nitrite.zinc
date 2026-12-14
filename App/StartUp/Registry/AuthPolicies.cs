namespace App.StartUp.Registry;

public class AuthPolicies
{
  public const string OnlyAdmin = "OnlyAdmin";

  public const string AdminOrTin = "AdminOrTin";

  // machine caller class only (M2M role "tin"); a user token is rejected
  public const string OnlyTin = "OnlyTin";
}

public class AuthRoles
{
  public const string Field = "roles";
  public const string Admin = "admin";
  public const string Tin = "tin";

  // unlocks full analysis/P&L history; admins without it are clamped to
  // RangeClamp.NonOwnerFloor onward (matched case-insensitively)
  public const string Owner = "owner";
}
