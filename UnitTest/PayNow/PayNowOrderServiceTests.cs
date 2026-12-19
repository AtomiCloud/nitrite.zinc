using CSharp_Result;
using Domain.Booking;
using Domain.PayNow;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using UnitTest.Cards;

namespace UnitTest.PayNow;

public class PayNowOrderServiceTests
{
  private readonly FakePayNowOrders orders = new();
  private readonly FakePayNowGateway gateway = new();
  private readonly FakeNotifier notifier = new();
  private readonly CountingCdc cdc = new();
  private PayNowPayee? payee = new("Tan Wei Ming", "+6591234567");
  private Stub<IBookingSubmitService>? submitStub;

  private PayNowOrderService Service()
  {
    var submit = Stub<IBookingSubmitService>.Make(out var stub);
    this.submitStub = stub;
    stub.Handlers["SubmitPayNow"] = args =>
    {
      // the database half: one order of two bookings, created like the real repository would
      var o = this.orders.Add(qr: null, intentId: null);
      return Task.FromResult((Result<PayNowSubmitted>)new PayNowSubmitted(o.Id, true));
    };
    return new PayNowOrderService(this.orders, this.gateway, this.orders, new FakePayees(this.payee), this.notifier,
      submit, this.cdc, new PassThroughTx(), new PayNowSettings(), NullLogger<PayNowOrderService>.Instance);
  }

  private static BookingSubmitRequest Request() => new([], "36");

  [Fact]
  public async Task Create_without_a_PayNow_profile_is_refused_before_anything_is_made()
  {
    this.payee = null;
    var r = await this.Service().Create("user-1", "k1", "h", Request(), null, 10);

    r.FailureOrDefault().Should().BeOfType<BookingSubmitException>()
      .Which.Code.Should().Be("paynow_profile_required");
    this.submitStub!.Calls.Should().BeEmpty();
    this.gateway.Calls.Should().BeEmpty();
  }

  [Fact]
  public async Task Create_returns_the_QR_and_keeps_the_earlier_of_our_and_the_gateway_expiry()
  {
    var gatewayExpiry = DateTime.UtcNow.AddMinutes(3);
    this.gateway.OnCreate = (_, amount) => new PayNowQr
    {
      Intent = FakePayNowGateway.Intent("int_9", PayNowIntentState.Open, amount),
      ClientSecret = "secret",
      QrCode = "00020101021226580009SG.PAYNOW",
      ExpiresAt = gatewayExpiry,
    };

    var r = await this.Service().Create("user-1", "k1", "h", Request(), null, 10);

    var o = r.Get();
    o.Status.Should().Be(PayNowOrderStatus.AwaitingPayment);
    o.QrCode.Should().Be("00020101021226580009SG.PAYNOW");
    o.IntentId.Should().Be("int_9");
    o.ExpiresAt.Should().Be(gatewayExpiry);
    o.BookingIds.Should().AllSatisfy(b => this.orders.Bookings[b].Should().Be(BookStatus.AwaitingPayment));
    this.cdc.Actions.Should().BeEmpty("tin hears of the bookings only when they are paid");
  }

  [Fact]
  public async Task Create_when_the_gateway_cannot_make_a_QR_is_a_502_and_the_order_and_bookings_are_cancelled()
  {
    this.gateway.OnCreate = (_, _) => new HttpRequestException("down");

    var r = await this.Service().Create("user-1", "k1", "h", Request(), null, 10);

    r.FailureOrDefault().Should().BeOfType<BookingSubmitException>()
      .Which.Status.Should().Be(502);
    var o = this.orders.Orders.Values.Single();
    o.Status.Should().Be(PayNowOrderStatus.Cancelled);
    o.BookingIds.Should().AllSatisfy(b => this.orders.Bookings[b].Should().Be(BookStatus.Cancelled));
    this.orders.Owed.Should().BeEmpty("no money moved");
  }

