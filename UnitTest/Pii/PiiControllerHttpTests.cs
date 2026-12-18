using System.Text.Json;
using App.Modules.Bookings.API.V1;
using App.Modules.Pii;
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
  private readonly List<DateTime> linkExpiries = [];
  private int attached;
  private bool linksThrow;
  private bool bookingsFail;
  private object?[]? attachArgs;

  public PiiControllerHttpTests()
  {
    this.audit = new FakePiiAuditRepository(this.clock);
  }

  // behaves like the real service: refuses anything but Completed, then runs the
  // audit hook INSIDE the repair; a failing hook means nothing was repaired
  private async Task<Result<BookingPrincipal?>> Attach(object?[] a)
  {
    this.attachArgs = a;
    if (this.bookStatus != BookStatus.Completed)
      return new Domain.Exceptions.InvalidBookingOperationException("needs Completed", this.bookStatus, BookingOperations.AttachTicket);
    var repaired = PiiKit.BookingPrincipalOf();
    if (a[4] is Func<BookingPrincipal, Task<Result<Unit>>> hook)
    {
      var audited = await hook(repaired);
      if (audited.IsFailure())
        return audited.FailureOrDefault()!;
    }
    this.attached++;
    return repaired;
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
      s.On(
          nameof(IBookingService.Search),
          _ => this.bookingsFail
            ? Task.FromResult((Result<IEnumerable<BookingPrincipal>>)new InvalidOperationException("db down"))
            : Done.Of((IEnumerable<BookingPrincipal>)[PiiKit.BookingPrincipalOf()])
        )
        .On(
          nameof(IBookingService.AttachTicket),
          a => this.Attach(a)
        )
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
    var links = StubProxy.Of<IPiiTicketLinks>(s =>
      s.On(
        nameof(IPiiTicketLinks.Short),
        a =>
        {
          if (this.linksThrow)
            throw new InvalidOperationException("signer is down");
          this.linkExpiries.Add((DateTime)a[1]!);
          return Done.Of($"https://files.test/{a[0]}?sig=1");
        }
      )
    );
    var lookup = StubProxy.Of<IPiiSubjectLookup>(s =>
      s.On(
        nameof(IPiiSubjectLookup.UsernameOf),
        a => Done.Of(a[0] is PiiKit.Victim or PiiKit.Staff or PiiKit.Other ? (string?)PiiKit.UserOf((string)a[0]!).Record.Username : null)
      )
    );
    var attach = bookings;
    var enrich = StubProxy.Of<IBookingImageEnricher>(s =>
      s.On(nameof(IBookingImageEnricher.Enrich), a => Done.Of((BookingPrincipalRes)a[0]!))
    );
    this.audit.Lookup = lookup;
    var reveal = new PiiRevealService(lookup, users, passengers, bookings, this.audit, this.clock);
    var scoped = new PiiScopedAccessService(lookup, withdrawals, bookings, this.audit, this.clock);
    this.host = await PiiHost.Start(reveal, scoped, links, attach, enrich);
  }

  public async Task DisposeAsync() => await this.host.DisposeAsync();

  private Task<(int Status, JsonElement Body, string Raw, HttpResponseMessage Response)> Reveal(
    string username,
    string? sub = PiiKit.Staff,
    string roles = "admin",
    string reason = "support_request",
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
    var wrong = await this.Reveal("nope");
    var unknown = await this.Reveal("nope", subject: "ghost-9");

    unknown.Status.Should().Be(403);
    // everything but the per-request trace id is identical
    static string Shape(JsonElement e) =>
      string.Join("|", e.GetProperty("type").GetString(), e.GetProperty("title").GetString(), e.GetProperty("detail").GetString(), e.GetProperty("data").GetRawText());
    Shape(unknown.Body).Should().Be(Shape(wrong.Body));
  }

  [Fact]
  public async Task End_to_end_a_missing_user_and_a_wrong_name_take_the_same_time_over_http()
  {
    // each request is its own staff member so the rate limit never interferes
    static async Task<double> Median(PiiHost host, string subject, string username)
    {
      var samples = new List<double>();
      for (var i = 0; i < 120; i++)
      {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var res = await host.Send(
          HttpMethod.Post,
          $"/api/v1.0/User/{subject}/pii/reveal",
          $"staff-{i}",
          "admin",
          new { username, reason = "support_request" }
        );
        sw.Stop();
        res.Status.Should().Be(403);
        if (i >= 20)
          samples.Add(sw.Elapsed.TotalMilliseconds);
      }
      samples.Sort();
      return samples[samples.Count / 2];
    }

    var wrong = await Median(this.host, PiiKit.Victim, "meilinG");
    var missing = await Median(this.host, "ghost-9", "meilinG");

    (missing / wrong).Should().BeInRange(0.4, 2.5);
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
  [InlineData("", "support_request")]
  [InlineData("meiling", "tiny")]
  [InlineData("meiling", "")]
  [InlineData("meiling", "Customer emailed support")]
  public async Task Reveal_with_a_bad_body_is_a_400_and_leaves_a_counted_invalid_request_row(string username, string reason)
  {
    var (status, _, _, _) = await this.Reveal(username, reason: reason);

    status.Should().Be(400);
    var row = this.audit.Rows.Should().ContainSingle().Subject.Record;
    row.Reason.Should().Be("invalid_request");
    row.Outcome.Should().Be(PiiRevealOutcome.Mismatch);
  }

  [Fact]
  public async Task A_pasted_email_as_the_user_id_is_a_400_and_is_stored_only_as_a_reference()
  {
    var res = await this.host.Send(
      HttpMethod.Post,
      "/api/v1.0/User/someone%40example.com/pii/reveal",
      PiiKit.Staff,
      "admin",
      new { username = "x", reason = "support_request" }
    );

    res.Status.Should().Be(400);
    this.audit.Rows.Single().Record.SubjectUserId.Should().StartWith("ref:").And.NotContain("example");
  }

  [Fact]
  public async Task A_signer_that_throws_after_the_grant_committed_still_returns_the_data_with_no_link()
  {
    this.linksThrow = true;

    var reveal = await this.Reveal(PiiKit.VictimUsername);
    var access = await this.host.Send(
      HttpMethod.Post,
      $"/api/v1.0/Booking/{Guid.NewGuid()}/pii/access",
      PiiKit.Staff,
      "admin",
      new { purpose = "manual_intervention" }
    );

    reveal.Status.Should().Be(200);
    reveal.Body.GetProperty("email").GetString().Should().Be(PiiKit.VictimEmail);
    reveal.Body.GetProperty("bookings")[0].GetProperty("ticketLink").ValueKind.Should().Be(JsonValueKind.Null);
    access.Status.Should().Be(200);
    access.Body.GetProperty("passenger").GetProperty("fullName").GetString().Should().Be(PiiKit.VictimName);
    access.Body.GetProperty("ticketLink").ValueKind.Should().Be(JsonValueKind.Null);
    this.audit.Rows.Should().HaveCount(2).And.OnlyContain(r => r.Record.Outcome == PiiRevealOutcome.Success);
  }

  [Fact]
  public async Task A_padded_username_does_not_match_over_http()
  {
    var res = await this.Reveal(PiiKit.VictimUsername + " ");

    res.Status.Should().Be(403);
  }

  [Fact]
  public async Task Reveal_ticket_links_never_outlive_the_reveal()
  {
    var res = await this.Reveal(PiiKit.VictimUsername);

    var expires = DateTime.Parse(res.Body.GetProperty("expiresAt").GetString()!).ToUniversalTime();
    this.linkExpiries.Should().NotBeEmpty().And.OnlyContain(e => e <= expires);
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
  public async Task Revealing_your_own_account_needs_the_exact_username_and_is_audited_like_any_other()
  {
    var wrong = await this.Reveal("whatever", subject: PiiKit.Staff);
    var right = await this.Reveal(PiiKit.Staff, subject: PiiKit.Staff);

    wrong.Status.Should().Be(403);
    right.Status.Should().Be(200);
    this.audit.Rows.Should().HaveCount(2);
  }

  // ---- M2: every authenticated attempt leaves a row, even a malformed one ----

  private Task<(int Status, JsonElement Body, string Raw, HttpResponseMessage Response)> RawReveal(string body) =>
    this.host.SendRaw($"/api/v1.0/User/{PiiKit.Victim}/pii/reveal", PiiKit.Staff, "admin", body);

  [Theory]
  [InlineData("{ not json")]
  [InlineData("{}")]
  [InlineData("{\"reason\":\"support_request\"}")]
  [InlineData("{\"username\":\"meiling\"}")]
  [InlineData("null")]
  public async Task A_malformed_or_incomplete_reveal_body_is_a_400_and_still_leaves_a_counted_row(string body)
  {
    var res = await this.RawReveal(body);

    res.Status.Should().Be(400);
    var row = this.audit.Rows.Should().ContainSingle().Subject.Record;
    row.Reason.Should().Be("invalid_request");
    row.ActorUserId.Should().Be(PiiKit.Staff);
    row.Outcome.Should().Be(PiiRevealOutcome.Mismatch);
  }

  [Fact]
  public async Task Malformed_requests_count_toward_the_limit_so_probing_with_them_ends_in_a_429()
  {
    for (var i = 0; i < PiiRevealPolicy.AttemptLimit; i++)
      (await this.RawReveal("{}")).Status.Should().Be(400);

    var next = await this.RawReveal("{}");
    var valid = await this.Reveal(PiiKit.VictimUsername);

    next.Status.Should().Be(429);
    valid.Status.Should().Be(429, "the budget is shared with real attempts");
  }

  [Fact]
  public async Task A_malformed_booking_access_body_leaves_a_row_too()
  {
    var res = await this.host.SendRaw($"/api/v1.0/Booking/{Guid.NewGuid()}/pii/access", PiiKit.Staff, "admin", "{ nope");

    res.Status.Should().Be(400);
    this.audit.Rows.Should().ContainSingle().Which.Record.Reason.Should().Be("invalid_request");
  }

  [Fact]
  public async Task Anonymous_and_unauthorised_callers_leave_no_row()
  {
    var anon = await this.host.SendRaw($"/api/v1.0/User/{PiiKit.Victim}/pii/reveal", null, "", "{}");
    var owner = await this.host.SendRaw($"/api/v1.0/User/{PiiKit.Victim}/pii/reveal", PiiKit.Victim, "", "{}");

    anon.Status.Should().BeOneOf(401, 403);
    owner.Status.Should().Be(403);
    this.audit.Rows.Should().BeEmpty();
  }

  [Fact]
  public async Task A_payload_read_that_fails_leaves_a_failed_row_and_reveals_nothing()
  {
    this.bookingsFail = true;

    var res = await this.Reveal(PiiKit.VictimUsername);

    res.Status.Should().BeGreaterThanOrEqualTo(500);
    res.Raw.Should().NotContain(PiiKit.VictimEmail);
    this.audit.Rows.Should().ContainSingle().Which.Record.Outcome.Should().Be(PiiRevealOutcome.Failed);
  }

  // ---- L2: named kinds only; the validators never throw on missing fields ----

  [Theory]
  [InlineData("1")]
  [InlineData("0")]
  [InlineData("99")]
  [InlineData("-1")]
  [InlineData("1,2")]
  public async Task Audit_kinds_are_names_only_numbers_are_rejected(string kind)
  {
    var res = await this.host.Get($"/api/v1.0/Admin/pii-audit?kind={kind}", PiiKit.Staff, "admin");

    res.Status.Should().Be(400);
  }

  [Theory]
  [InlineData("manualpayout")]
  [InlineData("TicketRepair")]
  [InlineData("UsernameReveal")]
  public async Task Audit_kinds_are_matched_by_name_ignoring_case(string kind)
  {
    var res = await this.host.Get($"/api/v1.0/Admin/pii-audit?kind={kind}", PiiKit.Staff, "admin");

    res.Status.Should().Be(200);
  }

  [Fact]
  public void The_reveal_validator_is_null_safe_when_run_directly()
  {
    var validator = new App.Modules.Pii.API.V1.RevealPiiReqValidator();

    var result = validator.Validate(new App.Modules.Pii.API.V1.RevealPiiReq(null!, null!));

    result.IsValid.Should().BeFalse();
  }

  // ---- audit list ----

  [Fact]
  public async Task Audit_list_shows_every_attempt_with_ids_only_newest_first_and_no_personal_data()
  {
    await this.Reveal("nope");
    this.clock.Advance(TimeSpan.FromMinutes(1));
    await this.Reveal(PiiKit.VictimUsername);

    var (status, body, raw, res) = await this.host.Get("/api/v1.0/Admin/pii-audit", PiiKit.Staff, "admin");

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
    items[0].GetProperty("reason").GetString().Should().Be("support_request");
    res.Headers.CacheControl!.NoStore.Should().BeTrue();
    raw.Should().NotContain(PiiKit.VictimName).And.NotContain(PiiKit.VictimPassport).And.NotContain(PiiKit.VictimEmail);
    raw.Should().NotContain("requesterIp").And.NotContain("203.");
  }

  [Fact]
  public async Task Audit_list_filters_by_subject_actor_kind_and_time()
  {
    await this.Reveal(PiiKit.VictimUsername);
    this.clock.Advance(TimeSpan.FromHours(1));
    await this.host.Send(HttpMethod.Post, $"/api/v1.0/Withdrawal/{Guid.NewGuid()}/payout-details", PiiKit.Other, "admin");

    var bySubject = await this.host.Get($"/api/v1.0/Admin/pii-audit?subjectUserId={PiiKit.Victim}", PiiKit.Staff, "admin");
    var byActor = await this.host.Get($"/api/v1.0/Admin/pii-audit?actorUserId={PiiKit.Other}", PiiKit.Staff, "admin");
    var byKind = await this.host.Get("/api/v1.0/Admin/pii-audit?kind=ManualPayout", PiiKit.Staff, "admin");
    var byTime = await this.host.Get("/api/v1.0/Admin/pii-audit?from=2026-12-17T03:30:00Z", PiiKit.Staff, "admin");
    var none = await this.host.Get("/api/v1.0/Admin/pii-audit?actorUserId=nobody", PiiKit.Staff, "admin");

    bySubject.Body.GetProperty("total").GetInt32().Should().Be(2);
    byActor.Body.GetProperty("total").GetInt32().Should().Be(1);
    byKind.Body.GetProperty("items")[0].GetProperty("withdrawalId").ValueKind.Should().Be(JsonValueKind.String);
    byTime.Body.GetProperty("total").GetInt32().Should().Be(1);
    none.Body.GetProperty("items").GetArrayLength().Should().Be(0);
  }

  [Theory]
  [InlineData("?page=0")]
  [InlineData("?page=10001")]
  [InlineData("?kind=7")]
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
    var owner = await this.host.Get("/api/v1.0/Admin/pii-audit", PiiKit.Victim, "");
    var tin = await this.host.Get("/api/v1.0/Admin/pii-audit", "tin-bot", "tin");
    var put = await this.host.Send(HttpMethod.Put, "/api/v1.0/Admin/pii-audit", PiiKit.Staff, "admin", new { });
    var del = await this.host.Send(HttpMethod.Delete, "/api/v1.0/Admin/pii-audit", PiiKit.Staff, "admin");

    owner.Status.Should().Be(403);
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
    this.audit.Rows.Should().ContainSingle().Which.Record.Reason.Should().Be("manual_payout");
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
    var owner = await this.host.Send(HttpMethod.Post, $"/api/v1.0/Withdrawal/{Guid.NewGuid()}/payout-details", PiiKit.Victim, "");
    var tin = await this.host.Send(HttpMethod.Post, $"/api/v1.0/Withdrawal/{Guid.NewGuid()}/payout-details", "tin-bot", "tin");

    owner.Status.Should().Be(403);
    tin.Status.Should().Be(403);
    owner.Raw.Should().NotContain("91234567");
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
    this.audit.Rows.Should().ContainSingle().Which.Record.Reason.Should().Be("manual_intervention");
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
    var row = this.audit.Rows.Should().ContainSingle().Subject.Record;
    row.Reason.Should().Be("invalid_request");
    row.Kind.Should().Be(PiiAccessKind.BookingAccess);
  }

  [Fact]
  public async Task Booking_access_is_admin_only()
  {
    var owner = await this.host.Send(
      HttpMethod.Post, $"/api/v1.0/Booking/{Guid.NewGuid()}/pii/access", PiiKit.Victim, "", new { purpose = "ticket_repair" });
    var tin = await this.host.Send(
      HttpMethod.Post, $"/api/v1.0/Booking/{Guid.NewGuid()}/pii/access", "tin-bot", "tin", new { purpose = "ticket_repair" });

    owner.Status.Should().Be(403);
    tin.Status.Should().Be(403);
  }

  // ---- Completed-ticket repair without the machine role ----

  private Task<(int Status, JsonElement Body, string Raw, HttpResponseMessage Response)> Repair(
    string? sub,
    string roles
  ) => this.host.SendForm($"/api/v1.0/Admin/booking/{Guid.NewGuid()}/ticket-repair", sub, roles);

  [Fact]
  public async Task An_admin_can_repair_a_completed_ticket_without_tin_and_it_is_audited_as_ticket_repair()
  {
    this.bookStatus = BookStatus.Completed;

    var (status, body, raw, _) = await this.Repair(PiiKit.Staff, "admin");

    status.Should().Be(200);
    this.attached.Should().Be(1);
    var row = this.audit.Rows.Should().ContainSingle().Subject.Record;
    row.Reason.Should().Be("ticket_repair");
    row.Kind.Should().Be(PiiAccessKind.TicketRepair, "a repair is its own operation, not a read grant");
    row.Outcome.Should().Be(PiiRevealOutcome.Success);
    row.ActorUserId.Should().Be(PiiKit.Staff);
    raw.Should().NotContain(PiiKit.VictimName).And.NotContain(PiiKit.VictimPassport, "the booking comes back masked");
    body.GetProperty("passenger").GetProperty("fullName").GetString().Should().Be("LIM M** L***");
  }

  [Fact]
  public async Task Ticket_repair_reads_booking_and_ticket_numbers_from_the_multipart_fields_the_admin_client_sends()
  {
    this.bookStatus = BookStatus.Completed;

    var res = await this.host.SendForm(
      $"/api/v1.0/Admin/booking/{Guid.NewGuid()}/ticket-repair",
      PiiKit.Staff,
      "admin",
      new Dictionary<string, string> { ["bookingNo"] = "KST000000000077", ["ticketNo"] = "TST000000000088" }
    );

    res.Status.Should().Be(200);
    this.attachArgs![1].Should().Be("KST000000000077");
    this.attachArgs![2].Should().Be("TST000000000088");
  }

  [Fact]
  public async Task Ticket_repair_still_honours_numbers_sent_in_the_query_when_the_form_field_is_absent()
  {
    this.bookStatus = BookStatus.Completed;

    var res = await this.host.SendForm(
      $"/api/v1.0/Admin/booking/{Guid.NewGuid()}/ticket-repair?bookingNo=KST000000000001&ticketNo=TST000000000002",
      PiiKit.Staff,
      "admin"
    );

    res.Status.Should().Be(200);
    this.attachArgs![1].Should().Be("KST000000000001");
    this.attachArgs![2].Should().Be("TST000000000002");
  }

  [Fact]
  public async Task Ticket_repair_treats_a_blank_form_field_as_an_explicit_omission_not_a_missing_key()
  {
    this.bookStatus = BookStatus.Completed;

    var res = await this.host.SendForm(
      $"/api/v1.0/Admin/booking/{Guid.NewGuid()}/ticket-repair?bookingNo=KST000000000001&ticketNo=TST000000000002",
      PiiKit.Staff,
      "admin",
      new Dictionary<string, string> { ["bookingNo"] = "" }
    );

    res.Status.Should().Be(200);
    this.attachArgs![1].Should().BeNull("a present-but-blank key is an omission, the query is not consulted");
    this.attachArgs![2].Should().Be("TST000000000002", "the absent key still falls back");
  }

  [Fact]
  public async Task Ticket_repair_without_a_file_is_a_400_and_still_leaves_a_ticket_repair_row()
  {
    var res = await this.host.SendForm(
      $"/api/v1.0/Admin/booking/{Guid.NewGuid()}/ticket-repair",
      PiiKit.Staff,
      "admin",
      null,
      withFile: false
    );

    res.Status.Should().Be(400);
    var row = this.audit.Rows.Should().ContainSingle().Subject.Record;
    row.Kind.Should().Be(PiiAccessKind.TicketRepair);
    row.Reason.Should().Be("invalid_request");
  }

  [Fact]
  public async Task Ticket_repair_prefers_the_form_field_over_the_query_number_per_field()
  {
    this.bookStatus = BookStatus.Completed;

    var res = await this.host.SendForm(
      $"/api/v1.0/Admin/booking/{Guid.NewGuid()}/ticket-repair?bookingNo=KST000000000001&ticketNo=TST000000000002",
      PiiKit.Staff,
      "admin",
      new Dictionary<string, string> { ["bookingNo"] = "KST000000000009" }
    );

    res.Status.Should().Be(200);
    this.attachArgs![1].Should().Be("KST000000000009", "the form field is authoritative");
    this.attachArgs![2].Should().Be("TST000000000002", "an absent field falls back to the query");
  }

  [Fact]
  public async Task Ticket_repair_refuses_a_booking_that_is_not_completed_and_does_not_touch_it()
  {
    this.bookStatus = BookStatus.RequireManualIntervention;

    var (status, body, _, _) = await this.Repair(PiiKit.Staff, "admin");

    status.Should().Be(400);
    body.GetProperty("type").GetString().Should().EndWith("/v1/invalid_booking_operation");
    this.attached.Should().Be(0);
    var row = this.audit.Rows.Should().ContainSingle().Subject.Record;
    row.Outcome.Should().Be(PiiRevealOutcome.NotApplicable);
    row.Kind.Should().Be(PiiAccessKind.TicketRepair);
    row.SubjectUserId.Should().StartWith("ref:", "the owner is unknown for a refused repair");
  }

  [Fact]
  public async Task A_failing_audit_write_rolls_the_repair_back_so_no_success_row_and_no_repair_exist()
  {
    this.bookStatus = BookStatus.Completed;
    this.audit.FailWrites = true;

    var (status, _, _, _) = await this.Repair(PiiKit.Staff, "admin");

    status.Should().BeGreaterThanOrEqualTo(500);
    this.attached.Should().Be(0);
    this.audit.Rows.Should().BeEmpty();
  }

  [Fact]
  public async Task Ticket_repair_is_admin_only()
  {
    this.bookStatus = BookStatus.Completed;

    var owner = await this.Repair(PiiKit.Victim, "");
    var tin = await this.Repair("tin-bot", "tin");
    var anon = await this.Repair(null, "");

    owner.Status.Should().Be(403);
    tin.Status.Should().Be(403);
    anon.Status.Should().BeOneOf(401, 403);
    this.attached.Should().Be(0);
    this.audit.Rows.Should().BeEmpty();
  }
}
