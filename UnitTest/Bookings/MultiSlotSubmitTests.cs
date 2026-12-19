using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using App.Modules.Bookings.API.V1;
using App.Modules.Bookings.Data;
using Domain.Booking;
using FluentAssertions;

namespace UnitTest.Bookings;

// Multi-slot plan section 4.1: optional alternativeTimes / together on a submit-lines or quote-lines line, the shared
// gate, the one-ticket duplicate scope and the idempotency compatibility of ordinary requests.
public class MultiSlotSubmitTests
{
  private static readonly SlotAdmission On = new(MultiSlot: true, PartyTogether: true);
  private static TimeOnly T(int h, int m = 0) => new(h, m);

  // a line of one passenger at 08:00 plus these extra departures
  private static BookingSubmitLine Multi(string passport = "P123", bool together = false, params TimeOnly[] alternatives) =>
    BookingSubmitTests.Line(passport) with { AlternativeTimes = alternatives.Length == 0 ? null : alternatives, Together = together };

  private static BookingSubmitLine At(string passport, TimeOnly time, params TimeOnly[] alternatives) =>
    Multi(passport, false, alternatives) with
    { Booking = BookingSubmitTests.Line(passport).Booking with { Time = time } };

  private static async Task<IReadOnlyList<string>> QuoteProblems(BookingSubmitTests.Rig r, BookingSubmitLine line,
    SlotAdmission? slots = null)
  {
    var quote = (await r.Service.Quote("user", [line], null, 10, slots)).Get();
    return quote.Lines.Single().Problems;
  }

  // ---- storing the request ----

  [Fact]
  public async Task AlternativesAreKeptInTheCustomersOrderWithTheLastRequestedTime()
  {
    var r = new BookingSubmitTests.Rig();
    (await r.Submit([Multi("P123", false, T(9), T(7, 30))], slots: On)).IsSuccess().Should().BeTrue();
    var record = r.Created.Single();
    record.Time.Should().Be(T(8));
    record.SlotOptions.Should().Equal(T(8), T(9), T(7, 30));
    record.LastSlotTime.Should().Be(T(9));
    record.PartyId.Should().BeNull();
    r.Parties.Should().Be(0);
  }

  [Fact]
  public async Task AnOrdinaryLineCarriesNoFeatureFieldsAndNeverTouchesTheGuardOrAParty()
  {
    var r = new BookingSubmitTests.Rig();
    (await r.Submit()).IsSuccess().Should().BeTrue();
    var record = r.Created.Single();
    record.SlotOptions.Should().BeNull();
    record.LastSlotTime.Should().BeNull();
    record.PartyId.Should().BeNull();
    r.Parties.Should().Be(0);
    r.GuardReads.Should().Be(0);
    // the duplicate check sees the plain record, exactly as before
    r.Checked.Single().SlotOptions.Should().BeNull();
    r.Checked.Single().PartyId.Should().BeNull();
  }

  [Fact]
  public async Task TogetherLinesShareOnePartyRowAndEveryBookingPointsAtIt()
  {
    var r = new BookingSubmitTests.Rig();
    var lines = new[] { Multi("ONE", true, T(9)), Multi("TWO", true, T(9)) };
    (await r.Submit(lines, "20", slots: On)).IsSuccess().Should().BeTrue();
    r.Parties.Should().Be(1);
    r.Created.Should().HaveCount(2);
    r.Created.Select(c => c.PartyId).Distinct().Should().ContainSingle().Which.Should().NotBeNull();
    r.Created.Should().OnlyContain(c => c.SlotOptions!.Count == 2);
  }

  [Fact]
  public async Task ATogetherLineWithoutAlternativesIsAPartyRowWithoutSlotOptions()
  {
    var r = new BookingSubmitTests.Rig();
    (await r.Submit([Multi("ONE", true), Multi("TWO", true)], "20", slots: On)).IsSuccess().Should().BeTrue();
    r.Created.Should().OnlyContain(c => c.PartyId != null && c.SlotOptions == null && c.LastSlotTime == null);
  }

