using System.Reflection;
using App.Modules.Bookings.API.V1;
using App.Modules.Payments.API.V1;
using App.Modules.Schedules.API.V1;
using App.Modules.Withdrawals.API.V1;
using App.StartUp.Options.Auth;
using App.StartUp.Registry;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace UnitTest.Auth;

// ZINC-N02 (environments §0.7 C4): each route has ONE caller class. Machine-only
// routes (helium schedule writes, tin KTMB ledger feeds) reject user tokens;
// admin-only routes reject the M2M "tin" role.
public class CallerClassPolicyTests
{
  private static string? PolicyOf(Type controller, string action)
  {
    var policies = controller
      .GetMethods()
      .Where(m => m.Name == action)
      .Select(m => m.GetCustomAttribute<AuthorizeAttribute>()?.Policy)
      .Where(p => p is not null)
      .ToArray();
    policies.Should().NotBeEmpty($"{action} must carry an explicit caller-class policy");
    return policies[0];
  }

  public static TheoryData<Type, string, string> Routes =>
    new()
    {
      { typeof(ScheduleController), "Update", AuthPolicies.OnlyTin },
      { typeof(ScheduleController), "BulkUpdate", AuthPolicies.OnlyTin },
      { typeof(BookingController), "MissingKtmbCost", AuthPolicies.OnlyTin },
      { typeof(BookingController), "MissingKtmbRefund", AuthPolicies.OnlyTin },
      { typeof(BookingController), "RecordKtmbRefund", AuthPolicies.OnlyTin },
      { typeof(BookingController), "ConfirmKtmbCancellation", AuthPolicies.OnlyTin },
      { typeof(BookingController), "GetKtmbCost", AuthPolicies.OnlyAdmin },
      { typeof(PaymentController), "SyncGatewayFees", AuthPolicies.OnlyAdmin },
      { typeof(BookingController), "Recovering", AuthPolicies.OnlyTin },
      { typeof(BookingController), "RecoverRevert", AuthPolicies.OnlyTin },
      { typeof(BookingController), "ExpireRecovery", AuthPolicies.OnlyTin },
      { typeof(BookingController), "RecordKtmbCheck", AuthPolicies.OnlyTin },
      { typeof(BookingController), "Duplicate", AuthPolicies.OnlyTin },
      { typeof(BookingController), "ManualIntervention", AuthPolicies.OnlyTin },
      { typeof(BookingController), "Reserve", AuthPolicies.OnlyTin },
      { typeof(BookingController), "RecordKtmbCost", AuthPolicies.OnlyTin },
      { typeof(BookingController), "AttachTicket", AuthPolicies.OnlyTin },
      { typeof(BookingController), "Buying", AuthPolicies.OnlyTin },
      { typeof(BookingController), "ListRefunds", AuthPolicies.OnlyAdmin },
      { typeof(BookingController), "Refund", AuthPolicies.OnlyAdmin },
      { typeof(BookingController), "CompleteNoCollect", AuthPolicies.OnlyAdmin },
      { typeof(BookingController), "TicketHealth", AuthPolicies.OnlyAdmin },
      { typeof(ScheduleController), "Latest", AuthPolicies.OnlyTin },
      // formerly shared: the admin route and a separate machine entry point per caller class
      { typeof(BookingController), "Complete", AuthPolicies.OnlyAdmin },
      { typeof(BookingController), "MachineComplete", AuthPolicies.OnlyTin },
      { typeof(BookingController), "Revert", AuthPolicies.OnlyAdmin },
      { typeof(BookingController), "MachineRevert", AuthPolicies.OnlyTin },
      { typeof(BookingController), "CountStatus", AuthPolicies.OnlyAdmin },
      { typeof(BookingController), "MachineCountStatus", AuthPolicies.OnlyTin },
      { typeof(BookingController), "MachineListRefunds", AuthPolicies.OnlyTin },
      { typeof(BookingController), "MachineRefund", AuthPolicies.OnlyTin },
      { typeof(WithdrawalController), "MachineSearch", AuthPolicies.OnlyTin },
      { typeof(WithdrawalController), "Approve", AuthPolicies.OnlyAdmin },
      { typeof(WithdrawalController), "MachineApprove", AuthPolicies.OnlyTin },
      { typeof(WithdrawalController), "Reconcile", AuthPolicies.OnlyAdmin },
      { typeof(WithdrawalController), "MachineReconcile", AuthPolicies.OnlyTin },
    };

