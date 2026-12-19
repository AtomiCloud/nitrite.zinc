using CSharp_Result;
using Domain.Passenger;
using FluentAssertions;

namespace UnitTest.Pii;

// The saved-passenger list through the real pipeline. The rule: a viewer ALWAYS sees their OWN passengers
// unmasked, whatever their role (staff included); staff reading ANOTHER user's passengers see them masked;
// a customer only ever gets their own. (Regression guard: an admin once saw "TEST M****** D****" in the booking
// form's saved passengers; those were another user's rows, correctly masked. Own rows were never masked.)
public class PiiPassengerSelfTests : IAsyncLifetime
{
  private const string Admin = "admin";
  private const string NoRole = "";

  // each owner has their own name and passport, so a leak of either is visible in the raw response
  private const string StaffName = "NG BEE LIAN";
  private const string StaffPassport = "P1000001A";
  private const string StaffNameMasked = "NG B** L***";
  private const string StaffPassportMasked = "P10****1A";
  private const string VictimNameMasked = "LIM M** L***";
  private const string VictimPassportMasked = "E76****1B";

  private PiiHost host = null!;

  public async Task InitializeAsync()
  {
    var all = new[]
    {
      new PassengerPrincipal
      {
        Id = Guid.NewGuid(),
        UserId = PiiKit.Staff,
        Record = PiiKit.PassengerOf(StaffName, StaffPassport),
      },
      PiiKit.PassengerPrincipalOf(PiiKit.Victim),
    };
    // like the real service: an unfiltered read returns every user's rows, a scoped one only that user's
    var passengers = StubProxy.Of<IPassengerService>(s =>
      s.On(
        nameof(IPassengerService.Search),
        a =>
        {
          var userId = ((PassengerSearch)a[0]!).UserId;
          return Done.Of((IEnumerable<PassengerPrincipal>)all.Where(p => userId == null || p.UserId == userId).ToArray());
        }
      )
    );
    this.host = await PiiHost.Start(passengers);
  }

  public async Task DisposeAsync() => await this.host.DisposeAsync();

  private static (string UserId, string Name, string Passport)[] Rows(System.Text.Json.JsonElement body) =>
    [
      .. body
        .EnumerateArray()
        .Select(p =>
          (
            p.GetProperty("userId").GetString()!,
            p.GetProperty("fullName").GetString()!,
            p.GetProperty("passportNumber").GetString()!
          )
        )
        .OrderBy(r => r.Item1),
    ];

  [Fact]
  public async Task Staff_see_their_own_passenger_unmasked_and_another_users_masked_in_the_same_list()
  {
    var (status, body, raw, _) = await this.host.Get("/api/v1.0/Passenger", PiiKit.Staff, Admin);

    status.Should().Be(200);
    Rows(body)
      .Should()
      .Equal(
        (PiiKit.Staff, StaffName, StaffPassport),
        (PiiKit.Victim, VictimNameMasked, VictimPassportMasked)
      );
    raw.Should().NotContain(PiiKit.VictimName).And.NotContain(PiiKit.VictimPassport);
  }

  [Fact]
  public async Task Staff_asking_for_their_own_user_get_only_their_rows_unmasked()
  {
    var (status, body, raw, _) = await this.host.Get($"/api/v1.0/Passenger?userId={PiiKit.Staff}", PiiKit.Staff, Admin);

    status.Should().Be(200);
    Rows(body).Should().Equal((PiiKit.Staff, StaffName, StaffPassport));
    raw.Should().NotContain(PiiKit.VictimName).And.NotContain(PiiKit.VictimPassport).And.NotContain(VictimNameMasked);
  }

  [Fact]
  public async Task Staff_asking_for_another_user_get_only_that_users_rows_masked()
  {
    var (status, body, raw, _) = await this.host.Get($"/api/v1.0/Passenger?userId={PiiKit.Victim}", PiiKit.Staff, Admin);

    status.Should().Be(200);
    Rows(body).Should().Equal((PiiKit.Victim, VictimNameMasked, VictimPassportMasked));
    raw.Should().NotContain(PiiKit.VictimName).And.NotContain(PiiKit.VictimPassport).And.NotContain(StaffName);
  }

  [Fact]
  public async Task A_customer_sees_their_own_passengers_unmasked()
  {
    var (status, body, raw, _) = await this.host.Get($"/api/v1.0/Passenger?userId={PiiKit.Victim}", PiiKit.Victim, NoRole);

    status.Should().Be(200);
    Rows(body).Should().Equal((PiiKit.Victim, PiiKit.VictimName, PiiKit.VictimPassport));
    raw.Should().NotContain(StaffName).And.NotContain(StaffPassport).And.NotContain(StaffNameMasked);
  }

  [Fact]
  public async Task A_customer_cannot_read_another_users_passengers_at_all()
  {
    var (status, _, raw, _) = await this.host.Get($"/api/v1.0/Passenger?userId={PiiKit.Staff}", PiiKit.Victim, NoRole);

    status.Should().Be(403);
    raw.Should().NotContain(StaffName).And.NotContain(StaffPassport).And.NotContain(StaffNameMasked).And.NotContain(StaffPassportMasked);
  }
}
