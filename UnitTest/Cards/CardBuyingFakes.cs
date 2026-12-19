using System.Reflection;
using CSharp_Result;
using Domain;
using Domain.Booking;
using Domain.Card;
using Domain.Passenger;
using Domain.Timings;
using Domain.Transaction;
using Domain.User;
using Domain.Wallet;
using Microsoft.Extensions.Logging.Abstractions;

namespace UnitTest.Cards;

// IBookingRepository stub: only Get / Update are used by card buying; any other
// call fails the test loudly.
public class BookingRepoProxy : DispatchProxy
{
  public Booking? Booking;
  public int UpdateCalls;
  public BookStatus? LastStatus;
  public Action? OnGet;
  public bool GetFails;
  public int ResolveCalls;
  public Result<Unit> ResolveResult = new Unit();

  protected override object? Invoke(MethodInfo? m, object?[]? args)
  {
    switch (m!.Name)
    {
      case "Get":
      case "GetForTransition":
        this.OnGet?.Invoke();
        if (this.GetFails)
          return Task.FromResult((Result<Booking?>)new InvalidOperationException("db down"));
        return Task.FromResult(new Result<Booking?>(this.Booking));
      case "CheckBuying":
      case "CheckFeatureCompletion":
      case "RecomputeParty":
        return Task.FromResult(new Unit().ToResult());
      case "ResolveKtmbNotPaid":
        this.ResolveCalls++;
        return Task.FromResult(this.ResolveResult);
      case "StartBuying":
        return this.Invoke(typeof(IBookingRepository).GetMethod("Update"),
          [null, args![0], new BookingStatus { Status = BookStatus.Buying, CompletedAt = null }, null, null]);
      case "Update":
        this.UpdateCalls++;
        var status = (BookingStatus?)args![2];
        this.LastStatus = status?.Status;
        if (this.Booking != null && status != null)
          this.Booking = this.Booking with
          {
            Principal = this.Booking.Principal with { Status = status },
          };
        return Task.FromResult(new Result<BookingPrincipal?>(this.Booking?.Principal));
      default:
        throw new NotImplementedException(m.Name);
    }
  }

  public static BookingRepoProxy Make(Booking? booking, out IBookingRepository repo)
  {
    repo = DispatchProxy.Create<IBookingRepository, BookingRepoProxy>();
    var p = (BookingRepoProxy)(object)repo;
    p.Booking = booking;
    return p;
  }
}

public sealed class FakeChargeRepo(TimeProvider clock) : ICardChargeRepository
{
  public readonly List<CardCharge> Charges = [];

  private static bool Live(CardCharge c) => CardChargeStates.Live.Contains(c.State);

  private void Put(CardCharge c)
  {
    var i = this.Charges.FindIndex(x => x.Id == c.Id);
    this.Charges[i] = c;
  }

  public Task<Result<CardCharge?>> OpenAuthorizing(Guid bookingId, Guid savedCardId, string userId, decimal amount)
  {
    if (this.Charges.Any(c => c.BookingId == bookingId && Live(c)))
      return Task.FromResult(((CardCharge?)null).ToResult());
    var now = clock.GetUtcNow().UtcDateTime;
    var c = new CardCharge
    {
      Id = Guid.NewGuid(),
      BookingId = bookingId,
      SavedCardId = savedCardId,
      UserId = userId,
      Amount = amount,
      State = CardChargeState.Authorizing,
      CreatedAt = now,
      UpdatedAt = now,
    };
    this.Charges.Add(c);
    return Task.FromResult(c.ToResult());
  }

  public Task<Result<CardCharge?>> Get(Guid id) =>
    Task.FromResult(this.Charges.FirstOrDefault(x => x.Id == id).ToResult());

  public Task<Result<CardCharge?>> GetCurrentLocked(Guid bookingId) => this.GetLiveForBooking(bookingId);

  public Task<Result<CardCharge?>> GetLiveForBooking(Guid bookingId) =>
    Task.FromResult(this.Charges.FirstOrDefault(x => x.BookingId == bookingId && Live(x)).ToResult());

