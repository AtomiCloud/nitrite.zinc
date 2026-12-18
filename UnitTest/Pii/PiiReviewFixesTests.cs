using System.Text.Json;
using App.Modules.Bookings.API.V1;
using App.Modules.Pii;
using App.Modules.Withdrawals.API.V1;
using CSharp_Result;
using Domain;
using Domain.Booking;
using Domain.Passenger;
using Domain.Pii;
using Domain.Transaction;
using Domain.User;
using Domain.Wallet;
using Domain.Withdrawal;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace UnitTest.Pii;

// Proofs for the security-review fixes, all through the REAL pipeline: real
// controllers, real filter, real enrichers / exporter wired to the real
// per-request viewer. Only the data services and block storage are stubs.
public class PiiReviewFixesTests : IAsyncLifetime
{
  private const string Admin = "admin";
  private const string NoRole = "";
  private const string Tin = "tin";

  private const string PayNowDescription =
    "A withdrawal request of SGD 20.00 has been made to the PayNow account 91234567. SGD 20.00 has been moved.";

  // the exact templates zinc v1.75.2 (Domain/Transaction/Generator.cs) stored
  private const string OldBookingRequest =
    "Purchased ticket booking service for SGD 20.00 for 'LIM MEI LING'. TheKTMB ticket is in the direction 'JB to Woodlands' on 01 Jan 2027 at 08:00. The amount, SGD 20.00 will be placed in reserve until the booking is completed or cancelled.";
  private const string OldPriorityCharge =
    "A priority fee of SGD 5.00 has been charged to move the booking for 'LIM MEI LING' in the direction 'JB to Woodlands' on 01 Jan 2027 at 08:00 to the front of its purchase queue. The fee has been collected from your Usable Account.";
  private const string OldPriorityRefund =
    "The prioritized booking for 'LIM MEI LING' in the direction 'JB to Woodlands' on 01 Jan 2027 at 08:00 was not fulfilled. The priority fee of SGD 5.00 has been fully refunded to your Usable Account.";

  private PiiHost host = null!;
  private int detailRow;
  private int bookingSigned;
  private int withdrawalSigned;

