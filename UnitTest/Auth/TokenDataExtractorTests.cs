using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using App.Error;
using App.Error.V1;
using App.Modules.Common;
using App.StartUp.Options.Auth;
using CSharp_Result;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace UnitTest.Auth;

public class TokenDataExtractorTests
{
  private const string Issuer = "http://localhost:3001/oidc";
  private const string ApiAudience = "https://api.nitrite.local";
  private const string SiteAudience = "site-app-id";
  private const string Sub = "user-1";

  private static readonly SymmetricSecurityKey Key = new(
    Encoding.UTF8.GetBytes("local-unit-test-signing-material-at-least-32-bytes")
  );
  private static readonly SymmetricSecurityKey OtherKey = new(
    Encoding.UTF8.GetBytes("another-unit-test-signing-material-32-bytes-long!")
  );

  private static string Jwt(
    string aud,
    string sub = Sub,
    string iss = Issuer,
    bool expired = false,
    SecurityKey? key = null,
    params Claim[] extra
  )
  {
    var now = DateTime.UtcNow;
    var jwt = new JwtSecurityToken(
      iss,
      aud,
      [new Claim("sub", sub), .. extra],
      now.AddHours(-1),
      expired ? now.AddMinutes(-1) : now.AddMinutes(5),
      new SigningCredentials(key ?? Key, SecurityAlgorithms.HmacSha256)
    );
    return new JwtSecurityTokenHandler().WriteToken(jwt);
  }

  private static string Id(string sub = Sub, string aud = SiteAudience, string iss = Issuer,
    bool expired = false, SecurityKey? key = null) =>
    Jwt(aud, sub, iss, expired, key, new Claim("email", "a@b.c"), new Claim("email_verified", "true"),
      new Claim("iat", DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds().ToString(), ClaimValueTypes.Integer64));

  private static string IdWith(DateTime? iat, params Claim[] claims) =>
    Jwt(SiteAudience, Sub, Issuer, false, null,
      [.. claims, .. (iat is null ? [] : new[] { new Claim("iat", new DateTimeOffset(iat.Value).ToUnixTimeSeconds().ToString(), ClaimValueTypes.Integer64) })]);

  private static string Access(string sub = Sub, string aud = ApiAudience, string iss = Issuer,
    bool expired = false, SecurityKey? key = null) =>
    Jwt(aud, sub, iss, expired, key, new Claim("roles", "admin"), new Claim("roles", "tin"));