  public Task<Result<bool>> Transition(Guid id, CardChargeState from, CardChargeState to, string? intentId = null, string? declineCode = null, string? declineMessage = null)
  {
    var c = this.Charges.FirstOrDefault(x => x.Id == id && x.State == from);
    if (c == null)
      return Task.FromResult(false.ToResult());
    this.Put(
      c with
      {
        State = to,
        IntentId = intentId ?? c.IntentId,
        DeclineCode = declineCode ?? c.DeclineCode,
        DeclineMessage = declineMessage ?? c.DeclineMessage,
      }
    );
    return Task.FromResult(true.ToResult());
  }

  // the booking the (fake) database holds: the guarded update reads THIS, never a snapshot
  public BookingRepoProxy? Bookings;
  public bool FailAuthorizeWrite;

  public Task<Result<bool>> AuthorizeAndStartBuying(Guid chargeId, Guid bookingId, string intentId)
  {
    if (this.FailAuthorizeWrite)
      return Task.FromResult((Result<bool>)new InvalidOperationException("db down"));
    var b = this.Bookings?.Booking;
    var c = this.Charges.FirstOrDefault(x => x.Id == chargeId && x.State == CardChargeState.Authorizing);
    if (
      b == null
      || c == null
      || b.Principal.Status.Status != BookStatus.Pending
      || b.Principal.Complete.BookingNumber != null
    )
      return Task.FromResult(false.ToResult());
    this.Bookings!.Booking = b with
    {
      Principal = b.Principal with { Status = new BookingStatus { Status = BookStatus.Buying, CompletedAt = null } },
    };
    this.Put(c with { State = CardChargeState.Authorized, IntentId = intentId });
    return Task.FromResult(true.ToResult());
  }

  public BookStatus? BookingStatusForUnresolved;

  // a charge that backed off is not listed again in this fake (the real one waits NextAttemptAt)
  public readonly Dictionary<Guid, int> Backoffs = [];

  public Task<Result<Unit>> Backoff(Guid chargeId, CardChargeState? expectedState = null)
  {
    if (expectedState != null && this.Charges.FirstOrDefault(x => x.Id == chargeId)?.State != expectedState)
      return Task.FromResult(new Unit().ToResult());
    this.Backoffs[chargeId] = this.Backoffs.GetValueOrDefault(chargeId) + 1;
    return Task.FromResult(new Unit().ToResult());
  }

  public Task<Result<IReadOnlyList<UnresolvedCharge>>> ListUnresolved(DateTime olderThan, int limit)
  {
    var status = this.BookingStatusForUnresolved ?? this.Bookings?.Booking?.Principal.Status.Status ?? BookStatus.Pending;
    IReadOnlyList<UnresolvedCharge> l = this
      .Charges.Where(c =>
        c.UpdatedAt < olderThan
        && !this.Backoffs.ContainsKey(c.Id)
        && (c.State == CardChargeState.Unknown || (c.State == CardChargeState.Authorized && status is not (BookStatus.Buying or BookStatus.Recovering or BookStatus.RequireManualIntervention)))
      )
      .Take(limit)
      .Select(c => new UnresolvedCharge
      {
        Charge = c,
        BookingStatus = this.BookingStatusForUnresolved ?? this.Bookings?.Booking?.Principal.Status.Status ?? BookStatus.Pending,
      })
      .ToList();
    return Task.FromResult(l.ToResult());
  }

  public Task<Result<int>> PromoteStaleAuthorizing(DateTime cutoff)
  {
    var n = 0;
    foreach (var c in this.Charges.Where(x => x.State == CardChargeState.Authorizing && x.UpdatedAt < cutoff).ToList())
    {
      this.Put(c with { State = CardChargeState.Unknown });
      n++;
    }
    return Task.FromResult(n.ToResult());
  }

