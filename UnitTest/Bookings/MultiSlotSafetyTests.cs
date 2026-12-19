using System.Text.Json;
using App.Modules.Bookings;
using App.Modules.Bookings.Data;
using App.Modules.Payments;
using App.StartUp.Database;
using App.StartUp.Options;
using Domain.Booking;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace UnitTest.Bookings;

// The pure parts of the multi-slot safety foundation: passport keys, the startup rule, the one gate, the
// Payment/features shape and the data <-> domain mapping of the new fields (multi-slot plan §3, §4.3, §4.6).
public class MultiSlotSafetyTests
{
  private static TimeOnly T(int h, int m = 0) => new(h, m);
  private static readonly string Secret = new('k', 40);

  private sealed class NoScope : IServiceScopeFactory
  {
    public int Calls;
    public IServiceScope CreateScope()
    {
      this.Calls++;
      throw new InvalidOperationException("A cancelled worker must never start a scope");
    }
  }

  [Fact]
  public async Task ACancelledWorkerNeverStartsASweep()
  {
    var scopes = new NoScope();
    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    using var worker = new MultiSlotSafetyWorker(scopes, Options.Create(new BookingOption()), TimeProvider.System,
      NullLogger<MultiSlotSafetyWorker>.Instance);
    await worker.StartAsync(cancelled.Token);
    worker.ExecuteTask.Should().NotBeNull();
    worker.ExecuteTask!.IsCompletedSuccessfully.Should().BeTrue();
    scopes.Calls.Should().Be(0);
  }

  // ---------------------------------------------------------------- passport keys

  [Fact]
  public void ThePassportKeyIsAKeyedHashOfTheNormalizedPassport()
  {
    var keyer = new PassportKeyer(Options.Create(new BookingOption { PassportKeySecret = Secret }));
    keyer.Configured.Should().BeTrue();
    var key = keyer.Key("A1234567")!;
    key.Should().HaveCount(32);
    keyer.Key(" a123 4567 ").Should().Equal(key);
    keyer.Key("A1234-567").Should().Equal(key);
    keyer.Key("A1234568").Should().NotEqual(key);
    // another secret gives another key: the key reveals nothing without the server secret
    new PassportKeyer(Options.Create(new BookingOption { PassportKeySecret = new string('z', 40) }))
      .Key("A1234567").Should().NotEqual(key);
    // never the plain passport or a plain hash of it
    key.Should().NotEqual(System.Security.Cryptography.SHA256.HashData("A1234567"u8.ToArray()));
  }

  [Fact]
  public void ABlankPassportOrAMissingSecretIsNotKeyed()
  {
    var keyer = new PassportKeyer(Options.Create(new BookingOption { PassportKeySecret = Secret }));
    keyer.Key("").Should().BeNull();
    keyer.Key("   ").Should().BeNull();
    keyer.Key(null).Should().BeNull();
    var off = new PassportKeyer(Options.Create(new BookingOption()));
    off.Configured.Should().BeFalse();
    off.Key("A1234567").Should().BeNull();
    new PassportKeyer(Options.Create(new BookingOption { PassportKeySecret = "short" })).Configured.Should().BeFalse();
  }

  // ---------------------------------------------------------------- startup rule

  [Theory]
  [InlineData(false, false, false, null, true)]
  [InlineData(true, false, false, null, false)]
  [InlineData(false, true, false, null, false)]
  [InlineData(true, true, true, null, false)] // confirmed without the secret
  [InlineData(true, true, true, "secret", true)]
  [InlineData(false, false, true, "secret", true)]
  [InlineData(false, false, false, "short", false)]
  public void StartupRefusesAFlagWithoutConfirmedAndConfirmedWithoutTheSecret(
    bool multiSlot,
    bool party,
    bool confirmed,
    string? secret,
    bool valid
  )
  {
    var o = new BookingOption
    {
      MultiSlotEnabled = multiSlot,
      PartyTogetherEnabled = party,
      SlotAwareBuyerConfirmed = confirmed,
      PassportKeySecret = secret == "secret" ? Secret : secret,
    };
    (o.MultiSlotConfigProblem() is null).Should().Be(valid);
  }