  public async Task InitializeAsync()
  {
    var bookings = StubProxy.Of<IBookingService>(s =>
      s.On(nameof(IBookingService.Search), _ => Done.Of((IEnumerable<BookingPrincipal>)[PiiKit.BookingPrincipalOf()]))
        .On(nameof(IBookingService.SearchCount), _ => Done.Of(3))
    );
    var passengers = StubProxy.Of<IPassengerService>(s =>
      s.On(nameof(IPassengerService.Search), _ => Done.Of((IEnumerable<PassengerPrincipal>)[PiiKit.PassengerPrincipalOf()]))
    );
    var users = StubProxy.Of<IUserService>(s =>
      s.On(nameof(IUserService.Search), _ => Done.Of((IEnumerable<UserPrincipal>)[PiiKit.UserOf(PiiKit.Victim)]))
    );
    var withdrawals = StubProxy.Of<IWithdrawalService>(s =>
      s.On(nameof(IWithdrawalService.Get), _ => Done.Of((Domain.Withdrawal.Withdrawal?)WithdrawalOf()))
        .On(nameof(IWithdrawalService.Search), _ => Done.Of((IEnumerable<WithdrawalPrincipal>)[WithdrawalOf().Principal]))
    );
    var transactions = StubProxy.Of<ITransactionService>(s =>
      s.On(nameof(ITransactionService.Search), _ => Done.Of((IEnumerable<TransactionPrincipal>)LedgerRows()))
        .On(
          nameof(ITransactionService.Get),
          _ => Done.Of(
            (Domain.Transaction.Transaction?)new Domain.Transaction.Transaction
            {
              Principal = LedgerRows()[this.detailRow],
              Payment = null,
              Wallet = new WalletPrincipal
              {
                Id = Guid.NewGuid(),
                UserId = PiiKit.Victim,
                Record = new WalletRecord { Usable = 1, WithdrawReserve = 0, BookingReserve = 0 },
              },
            }
          )
        )
    );
    var bookingStorage = StubProxy.Of<IBookingStorage>(s =>
      s.On(
        nameof(IBookingStorage.Get),
        a =>
        {
          this.bookingSigned++;
          return Done.Of($"https://files.test/{a[0]}?sig=1");
        }
      )
    );
    var withdrawalStorage = StubProxy.Of<IWithdrawalStorage>(s =>
      s.On(
        nameof(IWithdrawalStorage.Get),
        a =>
        {
          this.withdrawalSigned++;
          return Done.Of($"https://files.test/{a[0]}?sig=1");
        }
      )
    );
    var exportRepo = StubProxy.Of<IWithdrawalExportRepository>(s =>
      s.On(
        nameof(IWithdrawalExportRepository.SearchExport),
        a => ((WithdrawalExportCursor?)a[2]) == null
          ? Done.Of((IReadOnlyList<Domain.Withdrawal.Withdrawal>)[WithdrawalOf(), WithdrawalOf(PiiKit.Staff)])
          : Done.Of((IReadOnlyList<Domain.Withdrawal.Withdrawal>)[])
      )
    );

    var analysis = StubProxy.Of<IBookingAnalysisRepository>(s =>
      s.On(
        nameof(IBookingAnalysisRepository.Boosts),
        _ => Done.Of(
          new BookingBoostPage
          {
            Total = 2,
            Items =
            [
              Boost(PiiKit.Victim, PiiKit.VictimEmail),
              Boost("someone-else", "plainusername"),
            ],
          }
        )
      )
    );

    this.host = await PiiHost.Start(
      analysis,
      bookings,
      passengers,
      users,
      withdrawals,
      transactions,
      // the REAL enrichers / exporter, built on the per-request viewer
      (Func<IServiceProvider, object>)(sp => new BookingImageEnricher(
        bookingStorage,
        NullLogger<BookingImageEnricher>.Instance,
        sp.GetService(typeof(IPiiViewer)) as IPiiViewer
      )),
      (Func<IServiceProvider, object>)(sp => new WithdrawalImageEnricher(
        withdrawalStorage,
        sp.GetService(typeof(IPiiViewer)) as IPiiViewer
      )),
      (Func<IServiceProvider, object>)(sp => new WithdrawalExporter(
        exportRepo,
        // the exporter signs with an explicit lifetime: count those too
        new CountingWithdrawalStorage(() => this.withdrawalSigned++),
        sp.GetService(typeof(IPiiViewer)) as IPiiViewer
      )),
      new IdentityPaymentEnricher()
    );
  }

  public async Task DisposeAsync() => await this.host.DisposeAsync();

  private static Domain.Withdrawal.Withdrawal WithdrawalOf(string owner = PiiKit.Victim) =>
    new()
    {
      Principal = new WithdrawalPrincipal
      {
        Id = Guid.NewGuid(),
        CreatedAt = DateTime.UtcNow,
        OwnerUserId = owner,
        Status = new WithdrawalStatus { Status = WithdrawStatus.Completed },
        Record = new WithdrawalRecord { Amount = 50m, Method = WithdrawalMethod.PayNow, PayNowNumber = "91234567" },
        Complete = new WithdrawalComplete
        {
          CompletedAt = DateTime.UtcNow,
          CompleterId = PiiKit.Staff,
          Note = "paid LIM MEI LING 91234567",
          Receipt = "receipts/lim.png",
        },
        Payout = null,
      },
      Wallet = new WalletPrincipal
      {
        Id = Guid.NewGuid(),
        UserId = owner,
        Record = new WalletRecord { Usable = 1, WithdrawReserve = 0, BookingReserve = 0 },
      },
      User = PiiKit.UserOf(owner),
      Completer = null,
    };