  public Task<Result<CardCharge?>> RecordUnpaid(Guid bookingId, Guid? attemptId)
  {
    var src = this.Charges.LastOrDefault(x => x.BookingId == bookingId && (attemptId == null || x.Id == attemptId)) ?? this.Charges.LastOrDefault(x => x.BookingId == bookingId);
    if (src == null || this.Charges.Any(x => x.BookingId == bookingId && x.DeclineCode == "late_ticket_unpaid"))
      return Task.FromResult(((CardCharge?)null).ToResult());
    var row = src with { Id = Guid.NewGuid(), State = CardChargeState.CaptureFailed, DeclineCode = "late_ticket_unpaid", IntentId = null };
    this.Charges.Add(row);
    return Task.FromResult(((CardCharge?)row).ToResult());
  }

  public Task<Result<CardCharge?>> StartCapture(Guid bookingId, Guid? attemptId)
  {
    var c = this.Charges.FirstOrDefault(x => x.BookingId == bookingId && x.State == CardChargeState.Authorized && x.IntentId != null && (attemptId == null || x.Id == attemptId));
    if (c == null)
      return Task.FromResult(((CardCharge?)null).ToResult());
    var moved = c with { State = CardChargeState.Capturing };
    this.Put(moved);
    return Task.FromResult(((CardCharge?)moved).ToResult());
  }

  public Task<Result<bool>> MarkCaptured(Guid id, decimal amount)
  {
    var c = this.Charges.FirstOrDefault(x => x.Id == id && x.State == CardChargeState.Capturing);
    if (c != null)
    {
      this.Put(c with { State = CardChargeState.Captured, CapturedAmount = amount });
      if (amount < c.Amount)
        this.Charges.Add(c with { Id = Guid.NewGuid(), State = CardChargeState.CaptureFailed, DeclineCode = "capture_shortfall", Amount = c.Amount - amount, IntentId = null, CapturedAmount = 0m });
    }
    return Task.FromResult((c != null).ToResult());
  }

  // simulate a lost / failed write of the refusal (the charge stays Capturing)
  public bool FailMarkCaptureFailed;

  public Task<Result<bool>> MarkCaptureFailed(Guid id, string? code, bool releasePending)
  {
    if (this.FailMarkCaptureFailed)
      return Task.FromResult(false.ToResult());
    var c = this.Charges.FirstOrDefault(x => x.Id == id && x.State == CardChargeState.Capturing);
    if (c != null)
      this.Put(c with { State = CardChargeState.CaptureFailed, DeclineCode = code, ReleasePending = releasePending });
    return Task.FromResult((c != null).ToResult());
  }

  public Task<Result<IReadOnlyList<CardCharge>>> ListCapturing(DateTime olderThan, int limit)
  {
    IReadOnlyList<CardCharge> l = this.Charges.Where(c => c.State == CardChargeState.Capturing && c.UpdatedAt < olderThan && !this.Backoffs.ContainsKey(c.Id)).Take(limit).ToList();
    return Task.FromResult(l.ToResult());
  }

  public Task<Result<IReadOnlyList<CardCharge>>> ListByState(CardChargeState state, int limit)
  {
    IReadOnlyList<CardCharge> l = this.Charges.Where(c => c.State == state).Take(limit).ToList();
    return Task.FromResult(l.ToResult());
  }

  // the booking status the (fake) database holds for ClaimVoid's idle check
  public BookStatus? ClaimBookingStatus;

  public Task<Result<CardCharge?>> StartVoid(Guid bookingId)
  {
    var c = this.Charges.FirstOrDefault(x => x.BookingId == bookingId && x.State == CardChargeState.Authorized && x.IntentId != null);
    if (c == null)
      return Task.FromResult(((CardCharge?)null).ToResult());
    var moved = c with { State = CardChargeState.Voiding };
    this.Put(moved);
    return Task.FromResult(((CardCharge?)moved).ToResult());
  }

  public Task<Result<bool>> ClaimVoid(Guid chargeId, CardChargeState from, string? intentId, bool bookingMustBeIdle)
  {
    var c = this.Charges.FirstOrDefault(x => x.Id == chargeId && x.State == from);
    var status = this.ClaimBookingStatus ?? this.Bookings?.Booking?.Principal.Status.Status ?? BookStatus.Pending;
    if (c == null || (bookingMustBeIdle && status is BookStatus.Buying or BookStatus.Recovering or BookStatus.RequireManualIntervention))
      return Task.FromResult(false.ToResult());
    this.Put(c with { State = CardChargeState.Voiding, IntentId = intentId ?? c.IntentId });
    return Task.FromResult(true.ToResult());
  }

