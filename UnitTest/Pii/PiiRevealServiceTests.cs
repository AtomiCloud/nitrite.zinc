using CSharp_Result;
using Domain.Booking;
using Domain.Exceptions;
using Domain.Passenger;
using Domain.Pii;
using Domain.User;
using FluentAssertions;

namespace UnitTest.Pii;

public class PiiRevealServiceTests
{
  private readonly ManualClock clock = new(new DateTimeOffset(2026, 12, 17, 3, 0, 0, TimeSpan.Zero));
  private readonly FakePiiAuditRepository audit;
  private readonly PiiRevealService service;
  private readonly IUserService users;

  public PiiRevealServiceTests()
  {
    this.audit = new FakePiiAuditRepository(this.clock);
    this.users = StubProxy.Of<IUserService>(s =>
      s.On(nameof(IUserService.GetById), a => Done.Of((User?)Known((string)a[0]!)))
    );
    var passengers = StubProxy.Of<IPassengerService>(s =>
      s.On(
        nameof(IPassengerService.Search),
        a => Done.Of((IEnumerable<PassengerPrincipal>)[PiiKit.PassengerPrincipalOf(((PassengerSearch)a[0]!).UserId!)])
      )
    );
    var bookings = StubProxy.Of<IBookingService>(s =>
      s.On(
        nameof(IBookingService.Search),
        a =>
        {
          var q = (BookingSearch)a[0]!;
          return Done.Of(
            (IEnumerable<BookingPrincipal>)
              Enumerable.Range(0, this.BookingCount).Select(_ => PiiKit.BookingPrincipalOf(q.UserId!)).ToArray()
          );
        }
      )
    );
    this.service = new PiiRevealService(this.users, passengers, bookings, this.audit, this.clock);
  }

  private int BookingCount { get; set; } = 2;

  private static User? Known(string id) =>
    id is PiiKit.Victim or PiiKit.Staff or PiiKit.Other
      ? new User { Principal = PiiKit.UserOf(id), Wallet = null! }
      : null;

  private PiiRevealRequest Req(string username = PiiKit.VictimUsername, string subject = PiiKit.Victim, string actor = PiiKit.Staff) =>
    new()
    {
      ActorUserId = actor,
      SubjectUserId = subject,
      Username = username,
      Reason = "  Customer emailed support about a booking  ",
      RequesterIp = "203.0.113.9",
    };

  [Fact]
  public async Task Matching_username_reveals_only_that_users_data_and_writes_a_success_row()
  {
    var request = this.Req();

    var result = await this.service.Reveal(request);

    var bundle = result.SuccessOrDefault()!;
    bundle.SubjectUserId.Should().Be(PiiKit.Victim);
    bundle.Email.Should().Be(PiiKit.VictimEmail);
    bundle.Passengers.Should().ContainSingle().Which.Record.PassportNumber.Should().Be(PiiKit.VictimPassport);
    bundle.Bookings.Should().HaveCount(2);
    bundle.Bookings.Should().OnlyContain(b => b.Passenger.FullName == PiiKit.VictimName);
    bundle.ExpiresAt.Should().Be(bundle.RevealedAt + PiiRevealPolicy.RevealTtl);
    this.audit.Rows.Should().ContainSingle();
    var row = this.audit.Rows[0].Record;
    row.Outcome.Should().Be(PiiRevealOutcome.Success);
    row.ActorUserId.Should().Be(PiiKit.Staff);
    row.ActorUsername.Should().Be(PiiKit.Staff);
    row.SubjectUserId.Should().Be(PiiKit.Victim);
    row.Reason.Should().Be("Customer emailed support about a booking", "the reason is stored trimmed");
    row.RequesterIp.Should().Be("203.0.113.9");
  }

  [Theory]
  [InlineData("MEILING")]
  [InlineData("MeiLing")]
  [InlineData("meiling2")]
  [InlineData("meilin")]
  [InlineData("mei ling")]
  [InlineData("")]
  public async Task Username_must_match_exactly_case_sensitive(string typed)
  {
    var result = await this.service.Reveal(this.Req(typed));

    result.FailureOrDefault().Should().BeOfType<PiiRevealMismatchException>();
    this.audit.Rows.Should().ContainSingle().Which.Record.Outcome.Should().Be(PiiRevealOutcome.Mismatch);
  }

  [Fact]
  public async Task Only_the_ends_of_the_typed_username_are_trimmed()
  {
    var padded = await this.service.Reveal(this.Req("  meiling \t"));

    padded.IsSuccess().Should().BeTrue();
    this.audit.Rows.Clear();

    var inner = await this.service.Reveal(this.Req("mei ling"));

    inner.FailureOrDefault().Should().BeOfType<PiiRevealMismatchException>();
  }