  private static BookingBoost Boost(string userId, string identity) =>
    new()
    {
      BookingId = Guid.NewGuid(),
      UserId = userId,
      UserIdentity = identity,
      Date = new DateOnly(2027, 1, 1),
      Time = new TimeOnly(8, 0),
      Direction = Domain.Timings.TrainDirection.JToW,
      Fee = 5m,
      Free = false,
      BoostedAt = DateTime.UtcNow,
      GrantedBy = null,
    };

  private static TransactionPrincipal[] LedgerRows() =>
  [
    Ledger(TransactionType.WithdrawRequest, PayNowDescription),
    Ledger(TransactionType.Transfer, "Goodwill to LIM MEI LING passport E7612341B, call +6591234567"),
    Ledger(TransactionType.Promotional, "Promo for mei.ling@example.com"),
    Ledger(TransactionType.BookingComplete, "Your booking was completed"),
    // rows written by zinc <= v1.75.2 carry the passenger's full name
    Ledger(TransactionType.BookingRequest, OldBookingRequest, "Purchased Booking Service"),
    Ledger(TransactionType.PriorityFee, OldPriorityCharge, "Priority Queue Fee"),
    Ledger(TransactionType.PriorityFee, OldPriorityRefund, "Priority Queue Fee Refunded"),
  ];

  private static TransactionPrincipal Ledger(TransactionType type, string description, string name = "Entry") =>
    new()
    {
      Id = Guid.NewGuid(),
      CreatedAt = DateTime.UtcNow,
      OwnerUserId = PiiKit.Victim,
      Record = new TransactionRecord
      {
        Name = name,
        Description = description,
        Type = type,
        Amount = 20m,
        From = "Usable",
        To = "Platform",
      },
    };

  // ---- H2: ledger text ----

  [Fact]
  public async Task Ledger_list_hides_the_paynow_number_and_staff_typed_text_from_staff_but_not_the_owner()
  {
    var staff = await this.host.Get($"/api/v1.0/Transaction?userId={PiiKit.Victim}", PiiKit.Staff, Admin);
    var owner = await this.host.Get($"/api/v1.0/Transaction?userId={PiiKit.Victim}", PiiKit.Victim, NoRole);

    staff.Status.Should().Be(200);
    staff.Raw.Should().NotContain("91234567").And.NotContain("LIM MEI LING").And.NotContain("E7612341B")
      .And.NotContain("mei.ling@example.com").And.NotContain("6591234567");
    staff.Body[0].GetProperty("description").GetString().Should().Contain("PayNow account ******67");
    staff.Body[1].GetProperty("description").GetString().Should().Be(PiiText.AdjustmentText);
    staff.Body[2].GetProperty("description").GetString().Should().Be(PiiText.AdjustmentText);
    staff.Body[3].GetProperty("description").GetString().Should().Be("Your booking was completed");
    owner.Body[0].GetProperty("description").GetString().Should().Be(PayNowDescription);
    owner.Body[1].GetProperty("description").GetString().Should().Contain("LIM MEI LING");
  }

  [Fact]
  public async Task Ledger_detail_is_masked_for_staff_too()
  {
    var path = $"/api/v1.0/Transaction/{Guid.NewGuid()}?userId={PiiKit.Victim}";

    var staff = await this.host.Get(path, PiiKit.Staff, Admin);
    var owner = await this.host.Get(path, PiiKit.Victim, NoRole);

    staff.Raw.Should().NotContain("91234567");
    staff.Body.GetProperty("principal").GetProperty("description").GetString().Should().Contain("******67");
    owner.Body.GetProperty("principal").GetProperty("description").GetString().Should().Contain("91234567");
  }