  public Task<Result<bool>> MarkVoided(Guid id)
  {
    var c = this.Charges.FirstOrDefault(x => x.Id == id && x.State == CardChargeState.Voiding);
    if (c != null)
      this.Put(c with { State = CardChargeState.Voided });
    return Task.FromResult((c != null).ToResult());
  }

  public Task<Result<IReadOnlyList<CardCharge>>> ListVoiding(DateTime olderThan, int limit)
  {
    IReadOnlyList<CardCharge> l = this.Charges.Where(c => c.State == CardChargeState.Voiding && c.UpdatedAt < olderThan && !this.Backoffs.ContainsKey(c.Id)).Take(limit).ToList();
    return Task.FromResult(l.ToResult());
  }

  public Task<Result<IReadOnlyList<CardCharge>>> ListReleasePending(DateTime olderThan, int limit)
  {
    IReadOnlyList<CardCharge> l = this.Charges.Where(c => c.State == CardChargeState.CaptureFailed && c.ReleasePending && c.UpdatedAt < olderThan && !this.Backoffs.ContainsKey(c.Id)).Take(limit).ToList();
    return Task.FromResult(l.ToResult());
  }

  public Task<Result<bool>> MarkReleased(Guid id)
  {
    var c = this.Charges.FirstOrDefault(x => x.Id == id && x.State == CardChargeState.CaptureFailed && x.ReleasePending);
    if (c != null)
      this.Put(c with { ReleasePending = false });
    return Task.FromResult((c != null).ToResult());
  }

  public Task<Result<bool>> Resolve(Guid id)
  {
    var c = this.Charges.FirstOrDefault(x => x.Id == id && x.State == CardChargeState.CaptureFailed && !x.ReleasePending);
    if (c != null)
      this.Put(c with { State = CardChargeState.Voided });
    return Task.FromResult((c != null).ToResult());
  }

  public Task<Result<UnresolvedCharge?>> GetWithBookingStatus(Guid id)
  {
    var c = this.Charges.FirstOrDefault(x => x.Id == id);
    UnresolvedCharge? u = c == null ? null : new UnresolvedCharge { Charge = c, BookingStatus = this.BookingStatusForUnresolved ?? this.Bookings?.Booking?.Principal.Status.Status ?? BookStatus.Pending };
    return Task.FromResult(u.ToResult());
  }

  public Task<Result<bool>> ClaimDeclineEmail(Guid chargeId, string userId, DateTime since)
  {
    var c = this.Charges.First(x => x.Id == chargeId);
    if (c.DeclineEmailSentAt != null)
      return Task.FromResult(false.ToResult());
    if (this.Charges.Any(x => x.UserId == userId && x.DeclineEmailSentAt >= since))
      return Task.FromResult(false.ToResult());
    this.Put(c with { DeclineEmailSentAt = clock.GetUtcNow().UtcDateTime });
    return Task.FromResult(true.ToResult());
  }
}

public sealed class FakePayGateway : ICardPaymentGateway
{
  public Func<CardAuthRequest, CardAuthOutcome> Answer =
    r => new CardAuthOutcome { Kind = CardAuthKind.Authorized, IntentId = "int_" + r.ChargeId.ToString("N") };

  public readonly List<CardAuthRequest> Auths = [];
  public readonly List<string> Voids = [];
  public readonly List<string> Captures = [];
  // the refund the (fake) gateway holds: its answers echo it, like the real gateway's own refund object
  public CardRefund? Known;

  private RefundOutcome Echo(string id, RefundKind kind, CardRefundStatus status) =>
    new()
    {
      Kind = kind,
      RefundId = id,
      Status = status,
      Reason = kind == RefundKind.Refused ? "gateway_failed" : null,
      PaymentIntentId = this.Known?.IntentId,
      Amount = this.Known?.SendAmount,
      Currency = "SGD",
      RequestId = this.Known?.RequestId,
    };

