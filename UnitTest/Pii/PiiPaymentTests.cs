using System.Text.Json;
using App.Modules.Payments.Airwallex;
using CSharp_Result;
using Domain;
using Domain.Payment;
using Domain.Transaction;
using Domain.Wallet;
using FluentAssertions;
using Xunit;

namespace UnitTest.Pii;

// Deposit status, status history and currency are gateway free text: staff see a
// fixed vocabulary, historical rows included, through the real controller.
public class PiiPaymentTests : IAsyncLifetime
{
  private const string Admin = "admin";
  private const string Leak = "jane.doe@example.com 4242424242424242";

  private PiiHost host = null!;
  private PaymentSearch? lastSearch;

  public async Task InitializeAsync()
  {
    var payments = StubProxy.Of<IPaymentService>(s =>
      s.On(
          nameof(IPaymentService.Search),
          a =>
          {
            this.lastSearch = (PaymentSearch)a[0];
            return Done.Of((IEnumerable<PaymentPrincipal>)[Historical()]);
          }
        )
        .On(nameof(IPaymentService.GetById), _ => Done.Of((Payment?)HistoricalPayment()))
        .On(nameof(IPaymentService.GetByRef), _ => Done.Of((Payment?)HistoricalPayment()))
        .On(
          nameof(IPaymentService.ListCaptured),
          _ => Done.Of(
            (IEnumerable<CapturedPayment>)[
              new CapturedPayment
              {
                PaymentIntentId = "int_1",
                CapturedAmount = 10m,
                Currency = "SGD " + Leak,
                CreatedAt = DateTimeOffset.UtcNow,
                Status = "SUCCEEDED " + Leak,
              },
            ]
          )
        )
    );
    this.host = await PiiHost.Start(payments);
  }

  public async Task DisposeAsync() => await this.host.DisposeAsync();

  private static PaymentPrincipal Historical() =>
    new()
    {
      Reference = new PaymentReference { Id = Guid.NewGuid(), ExternalReference = "int_1", Gateway = "Airwallex" },
      CreatedAt = DateTimeOffset.UtcNow,
      Record = new PaymentRecord
      {
        Amount = 10m,
        CapturedAmount = 10m,
        Currency = "sgd " + Leak,
        LastUpdated = DateTimeOffset.UtcNow,
        Status = "pending_for " + Leak,
        AdditionalData = JsonDocument.Parse("{}"),
      },
      Statuses = new Dictionary<string, DateTimeOffset>
      {
        ["created"] = DateTimeOffset.UtcNow.AddMinutes(-10),
        ["REQUIRES_PAYMENT_METHOD"] = DateTimeOffset.UtcNow.AddMinutes(-9),
        ["weird one " + Leak] = DateTimeOffset.UtcNow.AddMinutes(-5),
        ["another weird"] = DateTimeOffset.UtcNow.AddMinutes(-2),
        ["pending_for " + Leak] = DateTimeOffset.UtcNow,
      },
    };

  private static Payment HistoricalPayment() =>
    new()
    {
      Principal = Historical(),
      Wallet = new WalletPrincipal
      {
        Id = Guid.NewGuid(),
        UserId = PiiKit.Victim,
        Record = new WalletRecord { Usable = 1, WithdrawReserve = 0, BookingReserve = 0 },
      },
      Transaction = new TransactionPrincipal
      {
        Id = Guid.NewGuid(),
        CreatedAt = DateTime.UtcNow,
        OwnerUserId = PiiKit.Victim,
        Record = new TransactionRecord
        {
          Name = "Priority Queue Fee",
          Description = "A priority fee of SGD 5.00 has been charged to move the booking for 'LIM MEI LING' in the direction",
          Type = TransactionType.PriorityFee,
          Amount = 5m,
          From = "Usable",
          To = "Platform",
        },
      },
    };

  private static void AssertSafe(JsonElement principal)
  {
    principal.GetProperty("status").GetString().Should().Be("UNRECOGNIZED");
    principal.GetProperty("currency").GetString().Should().Be("XXX");
    var keys = principal.GetProperty("statuses").EnumerateObject().Select(x => x.Name).Order().ToArray();
    keys.Should().Equal("CREATED", "REQUIRES_PAYMENT_METHOD", "UNRECOGNIZED");
  }

  [Fact]
  public async Task The_deposit_list_shows_a_fixed_vocabulary_for_status_history_and_currency()
  {
    var res = await this.host.Get("/api/v1.0/Payment", PiiKit.Staff, Admin);

    res.Status.Should().Be(200);
    AssertSafe(res.Body[0]);
    res.Raw.Should().NotContain("jane").And.NotContain("4242").And.NotContain("weird");
  }

  [Fact]
  public async Task The_history_keys_that_collapse_to_one_word_keep_the_latest_time()
  {
    var res = await this.host.Get("/api/v1.0/Payment", PiiKit.Staff, Admin);

    var unrecognized = res.Body[0].GetProperty("statuses").GetProperty("UNRECOGNIZED").GetDateTime();
    var older = res.Body[0].GetProperty("statuses").GetProperty("REQUIRES_PAYMENT_METHOD").GetDateTime();
    unrecognized.Should().BeAfter(DateTime.UtcNow.AddMinutes(-1), "the latest of the three collapsed keys wins");
    older.Should().BeBefore(unrecognized);
  }

