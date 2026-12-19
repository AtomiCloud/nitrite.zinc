using System.Security.Claims;
using System.Text.Json;
using App.Error.V1;
using App.Modules.Common;
using App.Modules.Users.API.V1;
using App.StartUp.Options;
using App.StartUp.Registry;
using App.StartUp.Services.Auth;
using CSharp_Result;
using Domain.PayNow;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace UnitTest.PayNow;

// GET/PUT/DELETE api/v1/User/{id}/paynow: the owner reads and writes the real profile; staff may
// only read a MASKED view; nobody else gets anything; all of it is 404 while the feature is off.
public class PayNowProfileEndpointTests
{
  private const string Owner = "user-1";
  private static readonly DateTime T0 = new(2026, 12, 19, 6, 0, 0, DateTimeKind.Utc);
  private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

  private static PayNowProfile Stored() =>
    new()
    {
      UserId = Owner,
      LegalName = "Tan Wei Ming",
      Phone = "+6591234567",
      UpdatedAt = T0,
    };

  private static (UserController C, FakeProfiles Repo, DefaultHttpContext Http) Make(
    string sub,
    string[] roles,
    PayNowProfile? existing = null,
    bool enabled = true
  )
  {
    var repo = new FakeProfiles(existing);
    var options = Options.Create(new PaymentOption { PayNow = new PayNowOption { Enabled = enabled } });
    var http = new DefaultHttpContext
    {
      User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, sub)], "test")),
    };
    var c = new UserController(
      null!,
      null!,
      null!,
      null!,
      null!,
      null!,
      null!,
      repo,
      options,
      new FakeAuthHelper(roles)
    )
    {
      ControllerContext = new ControllerContext { HttpContext = http },
    };
    return (c, repo, http);
  }

  private static T Body<T>(ActionResult<T> r) =>
    r.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<T>().Subject;

  private static void Status<T>(ActionResult<T> r, int code) =>
    r.Result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(code);

  // ---- GET ----

  [Fact]
  public async Task Owner_reads_the_real_values_unmasked()
  {
    var (c, _, _) = Make(Owner, [], Stored());

    var res = Body(await c.GetPayNowProfile(Owner));

    res.Should().Be(new PayNowProfileRes("Tan Wei Ming", "+6591234567", T0, false));
  }

  [Theory]
  [InlineData(AuthRoles.Admin)]
  public async Task Staff_get_a_masked_view_flagged_as_masked(string role)
  {
    var (c, _, _) = Make("admin-9", [role], Stored());

    var res = Body(await c.GetPayNowProfile(Owner));

    res.Should().Be(new PayNowProfileRes("T** W** M**", "+65 ****4567", T0, true));
  }

  [Fact]
  public async Task Anyone_else_is_forbidden_and_the_profile_is_not_even_read()
  {
    var (c, repo, _) = Make("stranger", [], Stored());

    Status(await c.GetPayNowProfile(Owner), 403);

    repo.Reads.Should().Be(0);
  }

  [Fact]
  public async Task A_user_without_a_profile_is_404()
  {
    var (c, _, _) = Make(Owner, []);

    Status(await c.GetPayNowProfile(Owner), 404);
  }

  [Fact]
  public async Task Response_json_is_the_pinned_contract()
  {
    var (c, _, _) = Make(Owner, [], Stored());

    var json = JsonSerializer.Serialize(Body(await c.GetPayNowProfile(Owner)), Web);

    // (System.Text.Json writes the '+' as \u002B, which is the same string once parsed)
    using var doc = JsonDocument.Parse(json);
    doc.RootElement.EnumerateObject().Select(p => p.Name).Should().Equal("legalName", "phone", "updatedAt", "masked");
    doc.RootElement.GetProperty("legalName").GetString().Should().Be("Tan Wei Ming");
    doc.RootElement.GetProperty("phone").GetString().Should().Be("+6591234567");
    doc.RootElement.GetProperty("updatedAt").GetString().Should().Be("2026-12-19T06:00:00Z");
    doc.RootElement.GetProperty("masked").GetBoolean().Should().BeFalse();
  }

  // ---- PUT ----

  [Fact]
  public async Task Owner_saves_normalised_values_and_gets_them_back_unmasked()
  {
    var (c, repo, _) = Make(Owner, []);

    var res = Body(
      await c.SetPayNowProfile(
        Owner,
        new SetPayNowProfileReq("  Tan   Wei Ming ", "9123-4567"),
        new SetPayNowProfileReqValidator()
      )
    );

    res.LegalName.Should().Be("Tan Wei Ming");
    res.Phone.Should().Be("+6591234567");
    res.Masked.Should().BeFalse();
    repo.Row.Should().NotBeNull();
    repo.Row!.UserId.Should().Be(Owner);
    repo.Row.LegalName.Should().Be("Tan Wei Ming");
    repo.Row.Phone.Should().Be("+6591234567");
  }

  [Fact]
  public async Task Saving_again_replaces_the_profile()
  {
    var (c, repo, _) = Make(Owner, [], Stored());

    await c.SetPayNowProfile(Owner, new SetPayNowProfileReq("Lim Mei Ling", "+65 8123 4567"), new SetPayNowProfileReqValidator());

    repo.Row!.LegalName.Should().Be("Lim Mei Ling");
    repo.Row.Phone.Should().Be("+6581234567");
    repo.Writes.Should().Be(1);
  }

  [Theory]
  [InlineData(AuthRoles.Admin)]
  public async Task Staff_may_not_set_someone_elses_payout_target(string role)
  {
    var (c, repo, _) = Make("admin-9", [role], Stored());

    Status(
      await c.SetPayNowProfile(Owner, new SetPayNowProfileReq("Evil Admin", "91111111"), new SetPayNowProfileReqValidator()),
      403
    );

    repo.Writes.Should().Be(0);
    repo.Row!.LegalName.Should().Be("Tan Wei Ming");
  }

  [Fact]
  public async Task Anyone_else_may_not_set_it_either()
  {
    var (c, repo, _) = Make("stranger", [], Stored());

    Status(
      await c.SetPayNowProfile(Owner, new SetPayNowProfileReq("Evil", "91111111"), new SetPayNowProfileReqValidator()),
      403
    );

    repo.Writes.Should().Be(0);
  }

  [Theory]
  [InlineData("Tan Wei Ming", "61234567")]
  [InlineData("Tan Wei Ming", "")]
  [InlineData("T", "91234567")]
  [InlineData("Tan 99", "91234567")]
  [InlineData("", "")]
  public async Task Invalid_input_is_400_and_nothing_is_written(string name, string phone)
  {
    var (c, repo, _) = Make(Owner, [], Stored());

    Status(await c.SetPayNowProfile(Owner, new SetPayNowProfileReq(name, phone), new SetPayNowProfileReqValidator()), 400);

    repo.Writes.Should().Be(0);
    repo.Row!.LegalName.Should().Be("Tan Wei Ming");
  }

  [Fact]
  public void Validator_reports_a_field_error_with_the_pinned_message()
  {
    var v = new SetPayNowProfileReqValidator().Validate(new SetPayNowProfileReq("x", "123"));

    v.IsValid.Should().BeFalse();
    v.Errors.Should().ContainSingle(e => e.PropertyName == "Phone")
      .Which.ErrorMessage.Should().Be("Enter a Singapore mobile number (8 digits, starts with 8 or 9)");
    v.Errors.Should().ContainSingle(e => e.PropertyName == "LegalName")
      .Which.ErrorMessage.Should().Be("Enter your full legal name as shown on your bank account");
  }

  [Fact]
  public void Validator_passes_good_input_and_treats_missing_fields_as_invalid()
  {
    new SetPayNowProfileReqValidator().Validate(new SetPayNowProfileReq("Tan Wei Ming", "+65 9123 4567"))
      .IsValid.Should().BeTrue();
    new SetPayNowProfileReqValidator().Validate(new SetPayNowProfileReq(null!, null!))
      .Errors.Select(e => e.PropertyName).Should().BeEquivalentTo("LegalName", "Phone");
  }

  [Fact]
  public void Put_body_deserializes_from_camel_case()
  {
    var req = JsonSerializer.Deserialize<SetPayNowProfileReq>("{\"legalName\":\"Tan\",\"phone\":\"91234567\"}", Web)!;

    req.Should().Be(new SetPayNowProfileReq("Tan", "91234567"));
  }

  // ---- DELETE ----

  [Fact]
  public async Task Owner_deletes_and_gets_204()
  {
    var (c, repo, _) = Make(Owner, [], Stored());

    (await c.DeletePayNowProfile(Owner)).Should().BeOfType<NoContentResult>();

    repo.Row.Should().BeNull();
  }

  [Fact]
  public async Task Deleting_a_missing_profile_is_still_204()
  {
    var (c, _, _) = Make(Owner, []);

    (await c.DeletePayNowProfile(Owner)).Should().BeOfType<NoContentResult>();
  }

  [Theory]
  [InlineData(AuthRoles.Admin)]
  public async Task Staff_may_not_delete_it(string role)
  {
    var (c, repo, _) = Make("admin-9", [role], Stored());

    (await c.DeletePayNowProfile(Owner)).Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(403);

    repo.Row.Should().NotBeNull();
  }

  // ---- feature flag ----

  [Fact]
  public async Task Every_endpoint_is_404_feature_disabled_while_the_flag_is_off_even_for_the_owner()
  {
    var (c, repo, http) = Make(Owner, [], Stored(), enabled: false);

    var get = await c.GetPayNowProfile(Owner);
    Status(get, 404);
    http.Items["DomainProblemContext"].Should().BeOfType<EntityNotFound>().Which.Detail.Should().Be("Feature disabled");

    var put = await c.SetPayNowProfile(Owner, new SetPayNowProfileReq("Tan Wei Ming", "91234567"), new SetPayNowProfileReqValidator());
    Status(put, 404);

    var del = await c.DeletePayNowProfile(Owner);
    del.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(404);

    repo.Reads.Should().Be(0);
    repo.Writes.Should().Be(0);
    repo.Row.Should().NotBeNull();
  }

  [Fact]
  public async Task Every_profile_response_is_no_store()
  {
    var (c, _, http) = Make(Owner, [], Stored());
    await c.GetPayNowProfile(Owner);
    http.Response.Headers.CacheControl.ToString().Should().Be("no-store");

    var (c2, _, http2) = Make(Owner, []);
    await c2.SetPayNowProfile(Owner, new SetPayNowProfileReq("Tan Wei Ming", "91234567"), new SetPayNowProfileReqValidator());
    http2.Response.Headers.CacheControl.ToString().Should().Be("no-store");

    var (c3, _, http3) = Make(Owner, [], Stored());
    await c3.DeletePayNowProfile(Owner);
    http3.Response.Headers.CacheControl.ToString().Should().Be("no-store");
  }

  // ---- routes ----

  [Theory]
  [InlineData(nameof(UserController.GetPayNowProfile), typeof(HttpGetAttribute))]
  [InlineData(nameof(UserController.SetPayNowProfile), typeof(HttpPutAttribute))]
  [InlineData(nameof(UserController.DeletePayNowProfile), typeof(HttpDeleteAttribute))]
  public void Routes_are_authorized_and_on_id_paynow(string action, Type verb)
  {
    var m = typeof(UserController).GetMethod(action)!;

    m.GetCustomAttributes(verb, false).Cast<HttpMethodAttribute>().Single().Template.Should().Be("{id}/paynow");
    m.GetCustomAttributes(typeof(AuthorizeAttribute), false).Should().ContainSingle();
  }

  // ---- fakes ----

  private sealed class FakeProfiles(PayNowProfile? row) : IPayNowProfileRepository
  {
    public PayNowProfile? Row { get; private set; } = row;
    public int Reads { get; private set; }
    public int Writes { get; private set; }

    public Task<Result<PayNowProfile?>> Get(string userId)
    {
      this.Reads++;
      return Task.FromResult((Result<PayNowProfile?>)(this.Row?.UserId == userId ? this.Row : null));
    }

    public Task<Result<PayNowProfile>> Upsert(string userId, string legalName, string phone)
    {
      this.Writes++;
      this.Row = new PayNowProfile
      {
        UserId = userId,
        LegalName = legalName,
        Phone = phone,
        UpdatedAt = T0,
      };
      return Task.FromResult((Result<PayNowProfile>)this.Row);
    }

    public Task<Result<Unit>> Delete(string userId)
    {
      if (this.Row?.UserId == userId)
        this.Row = null;
      return Task.FromResult((Result<Unit>)new Unit());
    }
  }

  private sealed class FakeAuthHelper(string[] roles) : IAuthHelper
  {
    public bool HasAll(ClaimsPrincipal? user, string field, params string[] scopes) =>
      scopes.All(scope => roles.Contains(scope));

    public bool HasAny(ClaimsPrincipal? user, string field, params string[] scopes) =>
      scopes.Any(scope => roles.Contains(scope));

    public IEnumerable<string> FieldToScope(ClaimsPrincipal? user, string field) => roles;

    public ILogger<IAuthHelper> Logger => NullLogger<IAuthHelper>.Instance;
  }
}
