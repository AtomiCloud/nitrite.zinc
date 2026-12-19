using System.Security.Claims;
using System.Text.Json;
using App.Modules.Common;
using App.Modules.Users.API.V1;
using App.Modules.Users.Data;
using App.StartUp.Registry;
using App.StartUp.Services.Auth;
using CSharp_Result;
using Domain.User;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using DataMapper = App.Modules.Users.Data.UserMapper;
using UserMapper = App.Modules.Users.API.V1.UserMapper;

namespace UnitTest.Users;

// Opt-in marketing consent (DurianCloud network): default false, separate
// from Terms and from the transactional EmailNotifications, written only by
// registration and the dedicated PUT — never by the token sync.
public class UserMarketingConsentTests
{
  private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
  private static readonly DateTime T0 = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
  private static readonly DateTime T1 = new(2026, 12, 2, 9, 30, 0, DateTimeKind.Utc);
  private static readonly UserToken Token = new("seal@example.com", true, ["role_a"]);

  private static UserData Existing() =>
    new() { Id = "user-1", Username = "seal", Email = "seal@example.com" };

  // ---- defaults / existing users ----

  [Fact]
  public void New_record_and_row_default_to_not_consented_and_never_decided()
  {
    var record = new UserRecord { Username = "seal" };
    var data = new UserData();

    record.MarketingConsent.Should().BeFalse();
    record.MarketingConsentAt.Should().BeNull();
    data.MarketingConsent.Should().BeFalse();
    data.MarketingConsentAt.Should().BeNull();
  }

  [Fact]
  public void Existing_user_row_maps_to_not_consented_without_touching_email_notifications()
  {
    var record = DataMapper.ToRecord(Existing());

    record.MarketingConsent.Should().BeFalse();
    record.MarketingConsentAt.Should().BeNull();
    record.EmailNotifications.Should().BeTrue();
  }

  // ---- registration (CreateUserReq) ----

  [Theory]
  [InlineData(null, false)]
  [InlineData(false, false)]
  [InlineData(true, true)]
  public void Create_request_maps_the_optional_choice_with_null_meaning_false(
    bool? choice,
    bool expected
  )
  {
    var req = new CreateUserReq("seal", null, null, choice);

    var record = UserMapper.ToRecord(req, Token);

    record.MarketingConsent.Should().Be(expected);
  }

  [Fact]
  public void Create_request_without_the_field_deserializes_as_null()
  {
    var req = JsonSerializer.Deserialize<CreateUserReq>("{\"username\":\"seal\"}", Web)!;

    req.MarketingConsent.Should().BeNull();
    UserMapper.ToRecord(req, Token).MarketingConsent.Should().BeFalse();
  }

