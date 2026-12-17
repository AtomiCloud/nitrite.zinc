using System.Text.Json;
using CSharp_Result;
using Domain.Booking;
using Domain.Passenger;
using Domain.Pii;
using Domain.User;
using Domain.Withdrawal;
using FluentAssertions;

namespace UnitTest.Pii;

// reveal / scoped doors / audit list over the real pipeline: routes, policies,
// validation, problem bodies, status codes.
public class PiiControllerHttpTests : IAsyncLifetime
{
  private readonly ManualClock clock = new(new DateTimeOffset(2026, 12, 17, 3, 0, 0, TimeSpan.Zero));
  private readonly FakePiiAuditRepository audit;
  private PiiHost host = null!;
  private WithdrawStatus withdrawStatus = WithdrawStatus.Pending;
  private BookStatus bookStatus = BookStatus.RequireManualIntervention;

  public PiiControllerHttpTests()
  {
    this.audit = new FakePiiAuditRepository(this.clock);
  }

  public async Task InitializeAsync()
  {
    var users = StubProxy.Of<IUserService>(s =>
      s.On(
        nameof(IUserService.GetById),
        a => Done.Of(a[0] is PiiKit.Victim or PiiKit.Staff or PiiKit.Other
          ? (User?)new User { Principal = PiiKit.UserOf((string)a[0]!), Wallet = null! }
          : null)
      )
    );
    var passengers = StubProxy.Of<IPassengerService>(s =>
      s.On(nameof(IPassengerService.Search), _ => Done.Of((IEnumerable<PassengerPrincipal>)[PiiKit.PassengerPrincipalOf()]))
    );
    var bookings = StubProxy.Of<IBookingService>(s =>
      s.On(nameof(IBookingService.Search), _ => Done.Of((IEnumerable<BookingPrincipal>)[PiiKit.BookingPrincipalOf()]))
        .On(
          nameof(IBookingService.Get),
          _ =>
          {
            var b = PiiKit.BookingOf();
            return Done.Of(
              (Domain.Booking.Booking?)b with
              {
                Principal = b.Principal with { Status = new BookingStatus { Status = this.bookStatus, CompletedAt = null } },
              }
            );
          }
        )
    );
    var withdrawals = StubProxy.Of<IWithdrawalService>(s =>
      s.On(
        nameof(IWithdrawalService.Get),
        _ => Done.Of(
          (Domain.Withdrawal.Withdrawal?)new Domain.Withdrawal.Withdrawal
          {
            Principal = new WithdrawalPrincipal
            {
              Id = Guid.NewGuid(),
              CreatedAt = DateTime.UtcNow,
              Status = new WithdrawalStatus { Status = this.withdrawStatus },
              Record = new WithdrawalRecord { Amount = 20m, Method = WithdrawalMethod.PayNow, PayNowNumber = "91234567" },
              Complete = null,
              Payout = null,
            },
            Wallet = null!,
            User = PiiKit.UserOf(PiiKit.Victim),
            Completer = null,
          }
        )
      )
    );
    var storage = StubProxy.Of<IBookingStorage>(s =>
      s.On(nameof(IBookingStorage.Get), a => Done.Of($"https://files.test/{a[0]}?sig=1"))
    );
    var reveal = new PiiRevealService(users, passengers, bookings, this.audit, this.clock);
    var scoped = new PiiScopedAccessService(users, withdrawals, bookings, this.audit, this.clock);
    this.host = await PiiHost.Start(reveal, scoped, storage);
  }

  public async Task DisposeAsync() => await this.host.DisposeAsync();

  private Task<(int Status, JsonElement Body, string Raw, HttpResponseMessage Response)> Reveal(
    string username,
    string? sub = PiiKit.Staff,
    string roles = "admin",
    string reason = "Customer asked via support ticket 4411",
    string subject = PiiKit.Victim
  ) =>
    this.host.Send(HttpMethod.Post, $"/api/v1.0/User/{subject}/pii/reveal", sub, roles, new { username, reason });

  [Fact]
  public async Task Reveal_returns_the_unmasked_bundle_of_that_user_only()
  {
    var (status, body, _, res) = await this.Reveal(PiiKit.VictimUsername);

    status.Should().Be(200);
    body.GetProperty("subjectUserId").GetString().Should().Be(PiiKit.Victim);
    body.GetProperty("email").GetString().Should().Be(PiiKit.VictimEmail);
    body.GetProperty("passengers")[0].GetProperty("fullName").GetString().Should().Be(PiiKit.VictimName);
    body.GetProperty("passengers")[0].GetProperty("passportNumber").GetString().Should().Be(PiiKit.VictimPassport);
    var booking = body.GetProperty("bookings")[0];
    booking.GetProperty("passengers")[0].GetProperty("fullName").GetString().Should().Be(PiiKit.VictimName);
    booking.GetProperty("ticketLink").GetString().Should().Be("https://files.test/tickets/a.pdf?sig=1");
    body.GetProperty("bookingsTruncated").GetBoolean().Should().BeFalse();
    DateTime.Parse(body.GetProperty("expiresAt").GetString()!).Should()
      .BeAfter(DateTime.Parse(body.GetProperty("revealedAt").GetString()!));
    res.Headers.CacheControl!.NoStore.Should().BeTrue("a reveal is never cached");
  }