  [Fact]
  public async Task OrdinaryAndMultiSlotLinesCanShareOneSubmitWithDisjointTimes()
  {
    var r = new BookingSubmitTests.Rig();
    var evening = At("P123", T(18));
    (await r.Submit([Multi("P123", false, T(9)), evening], "20", slots: On)).IsSuccess().Should().BeTrue();
    r.Created.Select(c => c.SlotOptions).Should().SatisfyRespectively(a => a.Should().Equal(T(8), T(9)), b => b.Should().BeNull());
  }

  // ---- the gate (plan 4.1.1) ----

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task RefusedAlternativesDoNotCreateCartDuplicatesForAnOrdinaryLine(bool on)
  {
    var r = new BookingSubmitTests.Rig();
    var lines = new[] { Multi("P123", false, T(9)), At("P123", T(9)) };
    var quote = (await r.Service.Quote("user", lines, null, 10, on ? On : SlotAdmission.Off)).Get();
    if (on)
      quote.Lines.Should().OnlyContain(x => x.Problems.Contains("duplicate_line"));
    else
    {
      quote.Lines[0].Problems.Should().Equal("multi_slot_unavailable");
      quote.Lines[1].Problems.Should().BeEmpty();
    }
  }

  [Fact]
  public async Task AnAlternativeThatPassesItsCutoffDuringPricingIsNotCreated()
  {
    var r = new BookingSubmitTests.Rig();
    var cutoff = new DateTimeOffset(BookingPurchaseTiming.DepartureUtc(BookingSubmitTests.Travel, T(6))).AddHours(-2);
    r.Time.Now = cutoff.AddSeconds(-1);
    r.PriceAt = time =>
    {
      if (time == T(6)) r.Time.Now = cutoff.AddSeconds(1);
      return 10m;
    };
    var result = await r.Submit([Multi("P123", false, T(6))], slots: On);
    ((BookingSubmitException)result.FailureOrDefault()!).Lines.Single().Problems.Should().Equal("past_cutoff");
    r.Creates.Should().Be(0);
  }

  [Fact]
  public async Task AlternativesNeedTheMultiSlotGate()
  {
    var r = new BookingSubmitTests.Rig();
    (await QuoteProblems(r, Multi("P123", false, T(9)))).Should().Equal("multi_slot_unavailable");
    (await QuoteProblems(r, Multi("P123", false, T(9)), new SlotAdmission(false, false))).Should().Equal("multi_slot_unavailable");
    var result = await r.Submit([Multi("P123", false, T(9))]);
    ((BookingSubmitException)result.FailureOrDefault()!).Lines.Single().Problems.Should().Equal("multi_slot_unavailable");
    r.Creates.Should().Be(0);
    r.Stored.Should().Be(0);
  }

  [Fact]
  public async Task TogetherNeedsThePartyGateEvenWhenMultiSlotIsOn()
  {
    var r = new BookingSubmitTests.Rig();
    var multiOnly = new SlotAdmission(MultiSlot: true, PartyTogether: false);
    (await QuoteProblems(r, Multi("P123", true, T(9)), multiOnly)).Should().Equal("party_unavailable");
    (await QuoteProblems(r, Multi("P123", true), multiOnly)).Should().Equal("party_unavailable");
    // alternatives alone are fine with only the multi-slot gate
    (await QuoteProblems(r, Multi("P123", false, T(9)), multiOnly)).Should().BeEmpty();
  }

  [Fact]
  public async Task ARefusedGateNeverEvaluatesTheExtraTimes()
  {
    var r = new BookingSubmitTests.Rig { Runs = false };
    // not_running comes from the first time only: the flag is off so nothing is learned about 09:00
    var seen = new List<TimeOnly>();
    r.PriceAt = t => { seen.Add(t); return 10; };
    (await QuoteProblems(r, Multi("P123", false, T(9)))).Should().BeEquivalentTo("not_running", "multi_slot_unavailable");
    seen.Should().Equal(T(8));
  }