  [Fact]
  public async Task Create_whose_intent_is_already_paid_queues_the_bookings_at_once()
  {
    this.gateway.OnCreate = (_, amount) => new PayNowQr
    {
      Intent = FakePayNowGateway.Intent("int_1", PayNowIntentState.Succeeded, amount),
    };

    var r = await this.Service().Create("user-1", "k1", "h", Request(), null, 10);

    r.Get().Status.Should().Be(PayNowOrderStatus.Paid);
    r.Get().BookingIds.Should().AllSatisfy(b => this.orders.Bookings[b].Should().Be(BookStatus.Pending));
    this.cdc.Actions.Should().Contain("create");
    this.notifier.Receipts.Should().ContainSingle();
  }

  [Fact]
  public async Task A_replay_of_an_order_that_has_its_QR_makes_no_gateway_call()
  {
    var existing = this.orders.Add();
    var svc = this.Service();
    this.submitStub!.Handlers["SubmitPayNow"] = _ =>
      Task.FromResult((Result<PayNowSubmitted>)new PayNowSubmitted(existing.Id, false));

    var r = await svc.Create("user-1", "k1", "h", Request(), null, 10);

    r.Get().Id.Should().Be(existing.Id);
    this.gateway.Calls.Should().BeEmpty();
  }

  [Fact]
  public async Task A_paid_webhook_queues_every_booking_once_and_sends_one_receipt_even_when_redelivered()
  {
    var o = this.orders.Add(amount: 36m);
    this.gateway.OnGet = id => FakePayNowGateway.Intent(id, PayNowIntentState.Succeeded, 36m);
    var svc = this.Service();

    (await svc.OnIntentEvent(PayNowIds.Confirm(o.Id), "int_1")).IsSuccess().Should().BeTrue();
    (await svc.OnIntentEvent(PayNowIds.Request(o.Id), "int_1")).IsSuccess().Should().BeTrue();

    this.orders.Orders[o.Id].Status.Should().Be(PayNowOrderStatus.Paid);
    this.orders.Orders[o.Id].PaidAmount.Should().Be(36m);
    o.BookingIds.Should().AllSatisfy(b => this.orders.Bookings[b].Should().Be(BookStatus.Pending));
    this.orders.Activations.Should().Be(1);
    this.notifier.Receipts.Should().ContainSingle();
    this.cdc.Actions.Should().ContainSingle(a => a == "create");
  }

  [Fact]
  public async Task A_payment_of_a_different_amount_is_parked_and_nothing_is_queued()
  {
    var o = this.orders.Add(amount: 36m);
    this.gateway.OnGet = id => FakePayNowGateway.Intent(id, PayNowIntentState.Succeeded, 30m);

    await this.Service().OnIntentEvent(PayNowIds.Request(o.Id), "int_1");

    this.orders.Orders[o.Id].Status.Should().Be(PayNowOrderStatus.RequireManualIntervention);
    o.BookingIds.Should().AllSatisfy(b => this.orders.Bookings[b].Should().Be(BookStatus.AwaitingPayment));
    this.notifier.Receipts.Should().BeEmpty();
  }

  [Fact]
  public async Task A_payment_in_another_currency_is_parked()
  {
    var o = this.orders.Add(amount: 36m);
    this.gateway.OnGet = id => FakePayNowGateway.Intent(id, PayNowIntentState.Succeeded, 36m, "MYR");

    await this.Service().OnIntentEvent(PayNowIds.Request(o.Id), "int_1");

    this.orders.Orders[o.Id].Status.Should().Be(PayNowOrderStatus.RequireManualIntervention);
  }

  [Fact]
  public async Task The_webhook_body_is_never_trusted_an_open_intent_moves_nothing()
  {
    var o = this.orders.Add();
    this.gateway.OnGet = id => FakePayNowGateway.Intent(id, PayNowIntentState.Open, 36m);

    await this.Service().OnIntentEvent(PayNowIds.Request(o.Id), "int_1");

    this.orders.Orders[o.Id].Status.Should().Be(PayNowOrderStatus.AwaitingPayment);
    this.orders.Checks.Should().Be(1);
  }

  [Fact]
  public async Task An_event_for_no_known_order_is_acknowledged_without_a_gateway_call()
  {
    var r = await this.Service().OnIntentEvent(PayNowIds.Request(Guid.NewGuid()), "int_x");

    r.IsSuccess().Should().BeTrue();
    this.gateway.Calls.Should().BeEmpty();
  }

