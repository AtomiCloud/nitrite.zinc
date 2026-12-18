using App.Modules.Announcements;
using App.Modules.Users.Data;
using App.StartUp.Database;
using App.StartUp.Email;
using App.StartUp.Options;
using App.StartUp.Smtp;
using CSharp_Result;
using Domain;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UnitTest.Cards;
using UnitTest.Pii;

namespace UnitTest.Announcements;

// Fee announcements mail ONLY a verified address (EmailVerified == true; null counts as unverified).
//   - the predicate/guard pair every announcement path uses is pinned here without a database;
//   - the real single-send and broadcast flows run against Postgres, opt in like the other SQL tests:
//     ZINC_TEST_PG="Host=127.0.0.1;Port=15477;Database=pii;Username=pii;Password=pw" (skipped without it).
public class AnnouncementVerifiedOnlyTests
{
  private static UserData User(string email, bool? verified) =>
    new() { Id = "u-" + Guid.NewGuid().ToString("N"), Username = "seal", Email = email, EmailVerified = verified };

  [Theory]
  [InlineData(null, false)]
  [InlineData(false, false)]
  [InlineData(true, true)]
  public void Only_a_verified_address_is_mailable(bool? verified, bool mailable)
  {
    var user = User("seal@example.com", verified);

    AnnouncementService.Mailable.Compile()(user).Should().Be(mailable);
    (AnnouncementService.RecipientProblem(user) is null).Should().Be(mailable);
  }

  [Fact]
  public void A_missing_address_is_never_mailable_even_when_verified()
  {
    AnnouncementService.Mailable.Compile()(User("", true)).Should().BeFalse();
    AnnouncementService.Mailable.Compile()(new UserData { Id = "x", Email = null, EmailVerified = true }).Should().BeFalse();
    AnnouncementService.RecipientProblem(User("", true)).Should().Be(AnnouncementService.NoEmail);
  }

  [Fact]
  public void The_single_send_guard_names_why_an_unverified_user_is_refused()
  {
    AnnouncementService.RecipientProblem(User("seal@example.com", null)).Should().Be(AnnouncementService.NotVerified);
    AnnouncementService.RecipientProblem(User("seal@example.com", false)).Should().Be(AnnouncementService.NotVerified);
  }

  // ---- the real flows, against Postgres ----

  private static readonly string? Conn = Environment.GetEnvironmentVariable("ZINC_TEST_PG");

  private sealed class DbMonitor(Dictionary<string, DatabaseOption> v) : IOptionsMonitor<Dictionary<string, DatabaseOption>>
  {
    public Dictionary<string, DatabaseOption> CurrentValue => v;

    public Dictionary<string, DatabaseOption> Get(string? name) => v;

    public IDisposable? OnChange(Action<Dictionary<string, DatabaseOption>, string?> listener) => null;
  }

  private static MainDbContext NewDb()
  {
    var p = Conn!
      .Split(';', StringSplitOptions.RemoveEmptyEntries)
      .Select(x => x.Split('=', 2))
      .ToDictionary(x => x[0].Trim(), x => x[1].Trim(), StringComparer.OrdinalIgnoreCase);
    var o = new Dictionary<string, DatabaseOption>
    {
      [MainDbContext.Key] = new()
      {
        Host = p["Host"],
        Port = int.Parse(p["Port"]),
        Database = p["Database"],
        User = p["Username"],
        Password = p["Password"],
      },
    };
    return new MainDbContext(new DbMonitor(o), NullLoggerFactory.Instance);
  }

  private sealed class Renderer : IEmailRenderer
  {
    public Task<Result<string>> RenderEmail(string id, object variables) => Task.FromResult("<html/>".ToResult());
  }

  private sealed class Brand : IOptionsMonitor<BrandOptions>
  {
    public BrandOptions CurrentValue { get; } =
      new() { Name = "SnatcherSeal", SiteUrl = "https://site.test/", SenderEmail = "noreply@snatcherseal.com", SenderName = "SnatcherSeal" };