  [Fact]
  public async Task TheDatabasePassportGuardIsReadInsideTheSubmitAndOffRefusesEveryFeatureLine()
  {
    var r = new BookingSubmitTests.Rig { GuardOn = false };
    var result = await r.Submit([Multi("P123", false, T(9))], slots: On);
    r.GuardReads.Should().Be(1);
    ((BookingSubmitException)result.FailureOrDefault()!).Lines.Single().Problems.Should().Equal("multi_slot_unavailable");
    r.Creates.Should().Be(0);
    // ordinary lines of the same submit are not affected
    r = new BookingSubmitTests.Rig { GuardOn = false };
    (await r.Submit([BookingSubmitTests.Line()], slots: On)).IsSuccess().Should().BeTrue();
    r.GuardReads.Should().Be(0);
  }

  [Fact]
  public async Task FeatureLinesAreCardOnly()
  {
    var r = new BookingSubmitTests.Rig();
    var notCard = On with { CardPayment = false };
    (await QuoteProblems(r, Multi("P123", false, T(9)), notCard)).Should().Equal("payment_method_unavailable");
    (await QuoteProblems(r, Multi("P123", true), notCard)).Should().Equal("payment_method_unavailable");
    // an ordinary line is untouched by the payment channel
    (await QuoteProblems(r, BookingSubmitTests.Line(), notCard)).Should().BeEmpty();
  }

  // ---- how many times ----

  [Fact]
  public async Task AtMostThreeTimesPerLine()
  {
    var r = new BookingSubmitTests.Rig();
    (await QuoteProblems(r, Multi("P123", false, T(9), T(10)), On)).Should().BeEmpty();
    (await QuoteProblems(r, Multi("P123", false, T(9), T(10), T(11)), On)).Should().Equal("too_many_slots");
  }

  [Fact]
  public async Task TheConfiguredMaximumCanOnlyLowerTheLimit()
  {
    var r = new BookingSubmitTests.Rig();
    (await QuoteProblems(r, Multi("P123", false, T(9), T(10)), On with { MaxSlotsPerLine = 2 })).Should().Equal("too_many_slots");
    (await QuoteProblems(r, Multi("P123", false, T(9)), On with { MaxSlotsPerLine = 2 })).Should().BeEmpty();
    // a larger configured value never lifts the plan's 0-2 alternatives
    (await QuoteProblems(r, Multi("P123", false, T(9), T(10), T(11)), On with { MaxSlotsPerLine = 9 })).Should().Equal("too_many_slots");
  }

  [Fact]
  public async Task AnEmptyAlternativeListIsAnOrdinaryLine()
  {
    var r = new BookingSubmitTests.Rig();
    var line = BookingSubmitTests.Line() with { AlternativeTimes = [] };
    line.IsFeature.Should().BeFalse();
    (await QuoteProblems(r, line)).Should().BeEmpty();
    (await r.Submit([line])).IsSuccess().Should().BeTrue();
    r.Created.Single().SlotOptions.Should().BeNull();
  }

  // ---- every time must run and be before its cutoff ----

  [Fact]
  public async Task EveryTimeMustBeBeforeItsOwnCutoff()
  {
    var r = new BookingSubmitTests.Rig();
    // 04:30 Singapore on the travel day: 08:00 is 3.5 h away, 06:00 only 1.5 h
    r.Time.Now = new DateTimeOffset(2050, 5, 31, 20, 30, 0, TimeSpan.Zero);
    (await QuoteProblems(r, Multi("P123", false, T(9)), On)).Should().BeEmpty();
    (await QuoteProblems(r, Multi("P123", false, T(6)), On)).Should().Equal("past_cutoff");
    r.Creates.Should().Be(0);
  }