  [Fact]
  public async Task Reveal_with_a_wrong_username_is_a_403_with_the_declared_problem_type_and_leaks_nothing()
  {
    var (status, body, raw, _) = await this.Reveal("somebody-else");

    status.Should().Be(403);
    body.GetProperty("type").GetString().Should().EndWith("/v1/reveal_username_mismatch");
    body.GetProperty("data").GetProperty("code").GetString().Should().Be("reveal_username_mismatch");
    raw.Should().NotContain(PiiKit.VictimUsername).And.NotContain(PiiKit.VictimName).And.NotContain(PiiKit.VictimEmail);
  }

  [Fact]
  public async Task Reveal_of_an_unknown_user_returns_the_same_403_body_as_a_wrong_username()
  {
    var (Status, Body, Raw, Response) = await this.Reveal("nope");
    var unknown = await this.Reveal("nope", subject: "ghost-9");

    unknown.Status.Should().Be(403);
    // everything but the per-request trace id is identical
    static string Shape(JsonElement e) =>
      string.Join("|", e.GetProperty("type").GetString(), e.GetProperty("title").GetString(), e.GetProperty("detail").GetString(), e.GetProperty("data").GetRawText());
    Shape(unknown.Body).Should().Be(Shape(Body));
  }

  [Fact]
  public async Task The_sixth_attempt_is_a_429_with_retry_after_and_the_declared_problem_type()
  {
    for (var i = 0; i < 5; i++)
      await this.Reveal("nope");

    var (status, body, _, res) = await this.Reveal(PiiKit.VictimUsername);

    status.Should().Be(429);
    body.GetProperty("type").GetString().Should().EndWith("/v1/reveal_rate_limited");
    var data = body.GetProperty("data");
    data.GetProperty("code").GetString().Should().Be("reveal_rate_limited");
    data.GetProperty("limit").GetInt32().Should().Be(5);
    data.GetProperty("windowMinutes").GetInt32().Should().Be(10);
    data.GetProperty("retryAfterSeconds").GetInt32().Should().BeGreaterThan(0);
    res.Headers.RetryAfter!.Delta!.Value.TotalSeconds.Should().BeGreaterThan(0);
  }

  [Theory]
  [InlineData("", "a good enough reason")]
  [InlineData("meiling", "tiny")]
  [InlineData("meiling", "")]
  public async Task Reveal_with_a_bad_body_is_a_400_and_writes_no_audit_row(string username, string reason)
  {
    var (status, _, _, _) = await this.Reveal(username, reason: reason);

    status.Should().Be(400);
    this.audit.Rows.Should().BeEmpty();
  }

  [Fact]
  public async Task Reveal_reason_over_500_characters_is_rejected()
  {
    var (status, _, _, _) = await this.Reveal("meiling", reason: new string('x', 501));

    status.Should().Be(400);
  }

  [Theory]
  [InlineData("", "tin")]
  [InlineData("", "")]
  public async Task Only_admins_may_reveal(string roles, string _)
  {
    var (status, _, raw, _) = await this.Reveal(PiiKit.VictimUsername, sub: PiiKit.Other, roles: roles);

    status.Should().Be(403);
    raw.Should().NotContain(PiiKit.VictimName);
    this.audit.Rows.Should().BeEmpty();
  }

  [Fact]
  public async Task The_machine_caller_cannot_reveal()
  {
    var (status, _, _, _) = await this.Reveal(PiiKit.VictimUsername, sub: "tin-bot", roles: "tin");

    status.Should().Be(403);
  }

  [Fact]
  public async Task An_anonymous_caller_cannot_reveal()
  {
    var (status, _, _, _) = await this.Reveal(PiiKit.VictimUsername, sub: null);

    status.Should().BeOneOf(401, 403);
  }

  [Fact]
  public async Task Revealing_your_own_account_is_a_200_without_an_audit_row()
  {
    var (status, body, _, _) = await this.Reveal("whatever", subject: PiiKit.Staff);

    status.Should().Be(200);
    body.GetProperty("subjectUserId").GetString().Should().Be(PiiKit.Staff);
    this.audit.Rows.Should().BeEmpty();
  }

