using System.Text.Json;
using App.Modules.Announcements;
using App.Modules.Bookings.API.V1;
using App.Modules.Withdrawals.API.V1;
using CSharp_Result;
using Domain.Booking;
using Domain.Passenger;
using Domain.User;
using Domain.Wallet;
using Domain.Withdrawal;
using FluentAssertions;

namespace UnitTest.Pii;

// One proof per endpoint family, through the real pipeline: the admin sees
// masked values, the data's owner sees real ones, the machine caller (tin)
// is unchanged. Response SHAPES are identical in every case.
public class PiiEndpointMaskingTests : IAsyncLifetime
{
  private const string Admin = "admin";
  private const string NoRole = "";
  private const string Tin = "tin";

  private const string MaskedName = "LIM M** L***";
  private const string MaskedPassport = "E76****1B";
  private const string MaskedEmail = "m***@e***.com";
  private const string SignedLink = "https://files.test/tickets/a.pdf?sig=1";

  private PiiHost host = null!;

  public async Task InitializeAsync()
  {
    var bookings = StubProxy.Of<IBookingService>(s =>
      s.On(nameof(IBookingService.Search), _ => Done.Of((IEnumerable<BookingPrincipal>)[PiiKit.BookingPrincipalOf()]))
        .On(nameof(IBookingService.Get), _ => Done.Of((Domain.Booking.Booking?)PiiKit.BookingOf()))
        .On(nameof(IBookingService.ListRefunds), _ => Done.Of((IEnumerable<BookingPrincipal>)[PiiKit.BookingPrincipalOf()]))
    );
    var users = StubProxy.Of<IUserService>(s =>
      s.On(nameof(IUserService.Search), _ => Done.Of((IEnumerable<UserPrincipal>)[PiiKit.UserOf(PiiKit.Victim)]))
        .On(nameof(IUserService.GetById), a => Done.Of((User?)new User { Principal = PiiKit.UserOf((string)a[0]!), Wallet = WalletOf() }))
        .On(nameof(IUserService.GetByUsername), _ => Done.Of((User?)new User { Principal = PiiKit.UserOf(PiiKit.Victim), Wallet = WalletOf() }))
    );
    var passengers = StubProxy.Of<IPassengerService>(s =>
      s.On(nameof(IPassengerService.Search), _ => Done.Of((IEnumerable<PassengerPrincipal>)[PiiKit.PassengerPrincipalOf()]))
        .On(
          nameof(IPassengerService.Get),
          _ => Done.Of((Passenger?)new Passenger { Principal = PiiKit.PassengerPrincipalOf(), User = PiiKit.UserOf(PiiKit.Victim) })
        )
    );
    var withdrawals = StubProxy.Of<IWithdrawalService>(s =>
      s.On(nameof(IWithdrawalService.Search), _ => Done.Of((IEnumerable<WithdrawalPrincipal>)[WithdrawalPrincipalOf(), WithdrawalPrincipalOf(PiiKit.Staff)]))
        .On(nameof(IWithdrawalService.Get), _ => Done.Of((Domain.Withdrawal.Withdrawal?)WithdrawalOf()))
    );
    var wallets = StubProxy.Of<IWalletService>(s =>
      s.On(
        nameof(IWalletService.Get),
        _ => Done.Of((Domain.Wallet.Wallet?)new Domain.Wallet.Wallet { Principal = WalletOf(), User = PiiKit.UserOf(PiiKit.Victim) })
      )
    );
    var partners = StubProxy.Of<IPartnerEconomicsRepository>(s =>
      s.On(
        nameof(IPartnerEconomicsRepository.ListPartners),
        _ => Done.Of(new[] { new PartnerUser { Id = PiiKit.Victim, Username = PiiKit.VictimUsername, Email = PiiKit.VictimEmail } })
      )
    );
    var announcements = StubProxy.Of<IAnnouncementService>(s =>
      s.On(nameof(IAnnouncementService.SendFeeAnnouncement), _ => Done.Of(PiiKit.UserOf(PiiKit.Victim)))
    );

    this.host = await PiiHost.Start(
      bookings,
      users,
      passengers,
      withdrawals,
      wallets,
      partners,
      announcements,
      new LinkingBookingEnricher(),
      new IdentityPaymentEnricher(),
      new IdentityWithdrawalEnricher()
    );
  }

  public async Task DisposeAsync() => await this.host.DisposeAsync();