  [Theory]
  [InlineData("to the PayNow account 91234567.", "to the PayNow account ******67.")]
  [InlineData("PayNow account +6591234567 has been", "PayNow account +659*****67 has been")]
  [InlineData("sent to PAYNOW ACCOUNT 91234567, thanks", "sent to PAYNOW ACCOUNT ******67, thanks")]
  [InlineData("write to mei.ling@example.com now", "write to m***@e***.com now")]
  [InlineData("call 9123 4567 please", "call ******67 please")]
  [InlineData("card(s) used to fund your wallet", "card(s) used to fund your wallet")]
  public void Safe_text_masks_destinations_in_historical_descriptions(string stored, string expected)
  {
    PiiText.SafeTransactionDescription(stored, TransactionType.WithdrawComplete).Should().Be(expected);
  }

  [Fact]
  public async Task Historical_booking_and_priority_fee_descriptions_never_show_the_passenger_name_to_staff()
  {
    var staff = await this.host.Get($"/api/v1.0/Transaction?userId={PiiKit.Victim}", PiiKit.Staff, Admin);
    var owner = await this.host.Get($"/api/v1.0/Transaction?userId={PiiKit.Victim}", PiiKit.Victim, NoRole);

    staff.Raw.Should().NotContain("LIM MEI LING").And.NotContain("MEI");
    staff.Body[4].GetProperty("description").GetString().Should().Be(PiiText.BookingRequestText);
    staff.Body[5].GetProperty("description").GetString().Should().Be(PiiText.PriorityFeeChargeText);
    staff.Body[6].GetProperty("description").GetString().Should().Be(PiiText.PriorityFeeRefundText);
    owner.Body[4].GetProperty("description").GetString().Should().Be(OldBookingRequest, "the owner keeps their own text");
    owner.Body[5].GetProperty("description").GetString().Should().Be(OldPriorityCharge);
    owner.Body[6].GetProperty("description").GetString().Should().Be(OldPriorityRefund);
  }

  [Theory]
  [InlineData(4, "BookingRequestText")]
  [InlineData(5, "PriorityFeeChargeText")]
  [InlineData(6, "PriorityFeeRefundText")]
  public async Task Historical_booking_and_priority_fee_descriptions_are_fixed_in_the_detail_too(int row, string expectedConst)
  {
    this.detailRow = row;
    var path = $"/api/v1.0/Transaction/{Guid.NewGuid()}?userId={PiiKit.Victim}";

    var staff = await this.host.Get(path, PiiKit.Staff, Admin);
    var tin = await this.host.Get(path, PiiKit.Victim, NoRole);

    staff.Raw.Should().NotContain("LIM MEI LING");
    staff.Body.GetProperty("principal").GetProperty("description").GetString()
      .Should().Be((string)typeof(PiiText).GetField(expectedConst)!.GetValue(null)!);
    tin.Body.GetProperty("principal").GetProperty("description").GetString().Should().Contain("LIM MEI LING", "the owner keeps the stored text");
  }

  [Fact]
  public async Task The_boost_ledger_masks_the_customer_email_for_staff_but_not_for_the_booker()
  {
    var staff = await this.host.Get("/api/v1.0/Booking/analysis/boosts", PiiKit.Staff, Admin);
    var booker = await this.host.Get("/api/v1.0/Booking/analysis/boosts", PiiKit.Victim, Admin);

    staff.Status.Should().Be(200);
    staff.Raw.Should().NotContain(PiiKit.VictimEmail);
    staff.Body.GetProperty("items")[0].GetProperty("userIdentity").GetString().Should().Be("m***@e***.com");
    staff.Body.GetProperty("items")[1].GetProperty("userIdentity").GetString().Should().Be("plainusername", "a username is not masked");
    booker.Body.GetProperty("items")[0].GetProperty("userIdentity").GetString().Should().Be(PiiKit.VictimEmail);
  }

  // ---- H3: staff cannot search or sort on what they cannot read ----