  // ---- audit list ----

  [Fact]
  public async Task Audit_list_shows_every_attempt_with_ids_only_newest_first_and_no_personal_data()
  {
    await this.Reveal("nope");
    this.clock.Advance(TimeSpan.FromMinutes(1));
    await this.Reveal(PiiKit.VictimUsername);

    var (status, body, raw, _) = await this.host.Get("/api/v1.0/Admin/pii-audit", PiiKit.Staff, "admin");

    status.Should().Be(200);
    body.GetProperty("total").GetInt32().Should().Be(2);
    body.GetProperty("page").GetInt32().Should().Be(1);
    body.GetProperty("pageSize").GetInt32().Should().Be(50);
    var items = body.GetProperty("items");
    items[0].GetProperty("outcome").GetString().Should().Be("Success");
    items[1].GetProperty("outcome").GetString().Should().Be("Mismatch");
    items[0].GetProperty("actorUserId").GetString().Should().Be(PiiKit.Staff);
    items[0].GetProperty("subjectUserId").GetString().Should().Be(PiiKit.Victim);
    items[0].GetProperty("kind").GetString().Should().Be("UsernameReveal");
    items[0].GetProperty("reason").GetString().Should().Be("Customer asked via support ticket 4411");
    raw.Should().NotContain(PiiKit.VictimName).And.NotContain(PiiKit.VictimPassport).And.NotContain(PiiKit.VictimEmail);
    raw.Should().NotContain("requesterIp").And.NotContain("203.");
  }

  [Fact]
  public async Task Audit_list_filters_by_subject_actor_kind_and_time()
  {
    await this.Reveal(PiiKit.VictimUsername);
    this.clock.Advance(TimeSpan.FromHours(1));
    await this.host.Send(HttpMethod.Post, $"/api/v1.0/Withdrawal/{Guid.NewGuid()}/payout-details", PiiKit.Other, "admin");

    var (Status, Body, Raw, Response) = await this.host.Get($"/api/v1.0/Admin/pii-audit?subjectUserId={PiiKit.Victim}", PiiKit.Staff, "admin");
    var byActor = await this.host.Get($"/api/v1.0/Admin/pii-audit?actorUserId={PiiKit.Other}", PiiKit.Staff, "admin");
    var byKind = await this.host.Get("/api/v1.0/Admin/pii-audit?kind=ManualPayout", PiiKit.Staff, "admin");
    var byTime = await this.host.Get("/api/v1.0/Admin/pii-audit?from=2026-12-17T03:30:00Z", PiiKit.Staff, "admin");
    var none = await this.host.Get("/api/v1.0/Admin/pii-audit?actorUserId=nobody", PiiKit.Staff, "admin");

    Body.GetProperty("total").GetInt32().Should().Be(2);
    byActor.Body.GetProperty("total").GetInt32().Should().Be(1);
    byKind.Body.GetProperty("items")[0].GetProperty("withdrawalId").ValueKind.Should().Be(JsonValueKind.String);
    byTime.Body.GetProperty("total").GetInt32().Should().Be(1);
    none.Body.GetProperty("items").GetArrayLength().Should().Be(0);
  }

  [Theory]
  [InlineData("?page=0")]
  [InlineData("?kind=Nonsense")]
  [InlineData("?from=2026-12-18T00:00:00Z&to=2026-12-17T00:00:00Z")]
  public async Task Audit_list_rejects_bad_queries(string query)
  {
    var (status, _, _, _) = await this.host.Get("/api/v1.0/Admin/pii-audit" + query, PiiKit.Staff, "admin");

    status.Should().Be(400);
  }

  [Fact]
  public async Task Audit_list_is_admin_only_and_read_only()
  {
    var (Status, Body, Raw, Response) = await this.host.Get("/api/v1.0/Admin/pii-audit", PiiKit.Victim, "");
    var tin = await this.host.Get("/api/v1.0/Admin/pii-audit", "tin-bot", "tin");
    var put = await this.host.Send(HttpMethod.Put, "/api/v1.0/Admin/pii-audit", PiiKit.Staff, "admin", new { });
    var del = await this.host.Send(HttpMethod.Delete, "/api/v1.0/Admin/pii-audit", PiiKit.Staff, "admin");

    Status.Should().Be(403);
    tin.Status.Should().Be(403);
    put.Status.Should().BeOneOf(404, 405);
    del.Status.Should().BeOneOf(404, 405);
  }

  // ---- scoped doors ----