  // OwnerUserId is the PERSISTED wallet owner the repository projects; the
  // filter trusts nothing from the request.
  private static WithdrawalPrincipal WithdrawalPrincipalOf(string owner = PiiKit.Victim, bool completed = false) =>
    new()
    {
      OwnerUserId = owner,
      Id = Guid.NewGuid(),
      CreatedAt = DateTime.UtcNow,
      Status = new WithdrawalStatus { Status = WithdrawStatus.Pending },
      Record = new WithdrawalRecord { Amount = 50m, Method = WithdrawalMethod.PayNow, PayNowNumber = "91234567" },
      Complete = completed
        ? new WithdrawalComplete
        {
          CompletedAt = DateTime.UtcNow,
          CompleterId = PiiKit.Staff,
          Note = "paid to LIM MEI LING 91234567",
          Receipt = "receipts/lim-mei-ling.png",
        }
        : null,
      Payout = null,
    };

  private static WalletPrincipal WalletOf() =>
    new()
    {
      Id = Guid.NewGuid(),
      UserId = PiiKit.Victim,
      Record = new WalletRecord { Usable = 1, WithdrawReserve = 0, BookingReserve = 0 },
    };

  private static Domain.Withdrawal.Withdrawal WithdrawalOf() =>
    new()
    {
      Principal = WithdrawalPrincipalOf(completed: true),
      Wallet = WalletOf(),
      User = PiiKit.UserOf(PiiKit.Victim),
      Completer = PiiKit.UserOf(PiiKit.Staff, "staffer", "staff.member@example.com"),
    };

  // ---- bookings: passenger name + passport, ticket link, user email ----

  [Fact]
  public async Task Booking_search_masks_the_passenger_and_withholds_the_ticket_link_for_an_admin()
  {
    var (status, body, raw, _) = await this.host.Get($"/api/v1.0/Booking?userId={PiiKit.Victim}", PiiKit.Staff, Admin);

    status.Should().Be(200);
    var passenger = body[0].GetProperty("passenger");
    passenger.GetProperty("fullName").GetString().Should().Be(MaskedName);
    passenger.GetProperty("passportNumber").GetString().Should().Be(MaskedPassport);
    passenger.GetProperty("passportExpiry").GetString().Should().Be("04-05-2031", "the expiry is not masked");
    body[0].GetProperty("ticketLink").ValueKind.Should().Be(JsonValueKind.Null);
    body[0].GetProperty("ticketNo").ValueKind.Should().Be(JsonValueKind.Null, "the worker reference has no established format, so staff read none");
    raw.Should().NotContain(PiiKit.VictimName).And.NotContain(PiiKit.VictimPassport);
  }

  [Fact]
  public async Task Booking_search_is_unmasked_for_the_owner_with_a_working_ticket_link()
  {
    var (status, body, _, _) = await this.host.Get($"/api/v1.0/Booking?userId={PiiKit.Victim}", PiiKit.Victim, NoRole);

    status.Should().Be(200);
    var passenger = body[0].GetProperty("passenger");
    passenger.GetProperty("fullName").GetString().Should().Be(PiiKit.VictimName);
    passenger.GetProperty("passportNumber").GetString().Should().Be(PiiKit.VictimPassport);
    body[0].GetProperty("ticketLink").GetString().Should().Be(SignedLink);
  }

  [Fact]
  public async Task Booking_search_is_unmasked_for_the_machine_caller()
  {
    var (status, body, _, _) = await this.host.Get($"/api/v1.0/Booking?userId={PiiKit.Victim}", "tin-bot", Tin);

    status.Should().Be(200);
    body[0].GetProperty("passenger").GetProperty("fullName").GetString().Should().Be(PiiKit.VictimName);
    body[0].GetProperty("ticketLink").GetString().Should().Be(SignedLink);
  }

  [Fact]
  public async Task Booking_detail_masks_passenger_and_the_users_email_for_an_admin()
  {
    var id = Guid.NewGuid();

    var (status, body, raw, _) = await this.host.Get($"/api/v1.0/Booking/{id}?userId={PiiKit.Victim}", PiiKit.Staff, Admin);

    status.Should().Be(200);
    body.GetProperty("principal").GetProperty("passenger").GetProperty("fullName").GetString().Should().Be(MaskedName);
    body.GetProperty("user").GetProperty("email").GetString().Should().Be(MaskedEmail);
    body.GetProperty("user").GetProperty("username").GetString().Should().Be(PiiKit.VictimUsername, "the username is the reference");
    raw.Should().NotContain(PiiKit.VictimEmail);
  }