  private static TokenDataExtractor Make(string? bearerSub = Sub, string userAudience = SiteAudience, string[]? roles = null, IConfigurationManager<OpenIdConnectConfiguration>? manager = null)
  {
    var auth = new AuthOption
    {
      Enabled = true,
      Settings = new AuthSettingsOption
      {
        Issuer = Issuer,
        Audience = ApiAudience,
        UserAudience = userAudience,
        RequireHttpsMetadata = false,
      },
    };
    var jwtOptions = new JwtBearerOptions
    {
      ConfigurationManager = manager ?? new FakeConfigManager(),
    };
    var ctx = new DefaultHttpContext();
    if (bearerSub != null)
      ctx.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
          new Claim(ClaimTypes.NameIdentifier, bearerSub, ClaimValueTypes.String, Issuer),
          ..(roles ?? ["bearer-role"]).Select(x => new Claim(ClaimTypes.Role, x, ClaimValueTypes.String, Issuer)),
        ],
        "Bearer",
        ClaimTypes.NameIdentifier,
        ClaimTypes.Role
      ));
    return new TokenDataExtractor(
      new Monitor<AuthOption>(auth),
      new Monitor<JwtBearerOptions>(jwtOptions),
      new HttpContextAccessor { HttpContext = ctx },
      NullLogger<TokenDataExtractor>.Instance
    );
  }

  private static void AssertUnauthenticated(Result<UserToken> r)
  {
    r.IsFailure().Should().BeTrue();
    var ex = r.FailureOrDefault();
    ex.Should().BeOfType<DomainProblemException>()
      .Which.Problem.Should().BeOfType<Unauthenticated>();
  }

  [Fact]
  public async Task Valid_matching_tokens_return_data_with_bearer_roles_not_body_roles()
  {
    var r = await Make().ExtractFromToken(Id(), Access());
    r.IsSuccess().Should().BeTrue();
    var t = r.SuccessOrDefault()!;
    t.Email.Should().Be("a@b.c");
    t.EmailVerified.Should().BeTrue();
    t.Roles.Should().BeEquivalentTo("bearer-role");
  }

  [Fact]
  public async Task Absent_access_token_uses_authenticated_bearer_roles()
  {
    var r = await Make().ExtractFromToken(Id(), null);
    r.IsSuccess().Should().BeTrue();
    r.SuccessOrDefault()!.Roles.Should().BeEquivalentTo("bearer-role");
    r.SuccessOrDefault()!.Email.Should().Be("a@b.c");
  }

  [Fact]
  public async Task Id_token_carries_its_iat_as_the_email_snapshot_instant()
  {
    var iat = new DateTime(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);
    var r = await Make().ExtractFromToken(IdWith(iat, new Claim("email", "a@b.c"), new Claim("email_verified", "true")), null);
    var t = r.SuccessOrDefault()!;
    t.Email.Should().Be("a@b.c");
    t.EmailSnapshotAt.Should().Be(iat);
  }

  [Fact]
  public async Task Id_token_without_email_claims_is_still_a_snapshot_with_an_absent_email()
  {
    var iat = new DateTime(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);
    var r = await Make().ExtractFromToken(IdWith(iat), null);
    var t = r.SuccessOrDefault()!;
    t.Email.Should().BeNull();
    t.EmailVerified.Should().BeNull();
    t.EmailSnapshotAt.Should().Be(iat);
  }

  // an unorderable token is NO snapshot (never the epoch): the stored email stays untouched
  [Fact]
  public async Task Id_token_without_an_iat_is_no_snapshot_and_its_email_claims_are_ignored()
  {
    var r = await Make().ExtractFromToken(IdWith(null, new Claim("email", "a@b.c"), new Claim("email_verified", "true")), null);
    r.IsSuccess().Should().BeTrue();
    var t = r.SuccessOrDefault()!;
    t.Email.Should().BeNull();
    t.EmailVerified.Should().BeNull();
    t.EmailSnapshotAt.Should().BeNull();
  }

  [Fact]
  public async Task Id_token_with_an_invalid_iat_is_no_snapshot()
  {
    var r = await Make().ExtractFromToken(IdWith(DateTime.UnixEpoch, new Claim("email", "a@b.c"), new Claim("email_verified", "true")), null);
    var t = r.SuccessOrDefault()!;
    t.Email.Should().BeNull();
    t.EmailSnapshotAt.Should().BeNull();
  }

  [Fact]
  public async Task No_id_token_is_no_snapshot_even_with_an_access_token()
  {
    var r = await Make().ExtractFromToken(null, Access());
    r.SuccessOrDefault()!.EmailSnapshotAt.Should().BeNull();
  }

  [Fact]
  public async Task No_tokens_returns_bearer_roles()
  {
    var r = await Make().ExtractFromToken(null, null);
    r.SuccessOrDefault().Should().BeEquivalentTo(new UserToken(null, null, ["bearer-role"]));
  }

  [Fact]
  public async Task No_tokens_regular_user_gets_empty_roles_array()
  {
    var r = await Make(roles: []).ExtractFromToken(null, null);
    r.SuccessOrDefault()!.Roles.Should().NotBeNull().And.BeEmpty();
  }

  [Fact]
  public async Task No_tokens_unauthenticated_rejected()
  {
    AssertUnauthenticated(await Make(bearerSub: null).ExtractFromToken(null, null));
  }

  [Fact]
  public async Task Same_sub_body_access_token_with_different_roles_loses_to_bearer()
  {
    var r = await Make(roles: ["current"]).ExtractFromToken(null, Access());
    r.SuccessOrDefault()!.Roles.Should().BeEquivalentTo("current");
  }

  [Fact]
  public async Task Wrong_subject_rejected()
  {
    AssertUnauthenticated(await Make().ExtractFromToken(Id(sub: "other"), Access()));
    AssertUnauthenticated(await Make().ExtractFromToken(Id(), Access(sub: "other")));
  }

  [Fact]
  public async Task Forged_signature_rejected()
  {
    AssertUnauthenticated(await Make().ExtractFromToken(Id(key: OtherKey), Access()));
    AssertUnauthenticated(await Make().ExtractFromToken(Id(), Access(key: OtherKey)));
  }

  [Fact]
  public async Task Wrong_audience_rejected()
  {
    AssertUnauthenticated(await Make().ExtractFromToken(Id(aud: ApiAudience), Access()));
    AssertUnauthenticated(await Make().ExtractFromToken(Id(), Access(aud: SiteAudience)));
  }

  [Fact]
  public async Task Wrong_issuer_rejected()
  {
    AssertUnauthenticated(await Make().ExtractFromToken(Id(iss: Issuer + "/"), Access()));
    AssertUnauthenticated(await Make().ExtractFromToken(Id(), Access(iss: "http://evil/oidc")));
  }

  [Fact]
  public async Task Expired_rejected()
  {
    AssertUnauthenticated(await Make().ExtractFromToken(Id(expired: true), Access()));
    AssertUnauthenticated(await Make().ExtractFromToken(Id(), Access(expired: true)));
  }

  [Fact]
  public async Task Unauthenticated_bearer_or_missing_user_audience_rejected()
  {
    AssertUnauthenticated(await Make(bearerSub: null).ExtractFromToken(Id(), Access()));
    AssertUnauthenticated(await Make(userAudience: "").ExtractFromToken(Id(), Access()));
  }

  [Fact]
  public async Task Rotated_key_id_token_validates_after_one_refresh_with_old_key_bearer()
  {
    var oldKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes("old-rotation-key-material-at-least-32-bytes!!")) { KeyId = "kid-old" };
    var newKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes("new-rotation-key-material-at-least-32-bytes!!")) { KeyId = "kid-new" };
    var mgr = new RotatingConfigManager(oldKey, newKey);
    var r = await Make(manager: mgr).ExtractFromToken(Id(key: newKey), Access(key: oldKey));
    r.IsSuccess().Should().BeTrue();
    mgr.Refreshes.Should().Be(1);
  }

  [Fact]
  public async Task Unknown_key_id_refreshes_once_then_rejects()
  {
    var oldKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes("old-rotation-key-material-at-least-32-bytes!!")) { KeyId = "kid-old" };
    var newKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes("new-rotation-key-material-at-least-32-bytes!!")) { KeyId = "kid-new" };
    var rogue = new SymmetricSecurityKey(Encoding.UTF8.GetBytes("rogue-rotation-key-material-at-least-32-bytes!")) { KeyId = "kid-rogue" };
    var mgr = new RotatingConfigManager(oldKey, newKey);
    AssertUnauthenticated(await Make(manager: mgr).ExtractFromToken(Id(key: rogue), null));
    mgr.Refreshes.Should().Be(1);
  }

  [Fact]
  public async Task Garbage_token_rejected()
  {
    AssertUnauthenticated(await Make().ExtractFromToken("not-a-jwt", null));
  }

  private sealed class FakeConfigManager : IConfigurationManager<OpenIdConnectConfiguration>
  {
    public Task<OpenIdConnectConfiguration> GetConfigurationAsync(CancellationToken cancel)
    {
      var c = new OpenIdConnectConfiguration { Issuer = Issuer };
      c.SigningKeys.Add(Key);
      return Task.FromResult(c);
    }

    public void RequestRefresh() { }
  }

  private sealed class RotatingConfigManager(SecurityKey oldKey, SecurityKey newKey) : IConfigurationManager<OpenIdConnectConfiguration>
  {
    public int Refreshes { get; private set; }

    public Task<OpenIdConnectConfiguration> GetConfigurationAsync(CancellationToken cancel)
    {
      var c = new OpenIdConnectConfiguration { Issuer = Issuer };
      c.SigningKeys.Add(oldKey);
      if (Refreshes > 0) c.SigningKeys.Add(newKey);
      return Task.FromResult(c);
    }

    public void RequestRefresh() => Refreshes++;
  }

  private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
  {
    public T CurrentValue => value;
    public T Get(string? name) => value;
    public IDisposable? OnChange(Action<T, string?> listener) => null;
  }
}