  [Theory]
  [InlineData("Booking?passportNumber=E76")]
  [InlineData("Booking?passengerName=LIM")]
  [InlineData("Booking?sortBy=PassengerName")]
  [InlineData("Booking?sortBy=PassportNumber")]
  [InlineData("Booking/search/count?passportNumber=E7612341B")]
  [InlineData("Booking/search/count?passengerName=LIM")]
  [InlineData("Passenger?name=LIM")]
  [InlineData("User?email=mei")]
  public async Task Staff_cannot_filter_or_sort_on_masked_fields_so_nothing_can_be_guessed(string route)
  {
    var res = await this.host.Get($"/api/v1.0/{route}", PiiKit.Staff, Admin);

    res.Status.Should().Be(400, "a filter on a hidden value is an oracle for it, even when every shown value is masked");
    res.Raw.Should().NotContain(PiiKit.VictimName).And.NotContain(PiiKit.VictimPassport);
  }

  [Theory]
  [InlineData("Booking?userId=" + PiiKit.Victim + "&passportNumber=E76")]
  [InlineData("Booking?userId=" + PiiKit.Victim + "&sortBy=PassengerName")]
  [InlineData("Booking/search/count?userId=" + PiiKit.Victim + "&passengerName=LIM")]
  [InlineData("Passenger?userId=" + PiiKit.Victim + "&name=LIM")]
  public async Task The_owner_may_still_filter_and_sort_their_own_data(string route)
  {
    var res = await this.host.Get($"/api/v1.0/{route}", PiiKit.Victim, NoRole);

    res.Status.Should().Be(200);
  }

  [Fact]
  public async Task The_machine_caller_may_still_search_by_passport()
  {
    var res = await this.host.Get("/api/v1.0/Booking?passportNumber=E76", "tin-bot", Tin);

    res.Status.Should().Be(200);
  }

  [Theory]
  [InlineData("Booking?userId=" + PiiKit.Victim + "&status=Completed")]
  [InlineData("Booking?userId=" + PiiKit.Victim + "&sortBy=BuyTime")]
  [InlineData("User?username=meiling")]
  [InlineData("Passenger?userId=" + PiiKit.Victim)]
  public async Task Staff_filters_on_usernames_ids_and_statuses_keep_working(string route)
  {
    var res = await this.host.Get($"/api/v1.0/{route}", PiiKit.Staff, Admin);

    res.Status.Should().Be(200);
  }

  // ---- H4 / L4: proofs, receipts, notes and ticket links ----

  [Fact]
  public async Task Withdrawal_detail_signs_no_receipt_link_for_staff_but_does_for_the_owner()
  {
    var path = $"/api/v1.0/Withdrawal/{Guid.NewGuid()}?userId={PiiKit.Victim}";

    var staff = await this.host.Get(path, PiiKit.Staff, Admin);
    this.withdrawalSigned.Should().Be(0, "no link is even signed for someone else's receipt");
    var owner = await this.host.Get(path, PiiKit.Victim, NoRole);

    staff.Raw.Should().NotContain("lim.png").And.NotContain("LIM MEI LING").And.NotContain("91234567");
    staff.Body.GetProperty("principal").GetProperty("complete").GetProperty("receipt").ValueKind
      .Should().Be(JsonValueKind.Null);
    this.withdrawalSigned.Should().Be(1);
    owner.Body.GetProperty("principal").GetProperty("complete").GetProperty("receipt").GetString()
      .Should().Contain("lim.png");
  }

  [Fact]
  public async Task Booking_list_signs_no_ticket_link_for_staff_but_does_for_the_owner_and_the_machine()
  {
    var staff = await this.host.Get($"/api/v1.0/Booking?userId={PiiKit.Victim}", PiiKit.Staff, Admin);
    this.bookingSigned.Should().Be(0);
    var owner = await this.host.Get($"/api/v1.0/Booking?userId={PiiKit.Victim}", PiiKit.Victim, NoRole);
    var machine = await this.host.Get($"/api/v1.0/Booking?userId={PiiKit.Victim}", "tin-bot", Tin);

    staff.Body[0].GetProperty("ticketLink").ValueKind.Should().Be(JsonValueKind.Null);
    owner.Body[0].GetProperty("ticketLink").GetString().Should().Contain("a.pdf");
    machine.Body[0].GetProperty("ticketLink").GetString().Should().Contain("a.pdf");
    this.bookingSigned.Should().Be(2);
  }