  [Fact]
  public async Task EveryTimeMustRunInTheTimetable()
  {
    var r = new BookingSubmitTests.Rig { Runs = false };
    (await QuoteProblems(r, Multi("P123", false, T(9)), On)).Should().Contain("not_running");
  }

  [Fact]
  public async Task AnAlternativeMissingFromTheTimetableOrExcludedThatDayIsNotRunning()
  {
    // the timetable runs 08:00, 09:00 and 09:30 ...
    var r = new BookingSubmitTests.Rig { Timetable = [T(8), T(9), T(9, 30)] };
    (await QuoteProblems(r, Multi("P123", false, T(9), T(9, 30)), On)).Should().BeEmpty();
    // ... 10:00 is not in it
    (await QuoteProblems(r, Multi("P123", false, T(10)), On)).Should().Equal("not_running");
    // ... and a schedule exclusion removes 09:30 for that day only
    r.Excluded = [T(9, 30)];
    (await QuoteProblems(r, Multi("P123", false, T(9)), On)).Should().BeEmpty();
    (await QuoteProblems(r, Multi("P123", false, T(9, 30)), On)).Should().Equal("not_running");
    // the first choice itself still counts
    r.Excluded = [T(8)];
    (await QuoteProblems(r, Multi("P123", false, T(9)), On)).Should().Equal("not_running");
  }

  // ---- duplicates ----

  [Fact]
  public async Task ADuplicateTimeInsideALineIsADuplicateLine()
  {
    var r = new BookingSubmitTests.Rig();
    (await QuoteProblems(r, Multi("P123", false, T(9), T(9)), On)).Should().Contain("duplicate_line");
    (await QuoteProblems(r, Multi("P123", false, T(8)), On)).Should().Contain("duplicate_line");
  }

  [Fact]
  public async Task CartLinesOfOnePassportMayNotShareAnyRequestedTime()
  {
    var r = new BookingSubmitTests.Rig();
    // 08:00+09:00 vs 09:00+10:00 overlap on 09:00, in either order
    var a = Multi("P123", false, T(9));
    var b = At("P123", T(9), T(10));
    var quote = (await r.Service.Quote("user", [a, b], null, 10, On)).Get();
    quote.Lines.Should().OnlyContain(l => l.Problems.Contains("duplicate_line"));
    // an ordinary line landing on an alternative of another line collides too
    var third = At("p123", T(9));
    quote = (await r.Service.Quote("user", [a, third], null, 10, On)).Get();
    quote.Lines.Should().OnlyContain(l => l.Problems.Contains("duplicate_line"));
    var result = await r.Submit([a, b], "20", slots: On);
    ((BookingSubmitException)result.FailureOrDefault()!).Lines.Should().OnlyContain(l => l.Problems.Contains("duplicate_line"));
    r.Creates.Should().Be(0);
  }

  [Fact]
  public async Task FeatureOverlapComparesPassportsNormalizedButOrdinaryPairsKeepTheOldExactMatch()
  {
    var r = new BookingSubmitTests.Rig();
    // a feature line against an ordinary one: " ab-12 3" and "AB123" are the same passport
    var quote = (await r.Service.Quote("user", [Multi(" ab-12 3", false, T(9)), At("AB123", T(9))], null, 10, On)).Get();
    quote.Lines.Should().OnlyContain(l => l.Problems.Contains("duplicate_line"));
    // two ordinary lines still compare only case-insensitively (today's rule)
    quote = (await r.Service.Quote("user", [At("AB-123", T(9)), At("AB123", T(9))], null, 10, On)).Get();
    quote.Lines.Should().OnlyContain(l => !l.Problems.Contains("duplicate_line"));
    quote = (await r.Service.Quote("user", [At("ab123", T(9)), At("AB123", T(9))], null, 10, On)).Get();
    quote.Lines.Should().OnlyContain(l => l.Problems.Contains("duplicate_line"));
  }