  [Fact]
  public async Task A_gateway_outage_on_a_webhook_is_a_failure_so_the_gateway_redelivers()
  {
    var o = this.orders.Add();
    this.gateway.OnGet = _ => new HttpRequestException("down");

    var r = await this.Service().OnIntentEvent(PayNowIds.Request(o.Id), "int_1");

    r.IsFailure().Should().BeTrue();
  }

  [Fact]
  public async Task The_sweeper_expires_an_unpaid_order_after_cancelling_its_intent()
  {
    var o = this.orders.Add(expiresAt: DateTime.UtcNow.AddSeconds(-1));

    await this.Service().Sweep(10);

    this.gateway.Calls.Should().Contain("cancel");
    this.orders.Orders[o.Id].Status.Should().Be(PayNowOrderStatus.Expired);
    o.BookingIds.Should().AllSatisfy(b => this.orders.Bookings[b].Should().Be(BookStatus.Cancelled));
    this.orders.Owed.Should().BeEmpty();
  }

  [Fact]
  public async Task Expiry_honours_a_payment_that_won_the_race()
  {
    var o = this.orders.Add(expiresAt: DateTime.UtcNow.AddSeconds(-1), amount: 36m);
    this.gateway.OnCancel = id => FakePayNowGateway.Intent(id, PayNowIntentState.Succeeded, 36m);

    await this.Service().Sweep(10);

    this.orders.Orders[o.Id].Status.Should().Be(PayNowOrderStatus.Paid);
    o.BookingIds.Should().AllSatisfy(b => this.orders.Bookings[b].Should().Be(BookStatus.Pending));
  }

  [Fact]
  public async Task Expiry_keeps_the_order_open_when_the_gateway_cannot_cancel()
  {
    var o = this.orders.Add(expiresAt: DateTime.UtcNow.AddSeconds(-1));
    this.gateway.OnCancel = _ => new HttpRequestException("down");

    await this.Service().Sweep(10);

    this.orders.Orders[o.Id].Status.Should().Be(PayNowOrderStatus.AwaitingPayment, "retried next tick, never guessed");
  }

  [Fact]
  public async Task Money_after_the_order_closed_is_LatePaid_and_every_booking_is_owed_its_full_refund()
  {
    var o = this.orders.Add(PayNowOrderStatus.Expired, amount: 36m);
    this.gateway.OnGet = id => FakePayNowGateway.Intent(id, PayNowIntentState.Succeeded, 36m);

    await this.Service().OnIntentEvent(PayNowIds.Request(o.Id), "int_1");

    this.orders.Orders[o.Id].Status.Should().Be(PayNowOrderStatus.LatePaid);
    this.orders.Owed.Should().HaveCount(2).And.OnlyContain(x => x.Amount == null && x.Reason == PayNowRefundReason.LatePaid);
    o.BookingIds.Should().AllSatisfy(b => this.orders.Bookings[b].Should().Be(BookStatus.Cancelled));
    this.notifier.Receipts.Should().BeEmpty();
  }

  [Fact]
  public async Task The_customer_cancels_an_open_order()
  {
    var o = this.orders.Add();

    var r = await this.Service().Cancel("user-1", o.Id);

    r.Get().Status.Should().Be(PayNowOrderStatus.Cancelled);
    o.BookingIds.Should().AllSatisfy(b => this.orders.Bookings[b].Should().Be(BookStatus.Cancelled));
  }

  [Fact]
  public async Task Cancelling_someone_elses_order_is_not_found()
  {
    var o = this.orders.Add();

    var r = await this.Service().Cancel("user-2", o.Id);

    r.IsFailure().Should().BeTrue();
    this.orders.Orders[o.Id].Status.Should().Be(PayNowOrderStatus.AwaitingPayment);
  }

