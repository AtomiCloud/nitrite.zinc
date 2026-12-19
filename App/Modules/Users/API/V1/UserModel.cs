using App.Modules.Wallets.API.V1;

namespace App.Modules.Users.API.V1;

public record SearchUserQuery(string? Id, string? Username, string? Email, int? Limit, int? Skip);

// REQ
public record CreateUserReq(string Username, string? IdToken, string? AccessToken, bool? MarketingConsent = null);

public record UpdateUserReq(string Username, string? IdToken, string? AccessToken);

// inclusive SGT source-event dates (dd-MM-yyyy); null = unbounded
public record PartnerPnlQueryReq(string? After, string? Before);

// RESP
public record UserExistRes(bool Exists);

// PDPA account wipe receipt — the PINNED wire contract argon builds against:
// { "id": ..., "wipedAt": ISO timestamp }
public record UserWipeRes(string Id, DateTime WipedAt);

public record PartnerUserRes(string Id, string Username, string Email);

// Bookings is the full ticket count; BoostCount counts every consumed boost,
// including FREE boosts whose null fee contributes 0 to BoostAmount.
// DistinctPassengers is appended as an additive reselling-signal wire field.
public record PartnerPnlRowRes(
  string Month,
  int Bookings,
  decimal Collected,
  decimal KtmbCost,
  decimal Deposits,
  decimal WithdrawalGross,
  decimal WithdrawalFeeIncome,
  int BoostCount,
  decimal BoostAmount,
  int DistinctPassengers
);

// ExtraRoles: admin-managed roles for discount/pricing targeting — distinct
// from Roles (which mirror the Logto JWT and are overwritten by the token
// sync); never used for authorization
public record UserPrincipalRes(
  string Id,
  string Username,
  string? Email,
  bool? EmailVerified,
  string[]? Roles,
  string[] ExtraRoles,
  // booking-email opt-out (default true); the ticket-bought email is always sent
  bool EmailNotifications,
  // opt-in (default false) marketing about OTHER products by DurianCloud and
  // its network; separate from Terms and from EmailNotifications
  bool MarketingConsent,
  // UTC time MarketingConsent last changed; null = never decided
  DateTime? MarketingConsentAt
);

public record SetEmailNotificationsReq(bool Enabled);

public record SetMarketingConsentReq(bool Enabled);

public record UserRes(UserPrincipalRes Principal, WalletPrincipalRes Wallet);

// PayNow payout profile — the PINNED wire contract argon builds against.
// PUT body: { legalName, phone }. Response: { legalName, phone, updatedAt, masked }.
// The owner gets the real values (masked=false); staff only a masked view (masked=true).
public record SetPayNowProfileReq(string LegalName, string Phone);

public record PayNowProfileRes(string LegalName, string Phone, DateTime UpdatedAt, bool Masked);