  [Fact]
  public async Task Payout_details_returns_the_number_while_manual_payout_is_needed_and_audits_it()
  {
    var (status, body, _, res) = await this.host.Send(
      HttpMethod.Post, $"/api/v1.0/Withdrawal/{Guid.NewGuid()}/payout-details", PiiKit.Staff, "admin");

    status.Should().Be(200);
    body.GetProperty("payNowNumber").GetString().Should().Be("91234567");
    body.GetProperty("userId").GetString().Should().Be(PiiKit.Victim);
    res.Headers.CacheControl!.NoStore.Should().BeTrue();
    this.audit.Rows.Should().ContainSingle().Which.Record.Reason.Should().Be("manual payout");
  }

  [Fact]
  public async Task Payout_details_for_a_completed_withdrawal_is_a_409_with_the_declared_problem()
  {
    this.withdrawStatus = WithdrawStatus.Completed;

    var (status, body, raw, _) = await this.host.Send(
      HttpMethod.Post, $"/api/v1.0/Withdrawal/{Guid.NewGuid()}/payout-details", PiiKit.Staff, "admin");

    status.Should().Be(409);
    body.GetProperty("type").GetString().Should().EndWith("/v1/pii_scope_not_applicable");
    body.GetProperty("data").GetProperty("scope").GetString().Should().Be("manual_payout");
    raw.Should().NotContain("91234567");
    this.audit.Rows.Should().ContainSingle().Which.Record.Outcome.Should().Be(PiiRevealOutcome.NotApplicable);
  }

  [Fact]
  public async Task Payout_details_is_admin_only()
  {
    var (Status, Body, Raw, Response) = await this.host.Send(HttpMethod.Post, $"/api/v1.0/Withdrawal/{Guid.NewGuid()}/payout-details", PiiKit.Victim, "");
    var tin = await this.host.Send(HttpMethod.Post, $"/api/v1.0/Withdrawal/{Guid.NewGuid()}/payout-details", "tin-bot", "tin");

    Status.Should().Be(403);
    tin.Status.Should().Be(403);
    Raw.Should().NotContain("91234567");
  }

  [Fact]
  public async Task Booking_access_returns_passenger_and_ticket_for_manual_intervention()
  {
    var (status, body, _, _) = await this.host.Send(
      HttpMethod.Post, $"/api/v1.0/Booking/{Guid.NewGuid()}/pii/access", PiiKit.Staff, "admin",
      new { purpose = "manual_intervention" });

    status.Should().Be(200);
    body.GetProperty("passenger").GetProperty("fullName").GetString().Should().Be(PiiKit.VictimName);
    body.GetProperty("passenger").GetProperty("passportNumber").GetString().Should().Be(PiiKit.VictimPassport);
    body.GetProperty("ticketLink").GetString().Should().Be("https://files.test/tickets/a.pdf?sig=1");
    body.GetProperty("purpose").GetString().Should().Be("manual_intervention");
    this.audit.Rows.Should().ContainSingle().Which.Record.Reason.Should().Be("manual intervention");
  }

  [Fact]
  public async Task Booking_access_in_the_wrong_status_is_a_409_and_gives_no_details()
  {
    this.bookStatus = BookStatus.Completed;

    var (status, body, raw, _) = await this.host.Send(
      HttpMethod.Post, $"/api/v1.0/Booking/{Guid.NewGuid()}/pii/access", PiiKit.Staff, "admin",
      new { purpose = "manual_intervention" });

    status.Should().Be(409);
    body.GetProperty("data").GetProperty("scope").GetString().Should().Be("manual_intervention");
    raw.Should().NotContain(PiiKit.VictimName).And.NotContain(PiiKit.VictimPassport);
  }

  [Fact]
  public async Task Booking_access_rejects_an_unknown_purpose()
  {
    var (status, _, _, _) = await this.host.Send(
      HttpMethod.Post, $"/api/v1.0/Booking/{Guid.NewGuid()}/pii/access", PiiKit.Staff, "admin",
      new { purpose = "curiosity" });

    status.Should().Be(400);
    this.audit.Rows.Should().BeEmpty();
  }

  [Fact]
  public async Task Booking_access_is_admin_only()
  {
    var (Status, Body, Raw, Response) = await this.host.Send(
      HttpMethod.Post, $"/api/v1.0/Booking/{Guid.NewGuid()}/pii/access", PiiKit.Victim, "", new { purpose = "ticket_repair" });
    var tin = await this.host.Send(
      HttpMethod.Post, $"/api/v1.0/Booking/{Guid.NewGuid()}/pii/access", "tin-bot", "tin", new { purpose = "ticket_repair" });

    Status.Should().Be(403);
    tin.Status.Should().Be(403);
  }
}