  [Fact]
  public async Task The_csv_export_blanks_receipt_url_key_and_note_for_other_users_and_signs_nothing_for_them()
  {
    // two rows: the victim's and the staff member's own
    var csv = await this.host.Get("/api/v1.0/Withdrawal/export", PiiKit.Staff, "admin,owner");

    csv.Status.Should().Be(200);
    var lines = csv.Raw.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
    var victimLine = lines.Single(l => l.Contains($",{PiiKit.Victim},"));
    var ownLine = lines.Single(l => l.Contains(PiiKit.Staff + "@example.com"));
    victimLine.Should().NotContain("lim.png").And.NotContain("LIM MEI LING").And.NotContain("91234567");
    ownLine.Should().Contain("lim.png").And.Contain("91234567");
    this.withdrawalSigned.Should().Be(1, "only the exporter's own row gets a signed link");
  }

  // ---- M6: KTMB check text is never passed through ----

  [Theory]
  [InlineData("KTMB said: passenger LIM MEI LING E7612341B not found", BookingKtmbCheckApiMapper.CheckFailed)]
  [InlineData("login_failed", BookingKtmbCheckApiMapper.CheckFailed)]
  [InlineData("Could not queue the check for tin; try again", "Could not queue the check for tin; try again")]
  [InlineData(null, null)]
  public void Ktmb_check_error_is_one_of_our_fixed_messages_never_raw_text(string? raw, string? expected)
  {
    var check = new BookingKtmbCheck
    {
      Id = Guid.NewGuid(),
      BookingId = Guid.NewGuid(),
      Status = KtmbCheckStatus.Error,
      RequestedAt = DateTime.UtcNow,
      RequestedBy = PiiKit.Staff,
      CheckedAt = null,
      KtmbBookingNo = null,
      KtmbTicketNo = null,
      ClaimedByBookingId = null,
      Error = raw,
    };

    check.ToRes().Error.Should().Be(expected);
  }

  // ---- M6: logging carries ids and event types, never records or provider bodies ----

  private static string Source(string relative) =>
    File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", relative));

  [Theory]
  [InlineData("App/Modules/Users/Data/UserRepository.cs")]
  [InlineData("App/Modules/Withdrawals/Data/WithdrawalRepository.cs")]
  public void Repositories_do_not_log_whole_records_or_search_text(string file)
  {
    var text = Source(file);

    text.Should().NotContain("{@Record}").And.NotContain("{Username}", "usernames are customer identifiers");
    System.Text.RegularExpressions.Regex.Matches(text, @"logger\.Log\w+\([^;]*?(record|v2)\??\.ToJson\(\)", System.Text.RegularExpressions.RegexOptions.Singleline)
      .Should().BeEmpty();
    if (file.Contains("UserRepository"))
      text.Should().NotContain("{@Search}", "a user search carries the typed email / username filter");
  }

  [Fact]
  public void The_payment_gateway_client_never_logs_or_throws_a_raw_response_body()
  {
    var text = Source("App/Modules/Payments/Airwallex/Client.cs");

    text.Should().NotContain("Response: {Body}").And.NotContain("): {body}\"");
  }

  private sealed class IdentityPaymentEnricher : IBookingPaymentEnricher
  {
    public Task<Result<IEnumerable<BookingPrincipalRes>>> Enrich(IEnumerable<BookingPrincipalRes> bookings) => Done.Of(bookings);

    public Task<Result<BookingPrincipalRes>> Enrich(BookingPrincipalRes booking) => Done.Of(booking);