    public BrandOptions Get(string? name) => this.CurrentValue;

    public IDisposable? OnChange(Action<BrandOptions, string?> listener) => null;
  }

  private sealed class Outbox : ISmtpClientFactory, ISmtpClient
  {
    public readonly List<SmtpEmailMessage> Sent = [];

    public string Mailbox => "TRANSACTIONAL";

    public ISmtpClient Get(string mailbox) => this;

    public Task<Result<DeliveryOutcome>> SendAsync(SmtpEmailMessage email, CancellationToken cancellationToken = default)
    {
      lock (this.Sent)
        this.Sent.Add(email);
      return Task.FromResult(new Result<DeliveryOutcome>(DeliveryOutcome.Delivered));
    }
  }

  private static (AnnouncementService svc, Outbox outbox, MainDbContext db) Make()
  {
    var db = NewDb();
    var outbox = new Outbox();
    var fees = StubProxy.Of<IFeeRepository>(s =>
      s.On("GetUpcoming", _ => Done.Of<IEnumerable<FeeChange>>([])));
    var calc = StubProxy.Of<IFeeCalculator>(s =>
      s.On("Current", _ => Done.Of(new FeeSpec { Percentage = 1.5m, FlatAmount = 0m })));
    var svc = new AnnouncementService(
      db,
      outbox,
      new Renderer(),
      new Brand(),
      calc,
      fees,
      NullLogger<AnnouncementService>.Instance
    );
    return (svc, outbox, db);
  }

  private static async Task<(UserData nul, UserData no, UserData yes)> Seed(MainDbContext db)
  {
    await PgMigrate.Once(db);
    var tag = Guid.NewGuid().ToString("N")[..12];
    UserData Row(string kind, bool? verified) =>
      new() { Id = $"ann-{kind}-{tag}", Username = $"u{kind}{tag}", Email = $"{kind}.{tag}@announce.test", EmailVerified = verified };
    var rows = (nul: Row("null", null), no: Row("false", false), yes: Row("true", true));
    db.Users.AddRange(rows.nul, rows.no, rows.yes);
    await db.SaveChangesAsync();
    return rows;
  }

  [Fact]
  public async Task Single_send_mails_only_a_verified_user()
  {
    if (Conn is null)
      return;
    var (svc, outbox, db) = Make();
    var (nul, no, yes) = await Seed(db);
    var spec = new FeeAnnouncementSpec { Type = FeeType.Withdrawal };

    var forNull = await svc.SendFeeAnnouncement(nul.Id, spec);
    var forFalse = await svc.SendFeeAnnouncement(no.Id, spec);
    outbox.Sent.Should().BeEmpty("null and false verification are refused before any send");
    forNull.IsFailure().Should().BeTrue();
    forFalse.IsFailure().Should().BeTrue();

    var forTrue = await svc.SendFeeAnnouncement(yes.Id, spec);
    forTrue.IsSuccess().Should().BeTrue();
    var message = outbox.Sent.Should().ContainSingle().Subject;
    message.To.Should().Be(yes.Email);
    message.FromEmail.Should().Be("noreply@snatcherseal.com");
  }

  [Fact]
  public async Task Broadcast_reaches_a_verified_user_and_neither_unverified_nor_unreported_ones()
  {
    if (Conn is null)
      return;
    var (svc, outbox, db) = Make();
    var (nul, no, yes) = await Seed(db);

    var result = await svc.BroadcastFeeAnnouncement(new FeeAnnouncementSpec { Type = FeeType.Deposit });

    result.IsSuccess().Should().BeTrue();
    var recipients = outbox.Sent.Select(x => x.To).ToArray();
    recipients.Should().Contain(yes.Email);
    recipients.Should().NotContain(nul.Email);
    recipients.Should().NotContain(no.Email);
    outbox.Sent.Should().OnlyContain(x => x.FromEmail == "noreply@snatcherseal.com");
  }
}
