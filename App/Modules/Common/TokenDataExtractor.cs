using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using App.Error.V1;
using App.StartUp.Options.Auth;
using App.StartUp.Registry;
using App.Utility;
using CSharp_Result;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace App.Modules.Common;

/// <summary>
/// Extracts user data from client-submitted ID / access tokens. Submitted tokens are never
/// trusted on parse alone: signature (issuer JWKS), exact issuer, audience and lifetime are
/// always enforced, and their subject must equal the authenticated bearer subject. Roles are
/// only sourced from a verified access token or the already-authenticated bearer.
/// </summary>
public class TokenDataExtractor(
  IOptionsMonitor<AuthOption> authOption,
  IOptionsMonitor<JwtBearerOptions> jwtBearerOptions,
  IHttpContextAccessor httpContextAccessor,
  ILogger<TokenDataExtractor> logger
) : ITokenDataExtractor
{
  private static readonly string[] RoleClaimTypes =
  [
    ClaimTypes.Role,
    "role",
    "roles",
    AuthRoles.Field,
  ];

  public async Task<Result<UserToken>> ExtractFromToken(string? idToken, string? accessToken)
  {
    var hasId = !string.IsNullOrWhiteSpace(idToken);
    var hasAccess = !string.IsNullOrWhiteSpace(accessToken);
    var settings = authOption.CurrentValue.Settings;
    var principal = httpContextAccessor.HttpContext?.User;
    var bearerSub = principal?.Identity?.Name;
    if (settings == null || principal?.Identity?.IsAuthenticated != true || string.IsNullOrEmpty(bearerSub))
    {
      logger.LogWarning("Token sync rejected: no authenticated bearer or auth not configured");
      return Reject();
    }

    var bearerRoles = RolesOf(principal.Claims.Where(c => c.Issuer == settings.Issuer));
    if (!hasId && !hasAccess)
      return new UserToken(null, null, bearerRoles);

    try
    {
      var manager = jwtBearerOptions.Get(JwtBearerDefaults.AuthenticationScheme).ConfigurationManager;
      if (manager == null)
      {
        logger.LogWarning("Token sync rejected: issuer signing keys unavailable");
        return Reject();
      }

      string? email = null;
      bool? emailVerified = null;
      DateTime? emailSnapshotAt = null;

      if (hasId)
      {
        if (string.IsNullOrWhiteSpace(settings.UserAudience))
        {
          logger.LogWarning("Token sync rejected: Auth.Settings.UserAudience is not configured");
          return Reject();
        }
        var id = await Validate(idToken!, settings, settings.UserAudience, manager);
        if (id == null || !string.Equals(id.Subject, bearerSub, StringComparison.Ordinal))
        {
          logger.LogWarning("Token sync rejected: ID token failed validation or subject mismatch");
          return Reject();
        }

        // iat orders snapshots (an older still-valid token must not roll a newer one back). A token with
        // a missing/invalid iat cannot be ordered, so it is NO snapshot at all: the stored email is kept.
        // (Never default to the epoch: that would make every such token an equal-oldest snapshot.)
        if (id.IssuedAt > DateTime.UnixEpoch)
        {
          emailSnapshotAt = DateTime.SpecifyKind(id.IssuedAt, DateTimeKind.Utc);
          email = id.Claims.FirstOrDefault(c => c.Type == "email" || c.Type == ClaimTypes.Email)?.Value;
          var ev = id.Claims.FirstOrDefault(c => c.Type == "email_verified")?.Value;
          emailVerified = ev != null && bool.TryParse(ev, out var verified) ? verified : null;
        }
        else
          logger.LogWarning("ID token has no usable iat: its email claims are ignored, the stored email is kept");
      }

      if (hasAccess)
      {
        var access = await Validate(accessToken!, settings, settings.Audience, manager);
        if (access == null || !string.Equals(access.Subject, bearerSub, StringComparison.Ordinal))
        {
          logger.LogWarning("Token sync rejected: access token failed validation or subject mismatch");
          return Reject();
        }
      }
      // Roles always come from the current authenticated bearer, never the body token
      // (an older same-sub token may carry stale roles).
      var roles = bearerRoles;

      // An explicit empty roles array is a synchronized empty assignment (regular user).
      logger.LogInformation(
        "Extracted validated token data: Email={HasEmail}, EmailVerified={EmailVerified}, Roles={RoleCount}",
        !string.IsNullOrEmpty(email),
        emailVerified,
        roles.Length
      );
      return new UserToken(email, emailVerified, roles, emailSnapshotAt);
    }
    catch (Exception ex)
    {
      // Never log the exception message/body: it can echo attacker-controlled token content.
      logger.LogWarning("Token sync rejected: validation error ({ExceptionType})", ex.GetType().Name);
      return Reject();
    }
  }

  private static Result<UserToken> Reject() =>
    new Unauthenticated("Submitted tokens are invalid").ToException();

  private static string[] RolesOf(IEnumerable<Claim> claims) =>
    claims.Where(c => RoleClaimTypes.Contains(c.Type)).Select(c => c.Value).ToArray();

  private static async Task<JwtSecurityToken?> Validate(
    string token,
    AuthSettingsOption settings,
    string audience,
    IConfigurationManager<OpenIdConnectConfiguration> manager
  )
  {
    var config = await manager.GetConfigurationAsync(CancellationToken.None);
    var parameters = new TokenValidationParameters
    {
      ValidateIssuer = true,
      ValidIssuer = settings.Issuer,
      IssuerValidator = (value, _, _) => string.Equals(value, settings.Issuer, StringComparison.Ordinal)
        ? value
        : throw new SecurityTokenInvalidIssuerException("Issuer mismatch"),
      ValidateAudience = true,
      ValidAudience = audience,
      IgnoreTrailingSlashWhenValidatingAudience = false,
      ValidateLifetime = true,
      RequireExpirationTime = true,
      RequireSignedTokens = true,
      ValidateIssuerSigningKey = true,
      IssuerSigningKeys = config?.SigningKeys,
      ClockSkew = TimeSpan.FromSeconds(settings.TokenValidation.ClockSkew),
    };
    var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
    for (var attempt = 0; ; attempt++)
    {
      try
      {
        handler.ValidateToken(token, parameters, out var validated);
        return validated as JwtSecurityToken;
      }
      catch (Exception e) when (attempt == 0 && e is SecurityTokenSignatureKeyNotFoundException or SecurityTokenInvalidSignatureException)
      {
        // Possible JWKS rotation: ask the shared manager to refresh (it throttles this
        // itself via RefreshInterval) and retry exactly once with the new keys.
        manager.RequestRefresh();
        config = await manager.GetConfigurationAsync(CancellationToken.None);
        parameters.IssuerSigningKeys = config?.SigningKeys;
      }
      catch (Exception)
      {
        return null;
      }
    }
  }
}