  [Theory]
  [InlineData("a1234567")]
  [InlineData(" A123 4567 ")]
  [InlineData("A1234-567")]
  [InlineData("X\t9-9 8")]
  public void TheDomainPassportNormalizationMatchesThePassportKey(string passport) =>
    SubmitService.NormalizedPassport(passport).Should().Be(PassportKeyer.Normalize(passport));

  [Fact]
  public async Task DisjointRequestsOfOnePassportStayAllowed()
  {
    var r = new BookingSubmitTests.Rig();
    var morning = Multi("P123", false, T(9), T(9, 30));
    var evening = At("P123", T(18));
    var quote = (await r.Service.Quote("user", [morning, evening], null, 10, On)).Get();
    quote.Lines.Should().OnlyContain(l => l.Problems.Count == 0);
    (await r.Submit([morning, evening], "20", slots: On)).IsSuccess().Should().BeTrue();
  }

  [Fact]
  public async Task DifferentPassportsMayShareEveryTime()
  {
    var r = new BookingSubmitTests.Rig();
    var quote = (await r.Service.Quote("user", [Multi("ONE", false, T(9)), Multi("TWO", false, T(9))], null, 10, On)).Get();
    quote.Lines.Should().OnlyContain(l => l.Problems.Count == 0);
  }

  [Fact]
  public async Task StoredBookingsAreCheckedAgainstTheRequestedSetNotJustTheFirstTime()
  {
    var r = new BookingSubmitTests.Rig { Existing = true };
    (await QuoteProblems(r, Multi("P123", false, T(9)), On)).Should().Equal("already_booked");
    var checkedRecord = r.Checked.Single();
    // the repository decides from the record: requested set in SlotOptions, feature-ness from SlotOptions/PartyId
    checkedRecord.SlotOptions.Should().Equal(T(8), T(9));
    checkedRecord.Time.Should().Be(T(8));
  }

  [Fact]
  public async Task ATogetherLineIsAFeatureLineForTheStoredCheckEvenWithOneTime()
  {
    var r = new BookingSubmitTests.Rig { Existing = true };
    (await QuoteProblems(r, Multi("P123", true), On)).Should().Equal("already_booked");
    r.Checked.Single().SlotOptions.Should().BeNull();
    r.Checked.Single().PartyId.Should().NotBeNull();
  }

  [Fact]
  public async Task AnOrdinaryLineIsCheckedWithItsPlainRecordSoTheLegacyRuleStaysExact()
  {
    var r = new BookingSubmitTests.Rig { Existing = true };
    var line = BookingSubmitTests.Line();
    (await QuoteProblems(r, line)).Should().Equal("already_booked");
    r.Checked.Single().Should().BeSameAs(line.Booking);
  }

  // ---- priority ----

  [Fact]
  public async Task PriorityIsUnavailableOnFeatureLines()
  {
    var r = new BookingSubmitTests.Rig();
    (await QuoteProblems(r, Multi("P123", false, T(9)) with { Priority = true, ExpectedCost = "12" }, On))
      .Should().Contain("priority_unavailable");
    (await QuoteProblems(r, Multi("P123", true) with { Priority = true, ExpectedCost = "12" }, On))
      .Should().Contain("priority_unavailable");
    r.PriorityCount = 99; // the cap is never consulted for a feature line
    (await QuoteProblems(r, Multi("P123", false, T(9)) with { Priority = true }, On)).Should().NotContain("priority_full");
  }

  [Fact]
  public async Task OrdinaryPriorityIsUntouchedByTheGate()
  {
    var r = new BookingSubmitTests.Rig();
    var quote = (await r.Service.Quote("user", [BookingSubmitTests.Line("P1", true, "12")], null, 10, On)).Get();
    quote.Lines[0].PriorityFee.Should().Be(2);
    quote.Lines[0].Problems.Should().BeEmpty();
  }

  // ---- prices ----