  [Fact]
  public async Task Unknown_user_fails_exactly_like_a_wrong_username_and_is_audited()
  {
    var unknown = await this.service.Reveal(this.Req(subject: "ghost-9"));
    var wrong = await this.service.Reveal(this.Req("nope"));

    unknown.FailureOrDefault().Should().BeOfType<PiiRevealMismatchException>();
    wrong.FailureOrDefault().Should().BeOfType<PiiRevealMismatchException>();
    unknown.FailureOrDefault()!.Message.Should().Be(wrong.FailureOrDefault()!.Message);
    this.audit.Rows.Select(r => r.Record.Outcome).Should().AllBeEquivalentTo(PiiRevealOutcome.Mismatch);
    this.audit.Rows.Select(r => r.Record.SubjectUserId).Should().Contain("ghost-9");
  }

  [Fact]
  public async Task Sixth_attempt_in_ten_minutes_is_rate_limited_even_with_the_right_username()
  {
    for (var i = 0; i < PiiRevealPolicy.AttemptLimit; i++)
      await this.service.Reveal(this.Req("wrong"));
    this.clock.Advance(TimeSpan.FromMinutes(4));

    var sixth = await this.service.Reveal(this.Req());

    var limited = sixth.FailureOrDefault().Should().BeOfType<PiiRevealRateLimitedException>().Subject;
    limited.Limit.Should().Be(5);
    limited.WindowMinutes.Should().Be(10);
    limited.RetryAfterSeconds.Should().Be(6 * 60, "the oldest attempt leaves the window in 6 minutes");
    this.audit.Rows.Last().Record.Outcome.Should().Be(PiiRevealOutcome.RateLimited);
  }

  [Fact]
  public async Task Rate_limited_attempts_do_not_extend_the_lockout_and_the_window_slides()
  {
    for (var i = 0; i < PiiRevealPolicy.AttemptLimit; i++)
      await this.service.Reveal(this.Req("wrong"));
    await this.service.Reveal(this.Req());
    await this.service.Reveal(this.Req());
    this.clock.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));

    var after = await this.service.Reveal(this.Req());

    after.IsSuccess().Should().BeTrue();
  }

  [Fact]
  public async Task The_limit_is_per_staff_member()
  {
    for (var i = 0; i < PiiRevealPolicy.AttemptLimit; i++)
      await this.service.Reveal(this.Req("wrong"));

    var other = await this.service.Reveal(this.Req(actor: PiiKit.Other));

    other.IsSuccess().Should().BeTrue();
  }

  [Fact]
  public async Task Revealing_your_own_id_is_a_no_op_without_an_audit_row_or_username_check()
  {
    var own = this.Req(username: "anything", subject: PiiKit.Staff, actor: PiiKit.Staff);

    var result = await this.service.Reveal(own);

    result.SuccessOrDefault()!.SubjectUserId.Should().Be(PiiKit.Staff);
    this.audit.Rows.Should().BeEmpty();
  }

  [Fact]
  public async Task A_failed_audit_write_fails_the_reveal_and_returns_nothing()
  {
    this.audit.FailWrites = true;

    var result = await this.service.Reveal(this.Req());

    result.IsFailure().Should().BeTrue();
    result.FailureOrDefault().Should().BeOfType<InvalidOperationException>();
    this.audit.Rows.Should().BeEmpty();
  }

  [Fact]
  public async Task Bookings_are_capped_to_the_newest_two_hundred_and_say_so()
  {
    this.BookingCount = PiiRevealPolicy.MaxBookings + 1;

    var result = await this.service.Reveal(this.Req());

    var bundle = result.SuccessOrDefault()!;
    bundle.Bookings.Should().HaveCount(PiiRevealPolicy.MaxBookings);
    bundle.BookingsTruncated.Should().BeTrue();
  }

  [Fact]
  public async Task Audit_rows_hold_ids_and_the_reason_but_none_of_the_customers_details()
  {
    await this.service.Reveal(this.Req());
    await this.service.Reveal(this.Req("wrong"));

    var dump = System.Text.Json.JsonSerializer.Serialize(this.audit.Rows);

    dump.Should().NotContain(PiiKit.VictimName);
    dump.Should().NotContain(PiiKit.VictimPassport);
    dump.Should().NotContain(PiiKit.VictimEmail);
    dump.Should().NotContain("wrong", "the typed username is never stored");
  }
}