  public Func<CardRefund, RefundOutcome> RefundAnswer = null!;
  public Func<string, RefundOutcome> GetRefundAnswer = null!;
  public readonly List<string> Refunds = [];

  public FakePayGateway()
  {
    this.RefundAnswer = r =>
    {
      this.Known = r;
      return this.Echo("rf_" + r.Id.ToString("N"), RefundKind.Created, CardRefundStatus.Accepted);
    };
    this.GetRefundAnswer = id => this.Echo(id, RefundKind.Created, CardRefundStatus.Settled);
  }

  // an answer for the refund the gateway holds (Known), with a chosen status
  public RefundOutcome Seen(string id, RefundKind kind, CardRefundStatus status = CardRefundStatus.Settled) => this.Echo(id, kind, status);

  public Task<RefundOutcome> Refund(CardRefund refund)
  {
    this.Known = refund;
    this.Refunds.Add(refund.RequestId);
    return Task.FromResult(this.RefundAnswer(refund));
  }

  public Task<RefundOutcome> GetRefund(string gatewayRefundId) => Task.FromResult(this.GetRefundAnswer(gatewayRefundId));

  // what every non-failed refund of the intent already adds up to (null = cannot be read now)
  public decimal? RefundedTotal = 0m;

  public Task<decimal?> RefundedSoFar(string intentId) => Task.FromResult(this.RefundedTotal);

  // every refund the (fake) provider lists against the payment, a dashboard refund included; null = unreadable
  public List<ProviderRefund>? Listed = [];

  public Task<IReadOnlyList<ProviderRefund>?> RefundsOf(string intentId) => Task.FromResult((IReadOnlyList<ProviderRefund>?)this.Listed);

  public Func<CardCharge, CaptureOutcome> CaptureAnswer = c => new CaptureOutcome { Kind = CaptureKind.Captured, Amount = c.Amount };

  public Task<CaptureOutcome> Capture(CardCharge charge)
  {
    this.Captures.Add(charge.IntentId ?? "");
    return Task.FromResult(this.CaptureAnswer(charge));
  }
  public bool VoidSucceeds = true;
  public Action? OnAuthorize;

  public Task<CardAuthOutcome> Authorize(CardAuthRequest request)
  {
    this.Auths.Add(request);
    this.OnAuthorize?.Invoke();
    return Task.FromResult(this.Answer(request));
  }

  public Task<bool> Void(Guid chargeId, string intentId)
  {
    this.Voids.Add(intentId);
    return Task.FromResult(this.VoidSucceeds);
  }

  // what the (fake) gateway says about intents / orders
  public readonly Dictionary<string, GatewayIntent> Intents = [];
  public readonly Dictionary<string, GatewayIntent> ByOrder = [];
  public bool LookupFails;

  public bool SettleSucceeds = true;
  public readonly List<string> Settled = [];

  public Task<bool> SettleOrder(CardCharge charge, string customerId)
  {
    this.Settled.Add(charge.OrderId);
    return Task.FromResult(this.SettleSucceeds);
  }

  public Task<Result<GatewayIntent?>> Inspect(string intentId) =>
    Task.FromResult(
      this.LookupFails
        ? new Result<GatewayIntent?>(new InvalidOperationException("gateway down"))
        : new Result<GatewayIntent?>(this.Intents.GetValueOrDefault(intentId))
    );

  public Task<Result<GatewayIntent?>> FindByOrder(string chargeOrderId) =>
    Task.FromResult(
      this.LookupFails
        ? new Result<GatewayIntent?>(new InvalidOperationException("gateway down"))
        : new Result<GatewayIntent?>(this.ByOrder.GetValueOrDefault(chargeOrderId))
    );
}

public sealed class FakeNotifications : ICardNotificationService
{
  public readonly List<CardDeclinedNotice> Sent = [];
  public bool Throws;

  public Task<Result<Unit>> NotifyCardDeclined(CardDeclinedNotice notice)
  {
    if (this.Throws)
      throw new InvalidOperationException("smtp down");
    this.Sent.Add(notice);
    return Task.FromResult(new Unit().ToResult());
  }

  public readonly List<CardRefundNotice> Terminated = [];
  public readonly List<CardRefundNotice> RefundSent = [];