  [Fact]
  public async Task A_poll_rereads_the_gateway_only_after_the_throttle()
  {
    var o = this.orders.Add();
    this.orders.Orders[o.Id] = this.orders.Orders[o.Id] with { LastCheckedAt = DateTime.UtcNow };
    var svc = this.Service();

    await svc.Get("user-1", o.Id, refresh: true);
    this.gateway.Calls.Should().BeEmpty();

    this.orders.Orders[o.Id] = this.orders.Orders[o.Id] with { LastCheckedAt = DateTime.UtcNow.AddSeconds(-11) };
    this.gateway.OnGet = id => FakePayNowGateway.Intent(id, PayNowIntentState.Succeeded, 36m);
    var r = await svc.Get("user-1", o.Id, refresh: true);

    this.gateway.Calls.Should().Equal("get");
    r.Get()!.Status.Should().Be(PayNowOrderStatus.Paid);
  }

  [Fact]
  public async Task A_poll_of_an_expired_order_closes_it()
  {
    var o = this.orders.Add(expiresAt: DateTime.UtcNow.AddSeconds(-1));

    var r = await this.Service().Get("user-1", o.Id, refresh: true);

    r.Get()!.Status.Should().Be(PayNowOrderStatus.Expired);
  }

  [Fact]
  public async Task The_sweeper_sends_a_receipt_the_paid_path_could_not()
  {
    var o = this.orders.Add(PayNowOrderStatus.Paid);
    this.orders.Orders[o.Id] = this.orders.Orders[o.Id] with { PaidAt = DateTime.UtcNow.AddMinutes(-5) };

    await this.Service().Sweep(10);

    this.notifier.Receipts.Should().Equal(o.Id);
    this.orders.Orders[o.Id].ReceiptEmailSentAt.Should().NotBeNull();
  }
}

public class PayNowValueTests
{
  [Theory]
  [InlineData("ssn_0123456789abcdef0123456789abcdef", true)]
  [InlineData("ssn_0123456789abcdef0123456789abcdef_c", true)]
  [InlineData("ssn_0123456789abcdef0123456789abcdef_x", true)]
  [InlineData("ssa_0123456789abcdef0123456789abcdef", false)]
  [InlineData("ssn_short", false)]
  [InlineData("", false)]
  [InlineData(null, false)]
  public void Order_ids_are_read_back_from_every_request_id_of_an_order(string? requestId, bool found)
  {
    var id = PayNowIds.OrderId(requestId);
    if (found)
      id.Should().Be(Guid.ParseExact("0123456789abcdef0123456789abcdef", "N"));
    else
      id.Should().BeNull();
  }

  [Fact]
  public void Every_request_id_of_an_order_keeps_the_PayNow_route_prefix()
  {
    var id = Guid.NewGuid();
    new[] { PayNowIds.Request(id), PayNowIds.Confirm(id), PayNowIds.Cancel(id) }
      .Should().AllSatisfy(r => r.Should().StartWith("ssn_"))
      .And.AllSatisfy(r => PayNowIds.OrderId(r).Should().Be(id));
  }

  [Theory]
  [InlineData(36.0, 36.0)]
  [InlineData(12.345, 12.35)]
  [InlineData(12.3449, 12.34)]
  [InlineData(1.005, 1.01)]
  public void The_QR_amount_is_whole_cents(decimal quoted, decimal gateway) =>
    PayNowAmounts.Gateway(quoted).Should().Be(gateway);

  [Fact]
  public void A_QR_never_outlives_the_earliest_purchase_cutoff()
  {
    var now = new DateTime(2026, 12, 19, 0, 0, 0, DateTimeKind.Utc);
    // departs 11:00 SGT = 03:00 UTC; cutoff 3h before = 00:00 UTC; one minute margin = 23:59
    var soon = new BookingRecord
    {
      Date = new DateOnly(2026, 12, 19),
      Time = new TimeOnly(11, 10),
      Direction = Domain.Timings.TrainDirection.JToW,
      Passenger = new Domain.Passenger.PassengerRecord
      {
        FullName = "A",
        Gender = Domain.Passenger.PassengerGender.M,
        PassportExpiry = new DateOnly(2035, 1, 1),
        PassportNumber = "X",
      },
    };
    var later = soon with { Date = new DateOnly(2026, 12, 25) };

    PayNowExpiry.For(now, TimeSpan.FromMinutes(10), [later]).Should().Be(now.AddMinutes(10));
    // 11:10 SGT = 03:10 UTC; cutoff 00:10 UTC; minus a minute = 00:09
    PayNowExpiry.For(now, TimeSpan.FromMinutes(10), [later, soon]).Should().Be(now.AddMinutes(9));
  }