  [Fact]
  public async Task Booking_detail_is_real_for_the_owner()
  {
    var (_, body, _, _) = await this.host.Get($"/api/v1.0/Booking/{Guid.NewGuid()}?userId={PiiKit.Victim}", PiiKit.Victim, NoRole);

    body.GetProperty("user").GetProperty("email").GetString().Should().Be(PiiKit.VictimEmail);
    body.GetProperty("principal").GetProperty("passenger").GetProperty("passportNumber").GetString().Should().Be(PiiKit.VictimPassport);
  }

  [Fact]
  public async Task Refund_worklist_is_masked_for_an_admin_and_real_on_the_machine_route()
  {
    var admin = await this.host.Get("/api/v1.0/Booking/refund", PiiKit.Staff, Admin);
    var machine = await this.host.Get("/api/v1.0/Booking/machine/refund", "tin-bot", Tin);

    admin.Body[0].GetProperty("passenger").GetProperty("fullName").GetString().Should().Be(MaskedName);
    machine.Body[0].GetProperty("passenger").GetProperty("fullName").GetString().Should().Be(PiiKit.VictimName);
    machine.Body[0].GetProperty("passenger").GetProperty("passportNumber").GetString().Should().Be(PiiKit.VictimPassport);
  }

  // ---- users ----

  [Fact]
  public async Task User_search_masks_email_but_keeps_the_username_for_an_admin()
  {
    var (status, body, _, _) = await this.host.Get("/api/v1.0/User", PiiKit.Staff, Admin);

    status.Should().Be(200);
    body[0].GetProperty("email").GetString().Should().Be(MaskedEmail);
    body[0].GetProperty("username").GetString().Should().Be(PiiKit.VictimUsername);
  }

  [Fact]
  public async Task User_detail_masks_the_email_for_an_admin_and_not_for_the_user()
  {
    var admin = await this.host.Get($"/api/v1.0/User/{PiiKit.Victim}", PiiKit.Staff, Admin);
    var owner = await this.host.Get($"/api/v1.0/User/{PiiKit.Victim}", PiiKit.Victim, NoRole);

    admin.Body.GetProperty("principal").GetProperty("email").GetString().Should().Be(MaskedEmail);
    owner.Body.GetProperty("principal").GetProperty("email").GetString().Should().Be(PiiKit.VictimEmail);
  }

  [Fact]
  public async Task An_admin_viewing_their_own_account_gets_it_unmasked()
  {
    var (_, body, _, _) = await this.host.Get($"/api/v1.0/User/{PiiKit.Staff}", PiiKit.Staff, Admin);

    body.GetProperty("principal").GetProperty("email").GetString().Should().Be("staff-1@example.com");
  }

  [Fact]
  public async Task User_by_username_masks_the_email_for_an_admin()
  {
    var (status, body, _, _) = await this.host.Get($"/api/v1.0/User/username/{PiiKit.VictimUsername}", PiiKit.Staff, Admin);

    status.Should().Be(200);
    body.GetProperty("principal").GetProperty("email").GetString().Should().Be(MaskedEmail);
  }

  [Fact]
  public async Task Partner_list_masks_the_email_for_an_owner_admin()
  {
    var (status, body, _, _) = await this.host.Get("/api/v1.0/User/partners", PiiKit.Staff, "admin,owner");

    status.Should().Be(200);
    body[0].GetProperty("email").GetString().Should().Be(MaskedEmail);
  }

  // ---- passengers ----

  [Fact]
  public async Task Passenger_search_masks_name_and_passport_for_an_admin()
  {
    var (status, body, raw, _) = await this.host.Get($"/api/v1.0/Passenger?userId={PiiKit.Victim}", PiiKit.Staff, Admin);

    status.Should().Be(200);
    body[0].GetProperty("fullName").GetString().Should().Be(MaskedName);
    body[0].GetProperty("passportNumber").GetString().Should().Be(MaskedPassport);
    raw.Should().NotContain(PiiKit.VictimPassport);
  }

  [Fact]
  public async Task Passenger_search_is_real_for_the_owner()
  {
    var (_, body, _, _) = await this.host.Get($"/api/v1.0/Passenger?userId={PiiKit.Victim}", PiiKit.Victim, NoRole);

    body[0].GetProperty("fullName").GetString().Should().Be(PiiKit.VictimName);
    body[0].GetProperty("passportNumber").GetString().Should().Be(PiiKit.VictimPassport);
  }

