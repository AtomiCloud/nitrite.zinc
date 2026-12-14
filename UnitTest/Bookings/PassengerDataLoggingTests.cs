using FluentAssertions;
using Xunit;

namespace UnitTest.Bookings;

// Passenger names and passport data must never reach the logs: repositories that handle them log ids only.
public class PassengerDataLoggingTests
{
  private static string Root()
  {
    var d = new DirectoryInfo(AppContext.BaseDirectory);
    while (d != null && !Directory.Exists(Path.Combine(d.FullName, "App", "Modules")))
      d = d.Parent;
    return d?.FullName ?? throw new InvalidOperationException("repo root not found");
  }

  public static TheoryData<string> Files =>
    new()
    {
      "App/Modules/Bookings/Data/BookingRepository.cs",
      "App/Modules/Passengers/Data/PassengerRepository.cs",
    };

  [Theory]
  [MemberData(nameof(Files))]
  public void NoLogLineWritesTheWholeRecordOfAPassengerOrBooking(string file)
  {
    var text = File.ReadAllText(Path.Combine(Root(), file));

    text.Should().NotContain("{@Record}", "the record carries passenger name and passport number");
    text.Should().NotContain("record.ToJson()");
    text.Should().NotContain("record?.ToJson()");
    text.Should().NotContain("v2.ToJson()");
  }

  [Fact]
  public void NoLogLineWritesSearchFiltersOrRecipientAddresses()
  {
    var root = Root();
    File.ReadAllText(Path.Combine(root, "App/Modules/Bookings/Data/BookingRepository.cs")).Should().NotContain("{@Search}");
    File.ReadAllText(Path.Combine(root, "App/Modules/Passengers/Data/PassengerRepository.cs")).Should().NotContain("{@Search}");
    File.ReadAllText(Path.Combine(root, "App/StartUp/Smtp/SmtpClient.cs")).Should().NotContain("{To}");
    File.ReadAllText(Path.Combine(root, "App/Modules/Bookings/Data/BookingEmailNotifierAdapter.cs")).Should().NotContain("({Email})");
  }

  [Fact]
  public void NewLedgerTextNeverQuotesAPassengerName()
  {
    var g = new Domain.Transaction.TransactionGenerator();
    var rec = new Domain.Booking.BookingRecord
    {
      Passenger = new Domain.Passenger.PassengerRecord { FullName = "Zed Zebra", Gender = Domain.Passenger.PassengerGender.M, PassportNumber = "P1", PassportExpiry = new DateOnly(2030, 1, 1) },
      Direction = Domain.Timings.TrainDirection.WToJ,
      Date = new DateOnly(2030, 1, 1),
      Time = new TimeOnly(8, 0),
    };
    foreach (var t in new[] { g.CreateBooking(10m, rec), g.CreateCardBooking(10m, rec), g.PriorityFeeCharge(1m, rec), g.RefundPriorityFee(1m, rec) })
      t.Description.Should().NotContain("Zed");
  }

  [Fact]
  public void TheBuyingRouteIsRobotOnly()
  {
    var m = typeof(App.Modules.Bookings.API.V1.BookingController).GetMethod("Buying")!;
    var a = m.GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true)
      .Cast<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>()
      .Single();
    a.Policy.Should().Be(App.StartUp.Registry.AuthPolicies.OnlyTin);
  }
}