  [Fact]
  public void Create_request_stamps_the_time_only_when_consent_is_given()
  {
    var yes = UserMapper.ToRecord(new CreateUserReq("seal", null, null, true), Token);
    var no = UserMapper.ToRecord(new CreateUserReq("seal", null, null, false), Token);
    var unset = UserMapper.ToRecord(new CreateUserReq("seal", null, null, null), Token);

    yes.MarketingConsentAt.Should().NotBeNull().And.BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1));
    no.MarketingConsentAt.Should().BeNull();
    unset.MarketingConsentAt.Should().BeNull();
  }

  [Fact]
  public void Create_record_persists_the_choice_and_its_stamp_into_the_row()
  {
    var record = new UserRecord
    {
      Username = "seal",
      MarketingConsent = true,
      MarketingConsentAt = T0,
    };

    var data = DataMapper.ToData(record);

    data.MarketingConsent.Should().BeTrue();
    data.MarketingConsentAt.Should().Be(T0);
  }

  // ---- token sync must never touch it ----

  [Fact]
  public void Token_sync_update_never_overwrites_consent_or_its_stamp()
  {
    var data = Existing();
    data.MarketingConsent = true;
    data.MarketingConsentAt = T0;
    // a sync record knows nothing about consent: it carries the defaults
    var sync = new UserUpdateSync().Record();

    DataMapper.Update(data, sync);

    data.MarketingConsent.Should().BeTrue();
    data.MarketingConsentAt.Should().Be(T0);
  }

  [Fact]
  public void Update_request_record_carries_no_consent()
  {
    var record = UserMapper.ToRecord(new UpdateUserReq("seal", null, null), Token);

    record.MarketingConsent.Should().BeFalse();
    record.MarketingConsentAt.Should().BeNull();
  }

  private sealed class UserUpdateSync
  {
    public UserRecord Record() =>
      UserMapper.ToRecord(new UpdateUserReq("seal", null, null), Token);
  }

  // ---- toggling records the timestamp (idempotent) ----

  [Fact]
  public void Opting_in_sets_the_flag_and_stamps_the_time()
  {
    var data = Existing();

    var changed = UserRepository.ApplyMarketingConsent(data, true, T0);

    changed.Should().BeTrue();
    data.MarketingConsent.Should().BeTrue();
    data.MarketingConsentAt.Should().Be(T0);
  }

  [Fact]
  public void Opting_out_again_clears_the_flag_and_restamps_the_time()
  {
    var data = Existing();
    UserRepository.ApplyMarketingConsent(data, true, T0);

    var changed = UserRepository.ApplyMarketingConsent(data, false, T1);

    changed.Should().BeTrue();
    data.MarketingConsent.Should().BeFalse();
    data.MarketingConsentAt.Should().Be(T1);
  }

  [Fact]
  public void Repeating_the_same_value_is_a_no_op_and_keeps_the_original_stamp()
  {
    var data = Existing();
    UserRepository.ApplyMarketingConsent(data, true, T0);

    var changed = UserRepository.ApplyMarketingConsent(data, true, T1);

    changed.Should().BeFalse();
    data.MarketingConsent.Should().BeTrue();
    data.MarketingConsentAt.Should().Be(T0);
  }

  [Fact]
  public void Setting_false_on_a_user_who_never_decided_stays_unstamped()
  {
    var data = Existing();

    var changed = UserRepository.ApplyMarketingConsent(data, false, T0);

    changed.Should().BeFalse();
    data.MarketingConsentAt.Should().BeNull();
  }

  [Fact]
  public void Account_wipe_withdraws_consent()
  {
    var data = Existing();
    UserRepository.ApplyMarketingConsent(data, true, T0);

    UserRepository.ApplyWipe(data, "admin-1", T1);

    data.MarketingConsent.Should().BeFalse();
    data.MarketingConsentAt.Should().Be(T1);
  }

  // ---- wire contract (argon builds against this) ----

  [Fact]
  public void Principal_response_exposes_marketingConsent_and_marketingConsentAt()
  {
    var principal = DataMapper.ToPrincipal(
      new UserData
      {
        Id = "user-1",
        Username = "seal",
        MarketingConsent = true,
        MarketingConsentAt = T0,
      }
    );

    var json = JsonSerializer.Serialize(UserMapper.ToRes(principal), Web);

    json.Should().Contain("\"emailNotifications\":true");
    json.Should().Contain("\"marketingConsent\":true");
    json.Should().Contain("\"marketingConsentAt\":\"2026-12-01T08:00:00Z\"");
  }

  [Fact]
  public void Principal_response_for_an_undecided_user_is_false_and_null()
  {
    var json = JsonSerializer.Serialize(
      UserMapper.ToRes(DataMapper.ToPrincipal(Existing())),
      Web
    );

    json.Should().Contain("\"marketingConsent\":false");
    json.Should().Contain("\"marketingConsentAt\":null");
  }

  [Fact]
  public void Set_request_deserializes_from_enabled()
  {
    var req = JsonSerializer.Deserialize<SetMarketingConsentReq>("{\"enabled\":true}", Web)!;

    req.Enabled.Should().BeTrue();
  }

  [Fact]
  public void Route_is_an_authorized_PUT_id_marketing_consent_distinct_from_email_notifications()
  {
    var method = typeof(UserController).GetMethod(nameof(UserController.SetMarketingConsent))!;

    method.GetCustomAttributes(typeof(HttpPutAttribute), false)
      .Cast<HttpPutAttribute>()
      .Single()
      .Template.Should().Be("{id}/marketing-consent");
    method.GetCustomAttributes(typeof(AuthorizeAttribute), false).Should().ContainSingle();
  }

  // ---- endpoint: owner or admin only ----

  [Fact]
  public async Task Owner_can_opt_in_and_gets_the_updated_principal_back()
  {
    var service = new FakeUserService(Existing());
    var controller = Controller("user-1", [], service);

    var response = await controller.SetMarketingConsent("user-1", new SetMarketingConsentReq(true));

    var res = response.Result.Should().BeOfType<OkObjectResult>().Subject.Value
      .Should().BeOfType<UserPrincipalRes>().Subject;
    res.MarketingConsent.Should().BeTrue();
    res.MarketingConsentAt.Should().NotBeNull();
    res.EmailNotifications.Should().BeTrue();
  }

  [Fact]
  public async Task Admin_can_set_it_for_another_user()
  {
    var service = new FakeUserService(Existing());
    var controller = Controller("admin-9", [AuthRoles.Admin], service);

    var response = await controller.SetMarketingConsent("user-1", new SetMarketingConsentReq(true));

    response.Result.Should().BeOfType<OkObjectResult>();
    service.Row.MarketingConsent.Should().BeTrue();
  }

  [Fact]
  public async Task Another_non_admin_user_is_forbidden_and_nothing_is_written()
  {
    var service = new FakeUserService(Existing());
    var controller = Controller("someone-else", [], service);

    var response = await controller.SetMarketingConsent("user-1", new SetMarketingConsentReq(true));

    response.Result.Should().BeOfType<StatusCodeResult>()
      .Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    service.Calls.Should().Be(0);
    service.Row.MarketingConsent.Should().BeFalse();
  }

  [Fact]
  public async Task Unknown_user_is_not_found()
  {
    var service = new FakeUserService(null);
    var controller = Controller("user-1", [], service);

    var response = await controller.SetMarketingConsent("user-1", new SetMarketingConsentReq(true));

    response.Result.Should().BeOfType<StatusCodeResult>()
      .Which.StatusCode.Should().Be(StatusCodes.Status404NotFound);
  }

  [Fact]
  public async Task Calling_twice_with_the_same_value_keeps_the_first_stamp()
  {
    var service = new FakeUserService(Existing());
    var controller = Controller("user-1", [], service);

    await controller.SetMarketingConsent("user-1", new SetMarketingConsentReq(true));
    var first = service.Row.MarketingConsentAt;
    await controller.SetMarketingConsent("user-1", new SetMarketingConsentReq(true));

    service.Row.MarketingConsentAt.Should().Be(first);
  }

  [Fact]
  public async Task Toggling_marketing_consent_never_changes_booking_email_notifications()
  {
    var row = Existing();
    row.EmailNotifications = false;
    var service = new FakeUserService(row);
    var controller = Controller("user-1", [], service);

    await controller.SetMarketingConsent("user-1", new SetMarketingConsentReq(true));

    service.Row.EmailNotifications.Should().BeFalse();
  }

  private static UserController Controller(
    string sub,
    string[] roles,
    IUserService service
  ) =>
    new(service, null!, null!, null!, null!, null!, null!, null!, null!, new FakeAuthHelper(roles))
    {
      ControllerContext = new ControllerContext
      {
        HttpContext = new DefaultHttpContext
        {
          User = new ClaimsPrincipal(
            new ClaimsIdentity([new Claim(ClaimTypes.Name, sub)], "test")
          ),
        },
      },
    };

  // backed by the real data row + the real repository rule, so the endpoint
  // test exercises the actual consent/stamp logic without a database
  private sealed class FakeUserService(UserData? row) : IUserService
  {
    public int Calls { get; private set; }

    public UserData Row => row!;

    public Task<Result<UserPrincipal?>> SetMarketingConsent(string id, bool enabled)
    {
      this.Calls++;
      if (row == null || row.Id != id)
        return Task.FromResult((Result<UserPrincipal?>)(UserPrincipal?)null);
      UserRepository.ApplyMarketingConsent(row, enabled, DateTime.UtcNow);
      return Task.FromResult((Result<UserPrincipal?>)(UserPrincipal?)DataMapper.ToPrincipal(row));
    }

    public Task<Result<IEnumerable<UserPrincipal>>> Search(UserSearch search) => throw new NotImplementedException();
    public Task<Result<Domain.User.User?>> GetById(string id) => throw new NotImplementedException();
    public Task<Result<Domain.User.User?>> GetByUsername(string username) => throw new NotImplementedException();
    public Task<Result<bool>> Exists(string username) => throw new NotImplementedException();
    public Task<Result<UserPrincipal>> Create(string id, UserRecord record) => throw new NotImplementedException();
    public Task<Result<UserPrincipal?>> Update(string id, UserRecord record) => throw new NotImplementedException();
    public Task<Result<UserPrincipal?>> AddExtraRole(string id, string role) => throw new NotImplementedException();
    public Task<Result<UserPrincipal?>> RemoveExtraRole(string id, string role) => throw new NotImplementedException();
    public Task<Result<UserPrincipal?>> SetEmailNotifications(string id, bool enabled) => throw new NotImplementedException();
    public Task<Result<Unit?>> Delete(string id) => throw new NotImplementedException();
  }

  private sealed class FakeAuthHelper(string[] roles) : IAuthHelper
  {
    public bool HasAll(ClaimsPrincipal? user, string field, params string[] scopes) =>
      scopes.All(scope => roles.Contains(scope));

    public bool HasAny(ClaimsPrincipal? user, string field, params string[] scopes) =>
      scopes.Any(scope => roles.Contains(scope));

    public IEnumerable<string> FieldToScope(ClaimsPrincipal? user, string field) =>
      field == AuthRoles.Field ? roles : [];

    public ILogger<IAuthHelper> Logger => NullLogger<IAuthHelper>.Instance;
  }
}