  [Theory]
  [InlineData("/api/v1.0/Payment/id/")]
  [InlineData("/api/v1.0/Payment/reference/int_1")]
  public async Task The_deposit_detail_is_safe_and_its_nested_transaction_hides_the_passenger_name(string path)
  {
    var res = await this.host.Get(path.EndsWith('/') ? path + Guid.NewGuid() : path, PiiKit.Staff, Admin);

    res.Status.Should().Be(200);
    AssertSafe(res.Body.GetProperty("principal"));
    res.Raw.Should().NotContain("jane").And.NotContain("LIM MEI LING");
    res.Body.GetProperty("transaction").GetProperty("description").GetString().Should().Be(Domain.Pii.PiiText.PriorityFeeChargeText);
  }

  [Fact]
  public async Task The_captured_list_is_safe_too()
  {
    var res = await this.host.Get("/api/v1.0/Payment/captured", PiiKit.Staff, Admin);

    res.Status.Should().Be(200);
    res.Raw.Should().NotContain("jane").And.NotContain("4242");
    res.Body[0].GetProperty("status").GetString().Should().Be("UNRECOGNIZED");
    res.Body[0].GetProperty("currency").GetString().Should().Be("XXX");
  }

  [Fact]
  public void Ingestion_stores_only_the_fixed_vocabulary_and_still_recognises_success()
  {
    var adapter = new AirwallexEventAdapter();
    static AirwallexEvent Evt(string status, string currency) =>
      AirwallexEventParser.Parse(
        System.Text.Json.JsonSerializer.Serialize(
          new
          {
            name = "payment_intent.succeeded",
            data = new
            {
              @object = new
              {
                request_id = Guid.NewGuid().ToString(),
                status,
                currency,
                amount = 10,
                captured_amount = 10,
              },
            },
          }
        )
      )!;

    var weird = adapter.ProcessEvent(Evt("PAYING_NOW " + Leak, "SGD " + Leak));
    var ok = adapter.ProcessEvent(Evt("SUCCEEDED", "sgd"));

    weird.Item2.Status.Should().Be("UNRECOGNIZED");
    weird.Item2.Currency.Should().Be("XXX");
    weird.Item3.Should().BeFalse();
    ok.Item2.Status.Should().Be("SUCCEEDED");
    ok.Item2.Currency.Should().Be("SGD");
    ok.Item3.Should().BeTrue("a verified success still credits");
  }

  [Theory]
  [InlineData("succeeded")]
  [InlineData(" SUCCEEDED ")]
  [InlineData("Succeeded")]
  [InlineData("SUCCEEDED\n")]
  public void Normalising_a_status_can_never_credit_what_the_exact_rule_would_not(string raw)
  {
    var adapter = new AirwallexEventAdapter();
    var evt = AirwallexEventParser.Parse(
      System.Text.Json.JsonSerializer.Serialize(
        new
        {
          name = "payment_intent.succeeded",
          data = new { @object = new { request_id = Guid.NewGuid().ToString(), status = raw, currency = "SGD", amount = 10, captured_amount = 10 } },
        }
      )
    )!;

    var (_, record, complete) = adapter.ProcessEvent(evt);

    complete.Should().BeFalse("only the exact verified word credits, as before");
    record.Status.Should().Be("UNRECOGNIZED", "and it is never stored as the SUCCEEDED the replay check trusts");
    PaymentVocabulary.Ingest(raw).Should().Be("UNRECOGNIZED");
  }

  [Fact]
  public void Ingestion_keeps_our_own_created_word_and_exact_gateway_words()
  {
    PaymentVocabulary.Ingest("CREATED").Should().Be("CREATED");
    PaymentVocabulary.Ingest("SUCCEEDED").Should().Be("SUCCEEDED");
    PaymentVocabulary.Ingest("REQUIRES_PAYMENT_METHOD").Should().Be("REQUIRES_PAYMENT_METHOD");
    PaymentVocabulary.Ingest(null).Should().Be("UNRECOGNIZED");
    PaymentVocabulary.Status("created").Should().Be("CREATED", "a historical lowercase key still reads as ours");
  }

  [Fact]
  public async Task The_wallet_owner_who_is_also_an_admin_keeps_the_original_values()
  {
    var path = $"/api/v1.0/Payment/id/{Guid.NewGuid()}";

    var owner = await this.host.Get(path, PiiKit.Victim, Admin);
    var staff = await this.host.Get(path, PiiKit.Staff, Admin);

    owner.Body.GetProperty("principal").GetProperty("status").GetString().Should().StartWith("pending_for");
    owner.Body.GetProperty("principal").GetProperty("currency").GetString().Should().StartWith("sgd ");
    owner.Body.GetProperty("transaction").GetProperty("description").GetString().Should().Contain("LIM MEI LING", "their own ledger text is untouched");
    staff.Body.GetProperty("principal").GetProperty("status").GetString().Should().Be("UNRECOGNIZED");
  }

  [Theory]
  [InlineData("succeeded", "SUCCEEDED")]
  [InlineData("UNRECOGNIZED", "UNRECOGNIZED")]
  [InlineData("anything else", "UNRECOGNIZED")]
  public void The_status_filter_uses_the_same_safe_rule(string wanted, string expected)
  {
    PaymentVocabulary.Status(wanted).Should().Be(expected);
  }
}