  [Fact]
  public void EveryFlagDefaultsOff()
  {
    var o = new BookingOption();
    o.MultiSlotEnabled.Should().BeFalse();
    o.PartyTogetherEnabled.Should().BeFalse();
    o.SlotAwareBuyerConfirmed.Should().BeFalse();
    o.MaxSlotsPerLine.Should().Be(3);
    o.SlotClosingBufferMinutes.Should().Be(120);
    o.MultiSlotConfigProblem().Should().BeNull();
  }

  // ---------------------------------------------------------------- the one gate

  private static PaymentOption Pay(bool card = true, bool cardBookings = true) =>
    new() { Card = new CardOption { Enabled = card, BookingsEnabled = cardBookings } };

  private static BookingOption Book(bool multi = true, bool party = true, bool confirmed = true, bool trip = true) =>
    new()
    {
      MultiSlotEnabled = multi,
      PartyTogetherEnabled = party,
      SlotAwareBuyerConfirmed = confirmed,
      MultiTripSubmitEnabled = trip,
      PassportKeySecret = Secret,
    };

  [Fact]
  public void TheGateNeedsEveryInput()
  {
    MultiSlotGate.Evaluate(Book(), Pay(), true).Should().Be(new SlotAdmission(true, true, 3));
    MultiSlotGate.Evaluate(Book(party: false), Pay(), true).Should().Be(new SlotAdmission(true, false, 3));
    MultiSlotGate.Evaluate(Book(), Pay(), false).Should().Be(SlotAdmission.Off, "the database guard is not ready");
    MultiSlotGate.Evaluate(Book(confirmed: false), Pay(), true).Should().Be(SlotAdmission.Off);
    MultiSlotGate.Evaluate(Book(multi: false), Pay(), true).Should().Be(SlotAdmission.Off, "partyTogether alone never opens submit");
    MultiSlotGate.Evaluate(Book(trip: false), Pay(), true).Should().Be(SlotAdmission.Off);
    MultiSlotGate.Evaluate(Book(), Pay(card: false), true).Should().Be(SlotAdmission.Off);
    MultiSlotGate.Evaluate(Book(), Pay(cardBookings: false), true).Should().Be(SlotAdmission.Off);
  }

  [Fact]
  public void TheGuardIsReadyOnlyWhenOnBothBackfillsAreStampedAndTheSecretMatches()
  {
    var at = DateTime.UtcNow;
    var id = Keyer().Identity;
    var other = new PassportKeyer(Options.Create(new BookingOption { PassportKeySecret = new string('z', 40) })).Identity;
    new MultiSlotSafetyState(true, at, at, id).Ready(id).Should().BeTrue();
    new MultiSlotSafetyState(true, at, at, id).Ready(other).Should().BeFalse("another secret partitions the keys");
    new MultiSlotSafetyState(true, at, at, id).Ready(null).Should().BeFalse();
    new MultiSlotSafetyState(true, at, at, null).Ready(id).Should().BeFalse();
    new MultiSlotSafetyState(false, at, at, id).Ready(id).Should().BeFalse();
    new MultiSlotSafetyState(true, null, at, id).Ready(id).Should().BeFalse();
    new MultiSlotSafetyState(true, at, null, id).Ready(id).Should().BeFalse();
  }

  private static PassportKeyer Keyer() => new(Options.Create(new BookingOption { PassportKeySecret = Secret }));

  [Fact]
  public void TheIdentityNamesTheSecretWithoutRevealingIt()
  {
    var a = Keyer();
    var b = Keyer();
    var c = new PassportKeyer(Options.Create(new BookingOption { PassportKeySecret = new string('z', 40) }));
    a.Identity.Should().HaveCount(PassportKeyer.IdentityLength).And.Equal(b.Identity);
    a.Identity.Should().NotEqual(c.Identity);
    a.Key("A1234567")!.Take(PassportKeyer.IdentityLength).Should().NotEqual(a.Identity!);
    new PassportKeyer(Options.Create(new BookingOption())).Identity.Should().BeNull();

    var row = new BookingData { Passenger = new BookingPassengerData { FullName = "P", Gender = 0, PassportExpiry = default, PassportNumber = "A1234567" } };
    a.Stamp(row);
    row.PassportKey.Should().Equal(a.Key("A1234567"));
    row.PassportKeyId.Should().Equal(a.Identity);
    row.Passenger.PassportNumber = "";
    a.Stamp(row);
    row.PassportKey.Should().BeNull();
    row.PassportKeyId.Should().BeNull();
  }