  [Fact]
  public void Masks_show_only_what_staff_and_emails_need()
  {
    PayNowMask.Phone("+6591234567").Should().Be("+65 ****4567");
    PayNowMask.Name("Tan Wei Ming").Should().Be("T** W** M**");
  }

  [Theory]
  [InlineData("SUCCEEDED", PayNowIntentState.Succeeded)]
  [InlineData("CANCELLED", PayNowIntentState.Cancelled)]
  [InlineData("REQUIRES_CUSTOMER_ACTION", PayNowIntentState.Open)]
  [InlineData("REQUIRES_PAYMENT_METHOD", PayNowIntentState.Open)]
  public void Gateway_statuses_map_to_our_three_states(string status, PayNowIntentState state) =>
    App.Modules.PayNow.Data.AirwallexPayNowGateway
      .View(new App.Modules.Payments.Airwallex.AirwallexPayNowIntentRes { Id = "int_1", Status = status })
      .State.Should().Be(state);

  [Fact]
  public void A_PayNow_intent_event_with_a_suffixed_request_id_routes_to_the_PayNow_handler()
  {
    var evt = new App.Modules.Payments.Airwallex.AirwallexEvent
    {
      Name = "payment_intent.succeeded",
      Data = new App.Modules.Payments.Airwallex.AirwallexEventData
      {
        Object = new App.Modules.Payments.Airwallex.AirwallexEventDataObject
        {
          RequestId = PayNowIds.Confirm(Guid.NewGuid()),
        },
      },
    };
    App.Modules.Payments.Airwallex.AirwallexWebhookRouter.Classify(evt)
      .Should().Be(App.Modules.Payments.Airwallex.WebhookRoute.PayNowOrder);
  }
}

public class PayNowBookingReadTests
{
  private static App.Modules.Bookings.API.V1.BookingPrincipalRes Res(Guid id, string status, string method = "paynow") =>
    new(id, "user-1", "2030-01-01", "08:30", "JToW",
      new App.Modules.Bookings.API.V1.BookingPassengerRes("A", "M", "2035-01-01", "X"),
      DateTime.UtcNow, null, null, null, null, status, false, 0, null, method);

  [Fact]
  public async Task PayNow_bookings_show_whether_they_are_paid_and_where_their_refund_stands()
  {
    var ledger = new FakePayNowOrders();
    var unpaid = Guid.NewGuid();
    var queued = Guid.NewGuid();
    var refunded = Guid.NewGuid();
    ledger.Refunds[refunded] = new PayNowRefund
    {
      Id = Guid.NewGuid(),
      BookingId = refunded,
      OrderId = Guid.NewGuid(),
      UserId = "user-1",
      Amount = 12m,
      Reason = PayNowRefundReason.Cancelled,
      Status = PayNowRefundStatus.Due,
      PayeeLegalName = "x",
      PayeePhone = "+6591234567",
    };
    var reader = UnitTest.Cards.Stub<Domain.Card.IBookingPaymentReader>.Make(out _);
    var enricher = new App.Modules.Bookings.API.V1.BookingPaymentEnricher(reader, ledger);

    var r = (await enricher.Enrich([Res(unpaid, "AwaitingPayment"), Res(queued, "Pending"), Res(refunded, "Cancelled")])).Get().ToList();

    r[0].PaymentState.Should().Be("AwaitingPayment");
    r[0].RefundState.Should().Be("None");
    r[1].PaymentState.Should().Be("Paid");
    r[2].RefundState.Should().Be("Pending");
    r[2].RefundAmount.Should().Be(12m);
  }

  [Fact]
  public async Task Wallet_bookings_keep_every_payment_field_empty()
  {
    var reader = UnitTest.Cards.Stub<Domain.Card.IBookingPaymentReader>.Make(out _);
    var enricher = new App.Modules.Bookings.API.V1.BookingPaymentEnricher(reader, new FakePayNowOrders());

    var r = (await enricher.Enrich([Res(Guid.NewGuid(), "Pending", "wallet")])).Get().Single();

    r.PaymentState.Should().BeNull();
    r.RefundState.Should().BeNull();
  }
}