  [Fact]
  public async Task EveryTimeMustQuoteTheSameFinalPriceAndTheQuoteListsThem()
  {
    var r = new BookingSubmitTests.Rig { PriceAt = t => t == T(9) ? 12 : 10 };
    var quote = (await r.Service.Quote("user", [Multi("P123", false, T(9))], null, 10, On)).Get();
    quote.Lines.Single().Problems.Should().Equal("slots_price_differs");
    quote.Lines.Single().SlotPrices.Should().Equal(new BookingSlotPrice("08:00:00", "10"), new BookingSlotPrice("09:00:00", "12"));
    var result = await r.Submit([Multi("P123", false, T(9))], slots: On);
    ((BookingSubmitException)result.FailureOrDefault()!).Lines.Single().Problems.Should().Contain("slots_price_differs");
    r.Creates.Should().Be(0);
  }

  [Fact]
  public async Task OnePriceIsQuotedOnceAndStoredOnce()
  {
    var r = new BookingSubmitTests.Rig();
    var quote = (await r.Service.Quote("user", [Multi("P123", false, T(9), T(10))], null, 10, On)).Get();
    quote.Total.Should().Be("10");
    quote.Lines.Single().Problems.Should().BeEmpty();
    quote.Lines.Single().SlotPrices!.Select(p => (p.Time, p.Cost)).Should().Equal(("08:00:00", "10"), ("09:00:00", "10"), ("10:00:00", "10"));
    (await r.Submit([Multi("P123", false, T(9), T(10))], slots: On)).IsSuccess().Should().BeTrue();
    r.Creates.Should().Be(1);
  }

  [Fact]
  public async Task AnOrdinaryQuoteHasNoSlotPricesAndItsJsonIsUnchanged()
  {
    var r = new BookingSubmitTests.Rig();
    var quote = (await r.Service.Quote("user", [BookingSubmitTests.Line()], null, 10, On)).Get();
    quote.Lines.Single().SlotPrices.Should().BeNull();
    JsonSerializer.Serialize(quote).Should().NotContain("SlotPrices");
    JsonSerializer.Serialize(new BookingSlotPrice("08:00:00", "10")).Should().Be("{\"Time\":\"08:00:00\",\"Cost\":\"10\"}");
  }

  // ---- together (plan 4.1.7) ----

  [Fact]
  public async Task TogetherLinesMustShareTheSameTimeSet()
  {
    var r = new BookingSubmitTests.Rig();
    var quote = (await r.Service.Quote("user", [Multi("ONE", true, T(9)), Multi("TWO", true, T(10))], null, 10, On)).Get();
    quote.Lines.Should().OnlyContain(l => l.Problems.Contains("party_mismatch"));
    var result = await r.Submit([Multi("ONE", true, T(9)), Multi("TWO", true, T(10))], "20", slots: On);
    ((BookingSubmitException)result.FailureOrDefault()!).Lines.Should().OnlyContain(l => l.Problems.Contains("party_mismatch"));
    r.Parties.Should().Be(0);
    r.Creates.Should().Be(0);
  }

  [Fact]
  public async Task TogetherLinesMustShareDateAndDirection()
  {
    var r = new BookingSubmitTests.Rig();
    var other = Multi("TWO", true, T(9));
    other = other with { Booking = other.Booking with { Direction = Domain.Timings.TrainDirection.JToW } };
    var quote = (await r.Service.Quote("user", [Multi("ONE", true, T(9)), other], null, 10, On)).Get();
    quote.Lines.Should().OnlyContain(l => l.Problems.Contains("party_mismatch"));
    var nextDay = Multi("TWO", true, T(9));
    nextDay = nextDay with { Booking = nextDay.Booking with { Date = BookingSubmitTests.Travel.AddDays(1) } };
    quote = (await r.Service.Quote("user", [Multi("ONE", true, T(9)), nextDay], null, 10, On)).Get();
    quote.Lines.Should().OnlyContain(l => l.Problems.Contains("party_mismatch"));
  }

