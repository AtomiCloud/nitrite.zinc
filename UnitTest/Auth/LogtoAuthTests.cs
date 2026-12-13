using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using App.StartUp.Options.Auth;
using App.StartUp.Services;
using App.StartUp.Services.Auth;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace UnitTest.Auth;

public class LogtoAuthTests
{
  private const string Issuer = "http://localhost:3001/oidc";
  private const string Audience = "https://api.snatcherseal.local";
  private static readonly SymmetricSecurityKey SigningKey = new(
    Encoding.UTF8.GetBytes("local-unit-test-signing-material-at-least-32-bytes")
  );

  private static AuthOption Config() => new()
  {
    Enabled = true,
    Settings = new AuthSettingsOption
    {
      Issuer = Issuer,
      Audience = Audience,
      RequireHttpsMetadata = false,
    },
  };

  private static string Token(
    string[] roles,
    string audience = Audience,
    string issuer = Issuer,
    bool expired = false
  )
  {
    var now = DateTime.UtcNow;
    var jwt = new JwtSecurityToken(
      issuer,
      audience,
      [new Claim("sub", "logto-subject"), new Claim("scope", "admin tin"), ..roles.Select(role => new Claim("roles", role))],
      now.AddHours(-1),
      expired ? now.AddMinutes(-1) : now.AddMinutes(5),
      new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256)
    );
    return new JwtSecurityTokenHandler().WriteToken(jwt);
  }

  private static ClaimsPrincipal Validate(string token)
  {
    var options = new JwtBearerOptions().ConfigureJwtBearerOptions(Config());
    options.TokenValidationParameters.IssuerSigningKey = SigningKey;
    return new JwtSecurityTokenHandler { MapInboundClaims = options.MapInboundClaims }
      .ValidateToken(token, options.TokenValidationParameters, out _);
  }

  [Fact]
  public void Discovery_uses_logto_oidc_issuer_and_enforces_resource_audience()
  {
    var options = new JwtBearerOptions().ConfigureJwtBearerOptions(Config());
    options.Authority.Should().Be(Issuer);
    options.RequireHttpsMetadata.Should().BeFalse();
    options.TokenValidationParameters.ValidateAudience.Should().BeTrue();
    options.TokenValidationParameters.ValidAudience.Should().Be(Audience);
    options.TokenValidationParameters.ValidateIssuer.Should().BeTrue();
    options.TokenValidationParameters.ValidateLifetime.Should().BeTrue();
    options.TokenValidationParameters.ValidateIssuerSigningKey.Should().BeTrue();
  }

  [Theory]
  [InlineData("tin")]
  [InlineData("admin")]
  [InlineData("owner")]
  [InlineData("vip")]
  [InlineData("partner")]
  public void Roles_array_preserves_each_role_and_subject(string role)
  {
    var user = Validate(Token([role]));
    var helper = new AuthHelper(new Monitor(Config()), NullLogger<IAuthHelper>.Instance);
    user.Identity!.Name.Should().Be("logto-subject");
    user.IsInRole(role).Should().BeTrue();
    helper.FieldToScope(user, "roles").Should().Equal(role);
    helper.HasAll(user, "roles", role).Should().BeTrue();
    helper.HasAny(user, "roles", "missing", role).Should().BeTrue();
  }

  [Fact]
  public async Task Tin_role_passes_robot_policy_but_not_admin_policy()
  {
    var user = Validate(Token(["tin"]));
    var any = new HasAnyRequirement(Issuer, "roles", ["admin", "tin"]);
    var all = new HasAllRequirement(Issuer, "roles", ["admin"]);
    var anyContext = new AuthorizationHandlerContext([any], user, null);
    var allContext = new AuthorizationHandlerContext([all], user, null);
    var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
    await new HasAnyHandler(NullLogger<AuthorizationHandler<HasAnyRequirement>>.Instance, accessor)
      .HandleAsync(anyContext);
    await new HasAllHandler(NullLogger<AuthorizationHandler<HasAllRequirement>>.Instance, accessor)
      .HandleAsync(allContext);
    anyContext.HasSucceeded.Should().BeTrue();
    allContext.HasSucceeded.Should().BeFalse();
  }

  [Fact]
  public void OAuth_scopes_do_not_grant_roles_and_untrusted_claim_issuers_are_ignored()
  {
    var helper = new AuthHelper(new Monitor(Config()), NullLogger<IAuthHelper>.Instance);
    helper.HasAny(Validate(Token([])), "roles", "admin", "tin").Should().BeFalse();
    var forged = new ClaimsPrincipal(new ClaimsIdentity(
      [new Claim(ClaimTypes.Role, "admin", ClaimValueTypes.String, "https://other-issuer")], "test"
    ));
    helper.HasAny(forged, "roles", "admin").Should().BeFalse();
  }

  [Fact]
  public void Wrong_resource_is_rejected()
  {
    var validate = () => Validate(Token(["admin"], audience: "https://another-api"));
    validate.Should().Throw<SecurityTokenInvalidAudienceException>();
  }

  [Fact]
  public void Resource_with_a_trailing_slash_is_not_the_same_audience()
  {
    var validate = () => Validate(Token(["admin"], audience: Audience + "/"));
    validate.Should().Throw<SecurityTokenInvalidAudienceException>();
  }

  [Fact]
  public void Discovery_cannot_add_a_different_trusted_issuer()
  {
    const string otherIssuer = "https://other-issuer/oidc";
    var options = new JwtBearerOptions().ConfigureJwtBearerOptions(Config());
    options.TokenValidationParameters.IssuerSigningKey = SigningKey;
    options.TokenValidationParameters.ConfigurationManager =
      new Microsoft.IdentityModel.Protocols.StaticConfigurationManager<OpenIdConnectConfiguration>(
        new OpenIdConnectConfiguration { Issuer = otherIssuer }
      );
    var validate = () => new JwtSecurityTokenHandler().ValidateToken(
      Token(["admin"], issuer: otherIssuer), options.TokenValidationParameters, out _
    );
    validate.Should().Throw<SecurityTokenInvalidIssuerException>();
  }

  [Fact]
  public void Wrong_issuer_is_rejected()
  {
    var validate = () => Validate(Token(["admin"], issuer: "https://another-issuer/oidc"));
    validate.Should().Throw<SecurityTokenInvalidIssuerException>();
  }

  [Fact]
  public void Expired_token_is_rejected()
  {
    var validate = () => Validate(Token(["admin"], expired: true));
    validate.Should().Throw<SecurityTokenExpiredException>();
  }

  [Fact]
  public void Wrong_signing_key_is_rejected()
  {
    var options = new JwtBearerOptions().ConfigureJwtBearerOptions(Config());
    options.TokenValidationParameters.IssuerSigningKey = new SymmetricSecurityKey(
      Encoding.UTF8.GetBytes("different-unit-test-signing-material-at-least-32-bytes")
    );
    var validate = () => new JwtSecurityTokenHandler().ValidateToken(
      Token(["admin"]), options.TokenValidationParameters, out _
    );
    validate.Should().Throw<SecurityTokenException>();
  }

  [Theory]
  [InlineData("http://auth.example.com/oidc", true)]
  [InlineData("http://localhost:3001/oidc", true)]
  [InlineData("not-a-uri", false)]
  public void Http_without_explicit_opt_out_or_invalid_discovery_is_rejected(string issuer, bool requireHttps)
  {
    var config = Config();
    config.Settings!.Issuer = issuer;
    config.Settings.RequireHttpsMetadata = requireHttps;
    var configure = () => new JwtBearerOptions().ConfigureJwtBearerOptions(config);
    configure.Should().Throw<ApplicationException>();
  }

  private sealed class Monitor(AuthOption option) : IOptionsMonitor<AuthOption>
  {
    public AuthOption CurrentValue => option;
    public AuthOption Get(string? name) => option;
    public IDisposable? OnChange(Action<AuthOption, string?> listener) => null;
  }
}