  [Fact]
  public async Task Passenger_detail_masks_the_passenger_and_the_user_for_an_admin()
  {
    var path = $"/api/v1.0/Passenger/{PiiKit.Victim}/{Guid.NewGuid()}";

    var (status, body, _, _) = await this.host.Get(path, PiiKit.Staff, Admin);

    status.Should().Be(200);
    body.GetProperty("principal").GetProperty("fullName").GetString().Should().Be(MaskedName);
    body.GetProperty("user").GetProperty("email").GetString().Should().Be(MaskedEmail);
  }

  // ---- withdrawals (PayNow number is the contact number) ----

  [Fact]
  public async Task Withdrawal_search_masks_the_paynow_number_for_an_admin_and_not_for_its_owner()
  {
    var admin = await this.host.Get($"/api/v1.0/Withdrawal?userId={PiiKit.Victim}", PiiKit.Staff, Admin);
    var owner = await this.host.Get($"/api/v1.0/Withdrawal?userId={PiiKit.Victim}", PiiKit.Victim, NoRole);
    var machine = await this.host.Get("/api/v1.0/Withdrawal/machine", "tin-bot", Tin);

    admin.Body[0].GetProperty("record").GetProperty("payNowNumber").GetString().Should().Be("******67");
    owner.Body[0].GetProperty("record").GetProperty("payNowNumber").GetString().Should().Be("91234567");
    owner.Body[1].GetProperty("record").GetProperty("payNowNumber").GetString().Should().Be("******67", "a row owned by someone else is masked even in the owner's own list");
    machine.Body[0].GetProperty("record").GetProperty("payNowNumber").GetString().Should().Be("91234567");
    machine.Body[1].GetProperty("record").GetProperty("payNowNumber").GetString().Should().Be("91234567");
  }

  [Theory]
  [InlineData("userId=" + PiiKit.Staff)]
  [InlineData("userId=" + PiiKit.Victim)]
  [InlineData("userId=somebody-else")]
  [InlineData("")]
  public async Task Masking_follows_the_persisted_owner_whatever_userId_the_request_carries(string query)
  {
    var path = "/api/v1.0/Withdrawal" + (query.Length == 0 ? "" : "?" + query);

    var (_, body, raw, _) = await this.host.Get(path, PiiKit.Staff, Admin);

    body[0].GetProperty("record").GetProperty("payNowNumber").GetString().Should().Be("******67", "the row belongs to the victim");
    body[1].GetProperty("record").GetProperty("payNowNumber").GetString().Should().Be("91234567", "the row belongs to the viewer");
    raw.Split("91234567").Length.Should().Be(2, "exactly one real number is in the response");
  }

  [Fact]
  public async Task Withdrawal_receipt_and_note_are_withheld_from_everyone_but_the_owner_and_tin()
  {
    var path = $"/api/v1.0/Withdrawal/{Guid.NewGuid()}?userId={PiiKit.Victim}";

    var admin = await this.host.Get(path, PiiKit.Other, Admin);
    var owner = await this.host.Get(path, PiiKit.Victim, NoRole);

    var complete = admin.Body.GetProperty("principal").GetProperty("complete");
    complete.GetProperty("receipt").ValueKind.Should().Be(JsonValueKind.Null);
    complete.GetProperty("note").GetString().Should().BeEmpty();
    admin.Raw.Should().NotContain("lim-mei-ling").And.NotContain("LIM MEI LING");
    owner.Body.GetProperty("principal").GetProperty("complete").GetProperty("receipt").GetString().Should().Be("receipts/lim-mei-ling.png");
  }

  [Fact]
  public async Task Withdrawal_detail_masks_number_user_and_completer_for_an_admin()
  {
    var path = $"/api/v1.0/Withdrawal/{Guid.NewGuid()}?userId={PiiKit.Victim}";

    var (status, body, raw, _) = await this.host.Get(path, PiiKit.Other, Admin);

    status.Should().Be(200);
    body.GetProperty("principal").GetProperty("record").GetProperty("payNowNumber").GetString().Should().Be("******67");
    body.GetProperty("user").GetProperty("email").GetString().Should().Be(MaskedEmail);
    body.GetProperty("completer").GetProperty("email").GetString().Should().Be("s***@e***.com");
    raw.Should().NotContain("91234567").And.NotContain(PiiKit.VictimEmail).And.NotContain("staff.member@example.com");
  }

  [Fact]
  public async Task Withdrawal_detail_shows_the_completer_their_own_email()
  {
    var path = $"/api/v1.0/Withdrawal/{Guid.NewGuid()}?userId={PiiKit.Victim}";

    var (_, body, _, _) = await this.host.Get(path, PiiKit.Staff, Admin);

    body.GetProperty("completer").GetProperty("email").GetString().Should().Be("staff.member@example.com");
    body.GetProperty("user").GetProperty("email").GetString().Should().Be(MaskedEmail);
  }