  [Fact]
  public void AKeyCountsOnlyWithTheGuardsIdentity()
  {
    var a = Keyer();
    var other = new PassportKeyer(Options.Create(new BookingOption { PassportKeySecret = new string('z', 40) }));
    var key = a.Key("A1")!;
    var on = new BookingMultiSlotSafety.GuardState(true, a.Identity);
    BookingMultiSlotSafety.EffectiveKey(key, a.Identity, on).Should().Equal(key);
    BookingMultiSlotSafety.EffectiveKey(key, other.Identity, on).Should().BeNull();
    BookingMultiSlotSafety.EffectiveKey(key, null, on).Should().BeNull();
    BookingMultiSlotSafety.EffectiveKey(null, a.Identity, on).Should().BeNull();
    BookingMultiSlotSafety.EffectiveKey(key, a.Identity, new BookingMultiSlotSafety.GuardState(false, a.Identity)).Should().BeNull();
    BookingMultiSlotSafety.EffectiveKey(key, a.Identity, new BookingMultiSlotSafety.GuardState(true, null)).Should().BeNull();
  }

  [Fact]
  public async Task WithFlagsOffTheGateNeverTouchesTheDatabase()
  {
    using var probe = new ReadProbe();
    var gate = new MultiSlotGate(probe, Options.Create(Book(multi: false)), Options.Create(Pay()), Keyer(),
      Microsoft.Extensions.Logging.Abstractions.NullLogger<MultiSlotGate>.Instance);
    (await gate.Current()).Should().Be(SlotAdmission.Off);
    probe.ReadAttempts.Should().Be(0);
  }

