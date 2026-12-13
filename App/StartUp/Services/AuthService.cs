using System.Security.Claims;
using App.StartUp.Options.Auth;
using App.StartUp.Services.Auth;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.IdentityModel.Tokens;

namespace App.StartUp.Services;

public static class AuthService
{
  public static JwtBearerOptions ConfigureJwtBearerOptions(this JwtBearerOptions options, AuthOption o)
  {
    var s = o.Settings ?? throw new ApplicationException("Auth settings are required");
    if (!Uri.TryCreate(s.Issuer, UriKind.Absolute, out var issuer)
      || (issuer.Scheme != Uri.UriSchemeHttps
        && (issuer.Scheme != Uri.UriSchemeHttp || s.RequireHttpsMetadata)))
      throw new ApplicationException("Auth issuer must use HTTPS (HTTP is allowed only for local development)");
    if (string.IsNullOrWhiteSpace(s.Audience))
      throw new ApplicationException("Auth audience must be the Logto API resource indicator");

    // Logto publishes discovery and rotating JWKS beneath its /oidc issuer.
    options.Authority = s.Issuer;
    options.Audience = s.Audience;
    options.RequireHttpsMetadata = s.RequireHttpsMetadata;
    // Preserve the controller contract: Identity.Name is sub and roles are mapped
    // to ClaimTypes.Role. Scopes never grant a role implicitly.
    options.MapInboundClaims = true;
    var validation = s.TokenValidation;
    options.TokenValidationParameters = new TokenValidationParameters
    {
      ValidIssuer = s.Issuer,
      ValidAudience = s.Audience,
      // Discovery supplies signing keys, never additional trusted issuers.
      IssuerValidator = (value, _, _) => string.Equals(value, s.Issuer, StringComparison.Ordinal)
        ? value
        : throw new SecurityTokenInvalidIssuerException("Token issuer does not match the configured Logto issuer"),
      IgnoreTrailingSlashWhenValidatingAudience = false,
      NameClaimType = ClaimTypes.NameIdentifier,
      RoleClaimType = ClaimTypes.Role,
      ValidateIssuer = validation.ValidateIssuer,
      ValidateAudience = validation.ValidateAudience,
      ValidateIssuerSigningKey = validation.ValidateIssuerSigningKey,
      ValidateLifetime = validation.ValidateLifetime,
      ClockSkew = TimeSpan.FromSeconds(validation.ClockSkew),
    };
    return options;
  }

  public static WebApplication UseAuthService(this WebApplication app)
  {
    app.UseAuthentication();
    app.UseAuthorization();
    return app;
  }

  public static IServiceCollection AddAuthService(this IServiceCollection services, AuthOption o)
  {
    if (o.Settings is null)
      throw new ApplicationException("Auth is enabled but settings are missing");

    services
      .AddSingleton<IAuthorizationHandler, HasAnyHandler>()
      .AutoTrace<IAuthorizationHandler>();

    services
      .AddSingleton<IAuthorizationHandler, HasAllHandler>()
      .AutoTrace<IAuthorizationHandler>();

    services.AddSingleton<IAuthHelper, AuthHelper>().AutoTrace<IAuthHelper>();

    var s = o.Settings!;
    services
      .AddAuthentication(options =>
      {
        options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
        options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
      })
      .AddJwtBearer(options => options.ConfigureJwtBearerOptions(o));

    var p = s.Policies ?? [];

    services
      .AddAuthorization(opt =>
      {
        foreach (var (k, v) in p)
        {
          opt.AddPolicy(
            k,
            pb =>
            {
              switch (v)
              {
                case { Type: "Any" }:
                  pb.Requirements.AddAnyScope(s.Issuer, v.Field, v.Target);
                  break;
                case { Type: "All" }:
                  pb.Requirements.AddAllScope(s.Issuer, v.Field, v.Target);
                  break;
                default:
                  throw new ApplicationException($"Auth Policy Type is not supported: {v.Type}");
              }
            }
          );
        }
      })
      .AddSingleton<IAuthorizationMiddlewareResultHandler, AuthorizationResultTransformer>();

    return services;
  }
}