  // ---- wallets ----

  [Fact]
  public async Task Wallet_detail_masks_the_users_email_for_an_admin_and_not_for_its_owner()
  {
    var path = $"/api/v1.0/Wallet/{Guid.NewGuid()}?userId={PiiKit.Victim}";

    var admin = await this.host.Get(path, PiiKit.Staff, Admin);
    var owner = await this.host.Get(path, PiiKit.Victim, NoRole);

    admin.Body.GetProperty("user").GetProperty("email").GetString().Should().Be(MaskedEmail);
    owner.Body.GetProperty("user").GetProperty("email").GetString().Should().Be(PiiKit.VictimEmail);
  }

  // ---- announcements ----

  [Fact]
  public async Task Announcement_test_send_confirmation_masks_the_recipient_email()
  {
    var (status, body, _, _) = await this.host.Send(
      HttpMethod.Post,
      $"/api/v1.0/Announcement/fee/{PiiKit.Victim}",
      PiiKit.Staff,
      Admin,
      new { type = "Withdrawal" }
    );

    status.Should().Be(200);
    body.GetProperty("email").GetString().Should().Be(MaskedEmail);
    body.GetProperty("userId").GetString().Should().Be(PiiKit.Victim);
  }

  // ---- the filter must not widen anything ----

  [Fact]
  public async Task A_caller_who_is_neither_admin_nor_owner_is_still_refused_before_any_data()
  {
    var (status, _, raw, _) = await this.host.Get($"/api/v1.0/Booking?userId={PiiKit.Victim}", PiiKit.Other, NoRole);

    status.Should().Be(403);
    raw.Should().NotContain(PiiKit.VictimName);
  }

  [Fact]
  public async Task Masked_responses_keep_exactly_the_same_json_fields_as_unmasked_ones()
  {
    var admin = await this.host.Get($"/api/v1.0/Booking?userId={PiiKit.Victim}", PiiKit.Staff, Admin);
    var owner = await this.host.Get($"/api/v1.0/Booking?userId={PiiKit.Victim}", PiiKit.Victim, NoRole);

    Fields(admin.Body[0]).Should().Equal(Fields(owner.Body[0]));
  }

  private static string[] Fields(JsonElement e) =>
    e.EnumerateObject()
      .SelectMany(p => p.Value.ValueKind == JsonValueKind.Object
        ? p.Value.EnumerateObject().Select(c => $"{p.Name}.{c.Name}")
        : [p.Name])
      .ToArray();

  // ---- stubs for the enrichers that need storage / a database ----

  private sealed class LinkingBookingEnricher : IBookingImageEnricher
  {
    private static BookingPrincipalRes Link(BookingPrincipalRes b) =>
      b.TicketLink == null ? b : b with { TicketLink = SignedLink };

    public Task<Result<BookingPrincipalRes>> Enrich(BookingPrincipalRes booking) => Done.Of(Link(booking));

    public Task<Result<IEnumerable<BookingPrincipalRes>>> Enrich(IEnumerable<BookingPrincipalRes> booking) =>
      Done.Of((IEnumerable<BookingPrincipalRes>)booking.Select(Link).ToArray());

    public Task<Result<BookingRes>> Enrich(BookingRes booking) =>
      Done.Of(booking with { Principal = Link(booking.Principal) });
  }

  private sealed class IdentityPaymentEnricher : IBookingPaymentEnricher
  {
    public Task<Result<IEnumerable<BookingPrincipalRes>>> Enrich(IEnumerable<BookingPrincipalRes> bookings) => Done.Of(bookings);

    public Task<Result<BookingPrincipalRes>> Enrich(BookingPrincipalRes booking) => Done.Of(booking);

    public Task<Result<BookingRes>> Enrich(BookingRes booking) => Done.Of(booking);
  }

  private sealed class IdentityWithdrawalEnricher : IWithdrawalImageEnricher
  {
    public Task<Result<WithdrawalPrincipalRes>> Enrich(WithdrawalPrincipalRes booking) => Done.Of(booking);

    public Task<Result<IEnumerable<WithdrawalPrincipalRes>>> Enrich(IEnumerable<WithdrawalPrincipalRes> booking) =>
      Done.Of(booking);

    public Task<Result<WithdrawalRes>> Enrich(WithdrawalRes booking) => Done.Of(booking);
  }
}
