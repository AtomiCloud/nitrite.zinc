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
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace UnitTest.Cards;

// a generic call-recording stub: only the named members may be called
public class Stub<T> : DispatchProxy
  where T : class
{
  public readonly Dictionary<string, Func<object?[], object?>> Handlers = [];
  public readonly List<(string Name, object?[] Args)> Calls = [];

  protected override object? Invoke(MethodInfo? m, object?[]? args)
  {
    this.Calls.Add((m!.Name, args ?? []));
    if (this.Handlers.TryGetValue(m.Name, out var h))
      return h(args ?? []);
    throw new NotImplementedException($"{typeof(T).Name}.{m.Name}");
  }

  public static T Make(out Stub<T> stub)
  {
    var p = DispatchProxy.Create<T, Stub<T>>();
    stub = (Stub<T>)(object)p;
    return p;
  }
}

// CARD-V1 section 2.4: a card booking creates the booking row and a ledger
// row, and moves NO wallet money
public class CardBookingCreateTests
{
  private static readonly WalletPrincipal Wallet = new()
  {
    Id = Guid.NewGuid(),
    UserId = "user-1",
    Record = new WalletRecord { Usable = 0m, WithdrawReserve = 0m, BookingReserve = 0m },
  };

  private static BookingRecord Record() =>
    new()
    {
      Date = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(10)),
      Time = new TimeOnly(8, 0),
      Direction = TrainDirection.WToJ,
      Passenger = new PassengerRecord
      {
        FullName = "Test Passenger",
        Gender = PassengerGender.M,
        PassportExpiry = new DateOnly(2035, 1, 1),
        PassportNumber = "P1234567",
      },
    };

  private sealed class Passthrough : ITransactionManager
  {
    public Task<Result<T>> Start<T>(Func<Task<Result<T>>> func) => func();
  }

  private sealed record Rig(
    BookingService Service,
    Stub<IWalletRepository> Wallet,
    Stub<ITransactionRepository> Txn,
    Stub<IBookingRepository> Bookings,
    List<TransactionRecord> Ledger,
    List<PaymentMethod> Methods
  );

  private static Rig Make()
  {
    var wallet = Stub<IWalletRepository>.Make(out var ws);
    var txn = Stub<ITransactionRepository>.Make(out var ts);
    var bookings = Stub<IBookingRepository>.Make(out var bs);
    var cdc = Stub<IBookingCdcRepository>.Make(out var cs);
    var ledger = new List<TransactionRecord>();
    var methods = new List<PaymentMethod>();

    ws.Handlers["GetByUserId"] = _ =>
      Task.FromResult(
        new Result<Wallet?>(
          new Wallet
          {
            Principal = Wallet,
            User = new UserPrincipal { Id = "user-1", Record = new UserRecord { Username = "t" } },
          }
        )
      );
    ws.Handlers["BookStart"] = _ => Task.FromResult(new Result<WalletPrincipal?>(Wallet));
    ts.Handlers["Create"] = a =>
    {
      ledger.Add((TransactionRecord)a[1]!);
      return Task.FromResult(
        new Result<TransactionPrincipal>(
          new TransactionPrincipal
          {
            Id = Guid.NewGuid(),
            CreatedAt = DateTime.UtcNow,
            Record = (TransactionRecord)a[1]!,
          }
        )
      );
    };
    bs.Handlers["LockSlots"] = _ => Task.FromResult(new Result<Unit>(new Unit()));
    bs.Handlers["AlreadyBookedCommitted"] = _ => Task.FromResult(new Result<bool>(false));
    bs.Handlers["Create"] = a =>
    {
      methods.Add((PaymentMethod)a[4]!);
      return Task.FromResult(
        new Result<BookingPrincipal>(
          new BookingPrincipal
          {
            Id = Guid.NewGuid(),
            UserId = "user-1",
            CreatedAt = DateTime.UtcNow,
            Record = (BookingRecord)a[2]!,
            Status = new BookingStatus { Status = BookStatus.Pending, CompletedAt = null },
            Complete = new BookingComplete { Ticket = null, BookingNumber = null, TicketNumber = null },
            PaymentMethod = (PaymentMethod)a[4]!,
          }
        )
      );
    };
    cs.Handlers["Add"] = _ => Task.FromResult(new Result<Unit>(new Unit()));

    var service = new BookingService(
      bookings,
      null!,
      wallet,
      txn,
      new Passthrough(),
      new TransactionGenerator(),
      null!,
      null!,
      cdc,
      null!,
      null!,
      null!,
      null!,
      NullLogger<BookingService>.Instance
    );
    return new Rig(service, ws, ts, bs, ledger, methods);
  }

  [Fact]
  public async Task CardBookingCreatesTheRowAndAZeroWalletLedgerRow()
  {
    // Arrange
    var r = Make();

    // Act
    var res = await r.Service.Create("user-1", 26.4m, Record(), null, PaymentMethod.Card);

    // Assert
    res.IsSuccess().Should().BeTrue();
    res.SuccessOrDefault()!.PaymentMethod.Should().Be(PaymentMethod.Card);
    r.Wallet.Calls.Select(c => c.Name).Should().NotContain("BookStart", "a card booking reserves no wallet money");
    r.Ledger.Should().ContainSingle();
    r.Ledger[0].Type.Should().Be(TransactionType.CardBookingRequest);
    r.Ledger[0].Amount.Should().Be(26.4m, "D5: exactly the booking price, no card fee");
    r.Methods.Should().Equal(PaymentMethod.Card);
  }

  [Fact]
  public async Task WalletBookingStillReservesTheWalletMoney()
  {
    // Arrange
    var r = Make();

    // Act
    var res = await r.Service.Create("user-1", 26.4m, Record());

    // Assert
    res.IsSuccess().Should().BeTrue();
    r.Wallet.Calls.Select(c => c.Name).Should().Contain("BookStart");
    r.Ledger.Should().ContainSingle().Which.Type.Should().Be(TransactionType.BookingRequest);
    r.Methods.Should().Equal(PaymentMethod.Wallet);
  }

  [Fact]
  public async Task CardBookingStillHonoursTheCutoff()
  {
    // Arrange
    var r = Make();
    var past = Record() with { Date = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1)) };
    // Act
    var res = await r.Service.Create("user-1", 10m, past, null, PaymentMethod.Card);
    // Assert
    res.IsFailure().Should().BeTrue();
    r.Ledger.Should().BeEmpty();
    r.Bookings.Calls.Should().BeEmpty();
  }

  [Fact]
  public void TheCardLedgerRowSaysNothingWasChargedYet()
  {
    // Act
    var rec = new TransactionGenerator().CreateCardBooking(10m, Record());
    // Assert
    rec.Type.Should().Be(TransactionType.CardBookingRequest);
    rec.Description.Should().Contain("charged only when we secure the seat");
    ((int)TransactionType.CardBookingRequest).Should().Be(16);
  }

  [Fact]
  public void TheCardLedgerRowNeverContainsThePassengerName()
  {
    // Act
    var rec = new TransactionGenerator().CreateCardBooking(10m, Record());
    // Assert
    (rec.Name + " " + rec.Description).Should().NotContain("Test Passenger", "the ledger outlives an erasure");
  }

  public static TheoryData<int, int, int, int, bool> CardExpiresBeforeTheTripOnlyInALaterMonthData =>
    new()
    {
      { 2027, 12, 2027, 12, false }, // good through the last day of the expiry month
      { 2027, 12, 2028, 1, true },
      { 2027, 12, 2027, 11, false },
      { 2027, 6, 2027, 7, true },
      { 2027, 6, 2028, 6, true },
      { 2027, 6, 2026, 12, false },
    };

  [Theory]
  [MemberData(nameof(CardExpiresBeforeTheTripOnlyInALaterMonthData))]
  public void CardExpiresBeforeTheTripOnlyInALaterMonth(int cardY, int cardM, int tripY, int tripM, bool expired)
  {
    // Arrange
    var card = new SavedCard
    {
      Id = Guid.NewGuid(),
      UserId = "u",
      Status = SavedCardStatus.Active,
      ExpYear = cardY,
      ExpMonth = cardM,
      CreatedAt = DateTime.UtcNow,
      UpdatedAt = DateTime.UtcNow,
    };
    // Act & Assert
    Domain.Card.CardExpiry.ExpiresBefore(card, new DateOnly(tripY, tripM, 15)).Should().Be(expired);
  }

  [Fact]
  public void ACardWithoutAnExpiryIsNeverRejectedOnExpiry()
  {
    // Arrange
    var card = new SavedCard
    {
      Id = Guid.NewGuid(),
      UserId = "u",
      Status = SavedCardStatus.Active,
      CreatedAt = DateTime.UtcNow,
      UpdatedAt = DateTime.UtcNow,
    };
    // Act & Assert
    Domain.Card.CardExpiry.ExpiresBefore(card, new DateOnly(2090, 1, 1)).Should().BeFalse();
  }
}