    public Task<Result<BookingRes>> Enrich(BookingRes booking) => Done.Of(booking);
  }

  private sealed class CountingWithdrawalStorage(Action onSigned) : IWithdrawalStorage
  {
    public Task<Result<string>> Save(Stream stream) => throw new NotSupportedException();

    public Task<Result<string>> Get(string key)
    {
      onSigned();
      return Done.Of($"https://files.test/{key}?sig=1");
    }

    public Task<Result<string>> Get(string key, TimeSpan expiry)
    {
      onSigned();
      return Done.Of($"https://files.test/{key}?sig=1");
    }

  }
}

// The production short-link adapter: real class, fixed clock, recording signer.
public class PiiTicketLinksTests
{
  private static (PiiTicketLinks Links, List<int> Signed) Make(Func<object?[], object?>? signer = null)
  {
    var signed = new List<int>();
    var file = StubProxy.Of<App.Modules.Common.IFileRepository>(s =>
      s.On(
        "SignedLink",
        a =>
        {
          signed.Add((int)a[2]!);
          return signer?.Invoke(a) ?? Done.Of($"https://files.test/{a[1]}?X-Amz-Date=20261217T030000Z&X-Amz-Expires={a[2]}");
        }
      )
    );
    var clock = new ManualClock(new DateTimeOffset(2026, 12, 17, 3, 0, 0, TimeSpan.Zero));
    return (new PiiTicketLinks(file, clock), signed);
  }

  private static readonly DateTime Now = new(2026, 12, 17, 3, 0, 0, DateTimeKind.Utc);

  [Theory]
  [InlineData(300, 300)]
  [InlineData(251.9, 251)]
  [InlineData(1.9, 1)]
  [InlineData(900, 300)]
  public async Task It_signs_for_the_whole_seconds_left_rounded_down_and_never_past_the_reveal_window(double left, int expectedSeconds)
  {
    var (links, signed) = Make();

    var result = await links.Short("k", Now.AddSeconds(left));

    result.IsSuccess().Should().BeTrue();
    signed.Should().Equal(expectedSeconds);
  }

  [Fact]
  public async Task A_link_whose_signed_time_pushes_its_expiry_past_the_grant_is_discarded()
  {
    // the signer stamped a time 5 s after we computed the lifetime
    var (links, _) = Make(a => Done.Of($"https://files.test/{a[1]}?X-Amz-Date=20261217T030005Z&X-Amz-Expires={a[2]}"));

    var result = await links.Short("k", Now.AddSeconds(100));

    result.IsFailure().Should().BeTrue();
  }

  [Theory]
  [InlineData("https://files.test/k")]
  [InlineData("https://files.test/k?X-Amz-Date=garbage&X-Amz-Expires=10")]
  [InlineData("https://files.test/k?X-Amz-Date=20261217T030000Z&X-Amz-Expires=999999")]
  public async Task A_link_whose_expiry_cannot_be_verified_or_is_too_long_is_discarded(string url)
  {
    var (links, _) = Make(_ => Done.Of(url));

    var result = await links.Short("k", Now.AddSeconds(100));

    result.IsFailure().Should().BeTrue();
  }

  [Theory]
  [InlineData(0)]
  [InlineData(0.9)]
  [InlineData(-30)]
  public async Task An_expired_or_nearly_expired_grant_gets_no_link_and_the_signer_is_never_called(double left)
  {
    var (links, signed) = Make();

    var result = await links.Short("k", Now.AddSeconds(left));

    result.IsFailure().Should().BeTrue();
    signed.Should().BeEmpty();
  }

  [Fact]
  public async Task A_signer_that_throws_is_a_failed_result_not_an_exception()
  {
    var (links, _) = Make(_ => throw new InvalidOperationException("bucket down"));

    var result = await links.Short("k", Now.AddSeconds(100));

    result.IsFailure().Should().BeTrue();
  }
}