  [Fact]
  public async Task TheTimeSetIsComparedAsASetNotAnOrder()
  {
    var r = new BookingSubmitTests.Rig();
    // 08:00,09:00 and 09:00,08:00 are the same set; the first choice differs per passenger
    var one = Multi("ONE", true, T(9));
    var two = At("TWO", T(9), T(8)) with { Together = true };
    var quote = (await r.Service.Quote("user", [one, two], null, 10, On)).Get();
    quote.Lines.Should().OnlyContain(l => !l.Problems.Contains("party_mismatch"));
  }

  [Fact]
  public async Task OrdinaryLinesNeverCountAsPartyMismatch()
  {
    var r = new BookingSubmitTests.Rig();
    var quote = (await r.Service.Quote("user", [Multi("ONE", true, T(9)), At("TWO", T(18))], null, 10, On)).Get();
    quote.Lines.Should().OnlyContain(l => l.Problems.Count == 0);
  }

  // ---- locks and replay ----

  [Fact]
  public async Task SlotLocksAreTakenForEveryTimeOfEveryLine()
  {
    var r = new BookingSubmitTests.Rig();
    (await r.Submit([Multi("P123", false, T(9), T(10))], slots: On)).IsSuccess().Should().BeTrue();
    r.SubmissionStub.Calls.Select(c => c.Name).Should().ContainInOrder("LockUser", "Get", "LockSlots", "LockPassportGuard", "AlreadyBooked", "Create");
    var locked = (IReadOnlyList<BookingSubmitLine>)r.SubmissionStub.Calls.Single(c => c.Name == "LockSlots").Args[0]!;
    BookingSlots.RequestedTimes(SubmitService.FeatureRecord(locked.Single(), null)).Should().Equal(T(8), T(9), T(10));
  }

  [Fact]
  public void TheSlotLockCoversEveryRequestedTimeOfARecordInOneSortedKeyList()
  {
    var record = BookingSubmitTests.Line().Booking with { SlotOptions = [T(9), T(8)], LastSlotTime = T(9) };
    BookingSlots.RequestedTimes(record).Should().Equal(T(8), T(9));
    BookingSlots.IsFeature(record).Should().BeTrue();
    BookingSlots.IsFeature(BookingSubmitTests.Line().Booking).Should().BeFalse();
    BookingSlots.IsFeature(BookingSubmitTests.Line().Booking with { PartyId = Guid.NewGuid() }).Should().BeTrue();
    BookingSlots.RequestedTimes(BookingSubmitTests.Line().Booking).Should().Equal(T(8));
  }

  [Fact]
  public async Task ARetryOfAFeatureSubmitReplaysWithoutANewPartyOrBooking()
  {
    var r = new BookingSubmitTests.Rig();
    var lines = new[] { Multi("ONE", true, T(9)), Multi("TWO", true, T(9)) };
    var first = (await r.Submit(lines, "20", slots: On)).Get();
    var second = (await r.Submit(lines, "20", slots: On)).Get();
    second.Should().BeEquivalentTo(first);
    r.Parties.Should().Be(1);
    r.Creates.Should().Be(2);
    // even with the gate now off: a replay answers before any validation
    var off = (await r.Submit(lines, "20", slots: SlotAdmission.Off)).Get();
    off.Should().BeEquivalentTo(first);
  }

  // ---- request hash compatibility (plan 4.1.6) ----

  private const string OldRequestJson =
    "{\"Lines\":[{\"Date\":\"01-06-2050\",\"Time\":\"08:00:00\",\"Direction\":\"WToJ\",\"Passenger\":"
    + "{\"FullName\":\"Test Passenger\",\"Gender\":\"M\",\"PassportExpiry\":\"01-01-2060\",\"PassportNumber\":\"P123\"},"
    + "\"Priority\":false,\"ExpectedCost\":\"10\"}],\"ExpectedTotal\":\"10\"}";