  private sealed class ReadProbe() : MainDbContext(null!, NullLoggerFactory.Instance)
  {
    public int ReadAttempts;
    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
      this.ReadAttempts++;
      throw new InvalidOperationException("Observed an attempted guard read");
    }
  }

  [Fact]
  public async Task AnUnreadableGuardFailsClosed()
  {
    using var probe = new ReadProbe();
    var gate = new MultiSlotGate(probe, Options.Create(Book()), Options.Create(Pay()), Keyer(),
      Microsoft.Extensions.Logging.Abstractions.NullLogger<MultiSlotGate>.Instance);
    (await gate.Current()).Should().Be(SlotAdmission.Off);
    probe.ReadAttempts.Should().Be(1, "the flags-on failure path actually tried to read the guard");
  }

  // ---------------------------------------------------------------- Payment/features

  private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

  [Fact]
  public void FeaturesAreByteIdenticalToTodayWhenOff()
  {
    var res = new PaymentFeaturesRes(true, true, false, false, true);
    JsonSerializer.Serialize(res.WithSlots(SlotAdmission.Off), Web)
      .Should().Be(
        "{\"cardEnabled\":true,\"walletTopUp\":true,\"walletWithdrawal\":false,\"walletPurchase\":false,\"cardBookings\":true,\"payNowEnabled\":false,\"payNowBookings\":false,\"multiTripSubmit\":false,\"maxLinesPerSubmit\":0}");
  }

  [Fact]
  public void FeaturesAddOnlyTheFlagsThatAreOn()
  {
    var res = new PaymentFeaturesRes(true, true, false, false, true);
    var multi = JsonSerializer.Serialize(res.WithSlots(new SlotAdmission(true, false, 3)), Web);
    multi.Should().EndWith(",\"multiSlot\":true,\"maxSlotsPerLine\":3}");
    multi.Should().NotContain("partyTogether");
    JsonSerializer.Serialize(res.WithSlots(new SlotAdmission(true, true, 2)), Web)
      .Should().EndWith(",\"multiSlot\":true,\"partyTogether\":true,\"maxSlotsPerLine\":2}");
  }

  // ---------------------------------------------------------------- data <-> domain

  private static BookingData Row(TimeOnly[]? options = null, Guid? party = null, TimeOnly? pin = null) =>
    new()
    {
      Id = Guid.NewGuid(),
      Date = new DateOnly(2100, 1, 1),
      Time = T(8),
      Direction = App.Modules.Timings.Data.TimingMapper.ToData(Domain.Timings.TrainDirection.WToJ),
      SlotOptions = options,
      LastSlotTime = options?.Max(),
      PartyId = party,
      Party = party == null ? null : new BookingPartyData { Id = party.Value, PinnedTime = pin },
      BuyAttemptId = Guid.NewGuid(),
      PayStartedAt = DateTime.UtcNow,
      PayToken = Guid.NewGuid(),
      PassportKey = [1, 2, 3],
      Passenger = new BookingPassengerData
      {
        FullName = "Pax",
        Gender = 0,
        PassportExpiry = new DateOnly(2200, 1, 1),
        PassportNumber = "A1",
      },
    };

  [Fact]
  public void AnOrdinaryPrincipalCarriesNoNewField()
  {
    var p = Row().ToPrincipal();
    p.SlotOptions.Should().BeNull();
    p.PartyId.Should().BeNull();
    p.AcceptedTimes.Should().BeNull();
    p.PartyPinnedTime.Should().BeNull();
    p.BuyAttemptId.Should().BeNull("an ordinary row never exposes the feature attempt id");
    p.PayStartedAt.Should().BeNull();
    p.PayToken.Should().BeNull();
    p.LastSlotTime.Should().BeNull();
    p.PaymentAttemptId.Should().BeNull();
    p.Record.SlotOptions.Should().BeNull();
  }

  [Fact]
  public void AFeaturePrincipalExposesItsOptionsPinAndFence()
  {
    var multi = Row([T(8), T(9)]).ToPrincipal();
    multi.SlotOptions.Should().Equal(T(8), T(9));
    multi.AcceptedTimes.Should().Equal(T(8), T(9));
    multi.LastSlotTime.Should().Be(T(9));
    multi.BuyAttemptId.Should().NotBeNull();
    multi.PayStartedAt.Should().NotBeNull();
    multi.PayToken.Should().NotBeNull();

    var party = Guid.NewGuid();
    var pinned = Row([T(8), T(9)], party, T(9)).ToPrincipal();
    pinned.AcceptedTimes.Should().Equal(T(9));
    pinned.PartyPinnedTime.Should().Be(T(9));
    var partyOnly = Row(null, party, null).ToPrincipal();
    partyOnly.AcceptedTimes.Should().Equal(T(8));
    partyOnly.PartyId.Should().Be(party);
  }

  [Fact]
  public void RequestedTimesAndThePartyAreSetOnceAndNeverCleared()
  {
    var data = new BookingData();
    var record = new BookingRecord
    {
      Date = new DateOnly(2100, 1, 1),
      Time = T(8),
      Direction = Domain.Timings.TrainDirection.WToJ,
      Passenger = new Domain.Passenger.PassengerRecord
      {
        FullName = "Pax",
        Gender = Domain.Passenger.PassengerGender.F,
        PassportExpiry = new DateOnly(2200, 1, 1),
        PassportNumber = "A1",
      },
      SlotOptions = [T(8), T(9)],
      PartyId = Guid.NewGuid(),
    };
    data.UpdateData(record);
    data.SlotOptions.Should().Equal(T(8), T(9));
    data.LastSlotTime.Should().Be(T(9));
    var party = data.PartyId;
    // a record rebuilt without the fields (an older call site) can never turn the row ordinary
    data.UpdateData(record with { SlotOptions = null, LastSlotTime = null, PartyId = null, Time = T(9) });
    data.SlotOptions.Should().Equal(T(8), T(9));
    data.PartyId.Should().Be(party);
    data.Time.Should().Be(T(9));
    data.UpdateData(record with { SlotOptions = [T(10)] });
    data.SlotOptions.Should().Equal(T(8), T(9));
  }
}