  [Theory]
  [ClassData(typeof(RoutesData))]
  public void Route_has_exactly_one_caller_class(Type controller, string action, string policy)
  {
    PolicyOf(controller, action).Should().Be(policy);
  }

  public class RoutesData : TheoryData<Type, string, string>
  {
    public RoutesData()
    {
      foreach (var r in Routes)
        this.Add((Type)r[0], (string)r[1], (string)r[2]);
    }
  }

  private static AuthOption Settings()
  {
    var cfg = new ConfigurationBuilder()
      .AddYamlFile(
        Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "App", "Config", "settings.yaml")
      )
      .Build();
    return cfg.GetSection("Auth").Get<AuthOption>()!;
  }

  [Fact]
  public void Machine_policy_admits_only_the_tin_role_and_admin_policy_only_admin()
  {
    var p = Settings().Settings!.Policies!;
    p[AuthPolicies.OnlyTin].Target.Should().Equal("tin");
    p[AuthPolicies.OnlyTin].Type.Should().Be("All");
    p[AuthPolicies.OnlyAdmin].Target.Should().Equal("admin");
  }

  private static async Task<bool> Allowed(string policy, params string[] roles)
  {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddHttpContextAccessor();
    var auth = new AuthOption
    {
      Enabled = true,
      Settings = Settings().Settings!,
    };
    auth.Settings!.Issuer = "http://localhost:3001/oidc";
    auth.Settings.Audience = "https://api.test";
    auth.Settings.RequireHttpsMetadata = false;
    App.StartUp.Services.AuthService.AddAuthService(services, auth);
    await using var sp = services.BuildServiceProvider();
    var principal = new System.Security.Claims.ClaimsPrincipal(
      new System.Security.Claims.ClaimsIdentity(
        roles.Select(r => new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, r, System.Security.Claims.ClaimValueTypes.String, auth.Settings!.Issuer)),
        "test"
      )
    );
    var svc = sp.GetRequiredService<IAuthorizationService>();
    return (await svc.AuthorizeAsync(principal, null, policy)).Succeeded;
  }

  [Theory]
  [InlineData("OnlyTin", "tin", true)]
  [InlineData("OnlyTin", "admin", false)]
  [InlineData("OnlyAdmin", "admin", true)]
  [InlineData("OnlyAdmin", "tin", false)]
  [InlineData("AdminOrTin", "admin", true)]
  [InlineData("AdminOrTin", "tin", true)]
  [InlineData("AdminOrTin", "user", false)]
  public async Task Fixture_identities_are_admitted_or_rejected_by_the_real_policies(
    string policy, string role, bool ok)
  {
    (await Allowed(policy, role)).Should().Be(ok);
  }

  // no route of any controller may use the shared AdminOrTin policy any more
  [Fact]
  public void No_route_uses_the_shared_policy()
  {
    var offenders = typeof(BookingController).Assembly
      .GetTypes()
      .Where(t => typeof(Microsoft.AspNetCore.Mvc.ControllerBase).IsAssignableFrom(t))
      .SelectMany(t => t.GetMethods().Select(m => (t, m)))
      .Where(x => x.m.GetCustomAttributes<AuthorizeAttribute>().Any(a => a.Policy == AuthPolicies.AdminOrTin))
      .Select(x => $"{x.t.Name}.{x.m.Name}")
      .ToArray();
    offenders.Should().BeEmpty();
  }

  // route-level admission over fixture identities: for every former dual route the
  // machine entry admits only tin and the admin entry admits only admin
  [Theory]
  [InlineData(typeof(BookingController), "Complete", "MachineComplete")]
  [InlineData(typeof(BookingController), "Revert", "MachineRevert")]
  [InlineData(typeof(BookingController), "CountStatus", "MachineCountStatus")]
  [InlineData(typeof(WithdrawalController), "Approve", "MachineApprove")]
  [InlineData(typeof(WithdrawalController), "Reconcile", "MachineReconcile")]
  public async Task Each_former_dual_route_admits_exactly_one_caller_class(Type c, string admin, string machine)
  {
    var adminPolicy = PolicyOf(c, admin)!;
    var machinePolicy = PolicyOf(c, machine)!;
    (await Allowed(adminPolicy, "admin")).Should().BeTrue();
    (await Allowed(adminPolicy, "tin")).Should().BeFalse();
    (await Allowed(machinePolicy, "tin")).Should().BeTrue();
    (await Allowed(machinePolicy, "admin")).Should().BeFalse();
  }
}