  private static BookingLineReq OrdinaryLine() => new("01-06-2050", "08:00:00", "WToJ",
    new BookingPassengerReq("Test Passenger", "M", "01-01-2060", "P123"), ExpectedCost: "10");

  [Fact]
  public void AnOrdinaryRequestHashesToExactlyTheBytesItDidBeforeTheNewFields()
  {
    var req = new SubmitBookingLinesReq([OrdinaryLine()], "10");
    // the JSON of the pre-multi-slot record, written out by hand from its old property list
    Encoding.UTF8.GetString(JsonSerializer.SerializeToUtf8Bytes(req)).Should().Be(OldRequestJson);
    req.RequestHash().Should().Be(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(OldRequestJson))));
    // snapshot: a pre-deploy retry must keep replaying
    req.RequestHash().Should().Be("5F24F68FE11E83074023E737D0E8C555078EAF63D0A7AD8ABA62B7DA6B797DEF");
  }

  [Fact]
  public void AnAbsentOrFalseTogetherAndANullAlternativeListAreOmittedFromTheHash()
  {
    var plain = new SubmitBookingLinesReq([OrdinaryLine()], "10").RequestHash();
    new SubmitBookingLinesReq([OrdinaryLine() with { Together = false, AlternativeTimes = null }], "10").RequestHash().Should().Be(plain);
    // sent over the wire without the fields, the model binds them to the same absent values
    var wire = JsonSerializer.Deserialize<SubmitBookingLinesReq>(OldRequestJson)!;
    wire.RequestHash().Should().Be(plain);
  }

  [Fact]
  public void AFeatureRequestHashesDifferentlyFromTheOrdinaryOne()
  {
    var plain = new SubmitBookingLinesReq([OrdinaryLine()], "10").RequestHash();
    new SubmitBookingLinesReq([OrdinaryLine() with { AlternativeTimes = ["09:00:00"] }], "10").RequestHash().Should().NotBe(plain);
    new SubmitBookingLinesReq([OrdinaryLine() with { Together = true }], "10").RequestHash().Should().NotBe(plain);
    JsonSerializer.Serialize(OrdinaryLine() with { AlternativeTimes = ["09:00:00"], Together = true })
      .Should().Contain("\"AlternativeTimes\":[\"09:00:00\"]").And.Contain("\"Together\":true");
  }

  [Fact]
  public void TheLineRequestMapsToTheDomainLine()
  {
    var line = (OrdinaryLine() with { AlternativeTimes = ["09:00:00", "10:30:00"], Together = true }).ToDomain();
    line.AlternativeTimes.Should().Equal(T(9), T(10, 30));
    line.Together.Should().BeTrue();
    line.RequestedTimes.Should().Equal(T(8), T(9), T(10, 30));
    OrdinaryLine().ToDomain().AlternativeTimes.Should().BeNull();
    (OrdinaryLine() with { AlternativeTimes = [] }).ToDomain().AlternativeTimes.Should().BeNull();
  }

  [Fact]
  public async Task AlternativeTimesMustBeWellFormedAndBounded()
  {
    var validator = new SubmitBookingLinesReqValidator();
    var ok = new SubmitBookingLinesReq([OrdinaryLine() with { AlternativeTimes = ["09:00:00"] }], "10");
    (await validator.ValidateAsync(ok)).IsValid.Should().BeTrue();
    var bad = new SubmitBookingLinesReq([OrdinaryLine() with { AlternativeTimes = ["9am"] }], "10");
    (await validator.ValidateAsync(bad)).IsValid.Should().BeFalse();
    var many = new SubmitBookingLinesReq([OrdinaryLine() with { AlternativeTimes = Enumerable.Range(0, 11).Select(i => $"{i + 9:00}:00:00").ToArray() }], "10");
    (await validator.ValidateAsync(many)).IsValid.Should().BeFalse();
    (await validator.ValidateAsync(new SubmitBookingLinesReq([OrdinaryLine()], "10"))).IsValid.Should().BeTrue();
  }
}