  public Task<Result<Unit>> NotifyCardTerminated(CardRefundNotice n)
  {
    this.Terminated.Add(n);
    return Task.FromResult(new Unit().ToResult());
  }

  public Task<Result<Unit>> NotifyCardRefundSent(CardRefundNotice n)
  {
    this.RefundSent.Add(n);
    return Task.FromResult(new Unit().ToResult());
  }

}

public sealed class PassThroughTx : ITransactionManager
{
  public Task<Result<T>> Start<T>(Func<Task<Result<T>>> func) => func();
}

public sealed class BuyingHarness
{
  public readonly CardHarness Cards = new();
  public readonly FakeChargeRepo Charges;
  public readonly FakePayGateway Gateway = new();
  public readonly FakeNotifications Mail = new();
  public readonly BookingRepoProxy Bookings;
  public readonly CardBuyer Buyer;
  public readonly SavedCard Card;
  public readonly Booking Booking;

  public BuyingHarness(
    BookStatus status = BookStatus.Pending,
    decimal price = 26.0m,
    decimal? priorityFee = null,
    Func<CardSettings, CardSettings>? tweak = null,
    string? bookingNumber = null
  )
  {
    this.Charges = new FakeChargeRepo(this.Cards.Clock);
    this.Cards.Repo.Customers["user-1"] = "cus_user-1";
    this.Card = this.Cards.Repo.Seed("user-1", SavedCardStatus.Active, "cst_1");
    this.Booking = MakeBooking(status, price, priorityFee, bookingNumber);
    this.Bookings = BookingRepoProxy.Make(this.Booking, out var repo);
    this.Charges.Bookings = this.Bookings;
    var settings = tweak?.Invoke(this.Cards.Settings) ?? this.Cards.Settings;
    var service = new CardService(
      this.Cards.Repo,
      this.Cards.Gateway,
      this.Cards.Signer,
      settings,
      this.Cards.Clock,
      NullLogger<CardService>.Instance
    );
    this.Buyer = new CardBuyer(
      repo,
      new PassThroughTx(),
      this.Cards.Repo,
      this.Charges,
      this.Gateway,
      this.Mail,
      service,
      settings,
      this.Cards.Clock,
      NullLogger<CardBuyer>.Instance
    );
    this.Service = service;
  }

  public CardService Service { get; }

  public static Booking MakeBooking(BookStatus status, decimal price, decimal? priorityFee, string? bookingNumber = null) =>
    new()
    {
      Principal = new BookingPrincipal
      {
        Id = Guid.NewGuid(),
        UserId = "user-1",
        CreatedAt = DateTime.UtcNow,
        PaymentMethod = PaymentMethod.Card,
        Priority = priorityFee != null,
        PriorityFee = priorityFee,
        Record = new BookingRecord
        {
          Date = new DateOnly(2027, 1, 3),
          Time = new TimeOnly(8, 0),
          Direction = TrainDirection.WToJ,
          Passenger = new PassengerRecord
          {
            FullName = "Test Passenger",
            Gender = PassengerGender.M,
            PassportExpiry = new DateOnly(2030, 1, 1),
            PassportNumber = "P1234567",
          },
        },
        Status = new BookingStatus { Status = status, CompletedAt = null },
        Complete = new BookingComplete { Ticket = null, TicketNumber = null, BookingNumber = bookingNumber },
      },
      User = new UserPrincipal { Id = "user-1", Record = new UserRecord { Username = "tester", Email = "t@example.com" } },
      Transaction = new TransactionPrincipal
      {
        Id = Guid.NewGuid(),
        CreatedAt = DateTime.UtcNow,
        Record = new TransactionRecord
        {
          Name = "CardBookingRequest",
          Description = "card",
          Type = TransactionType.CardBookingRequest,
          Amount = price,
          From = "Usable",
          To = "BookingReserve",
        },
      },
      Wallet = new WalletPrincipal
      {
        Id = Guid.NewGuid(),
        UserId = "user-1",
        Record = new WalletRecord { Usable = 0, WithdrawReserve = 0, BookingReserve = 0 },
      },
    };
}
