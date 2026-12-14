using System.Reflection;
using App.Modules.Bookings.API.V1;
using App.Modules.Payments.API.V1;
using App.Modules.Schedules.API.V1;
using App.StartUp.Options.Auth;
using App.StartUp.Registry;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Configuration;

namespace UnitTest.Auth;

// ZINC-N02 (environments §0.7 C4): each route has ONE caller class. Machine-only
// routes (helium schedule writes, tin KTMB ledger feeds) reject user tokens;
// admin-only routes reject the M2M "tin" role.
public class CallerClassPolicyTests
{
  private static string? PolicyOf(Type controller, string action)
  {
    var m = controller.GetMethod(action) ?? throw new InvalidOperationException(action);
    return m.GetCustomAttribute<AuthorizeAttribute>()?.Policy;
  }

  public static TheoryData<Type, string, string> Routes =>
    new()
    {
      { typeof(ScheduleController), "Update", AuthPolicies.OnlyTin },
      { typeof(ScheduleController), "BulkUpdate", AuthPolicies.OnlyTin },
      { typeof(BookingController), "MissingKtmbCost", AuthPolicies.OnlyTin },
      { typeof(BookingController), "MissingKtmbRefund", AuthPolicies.OnlyTin },
      { typeof(BookingController), "RecordKtmbRefund", AuthPolicies.OnlyTin },
      { typeof(BookingController), "GetKtmbCost", AuthPolicies.OnlyAdmin },
      { typeof(PaymentController), "SyncGatewayFees", AuthPolicies.OnlyAdmin },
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
}
