using CSharp_Result;
using Domain.Booking;
using Domain.Card;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace UnitTest.Cards;

// BookingService.Buying: a card booking authorises through the card buyer; a
// wallet booking is byte-for-byte the old path (the buyer is never touched)
public class BuyingDelegationTests
{
  private sealed class SpyBuyer : ICardBuyer
  {
    public readonly List<Guid> Bought = [];

    public Task<Result<BookingPrincipal?>> Buy(Guid bookingId)
    {
      this.Bought.Add(bookingId);
      return Task.FromResult(new Result<BookingPrincipal?>((BookingPrincipal?)null));
    }
  }

  private static BookingService Service(IBookingRepository repo, ICardBuyer? buyer) =>
    new(
      repo, null!, null!, null!, new PassThroughTx(), null!, null!, null!, null!, null!, null!, null!, null!,
      NullLogger<BookingService>.Instance, null, buyer
    );

  [Fact]
  public async Task CardBookingGoesThroughTheCardBuyer()
  {
    var b = BuyingHarness.MakeBooking(BookStatus.Pending, 26m, null);
    BookingRepoProxy.Make(b, out var repo);
    var buyer = new SpyBuyer();

    await Service(repo, buyer).Buying(b.Principal.Id);

    buyer.Bought.Should().Equal(b.Principal.Id);
  }

  [Fact]
  public async Task WalletBookingNeverTouchesTheCardBuyer()
  {
    var b = BuyingHarness.MakeBooking(BookStatus.Pending, 26m, null);
    b = b with { Principal = b.Principal with { PaymentMethod = PaymentMethod.Wallet } };
    var proxy = BookingRepoProxy.Make(b, out var repo);
    var buyer = new SpyBuyer();

    var r = await Service(repo, buyer).Buying(b.Principal.Id);

    buyer.Bought.Should().BeEmpty();
    r.IsSuccess().Should().BeTrue();
    proxy.LastStatus.Should().Be(BookStatus.Buying, "the wallet path is unchanged");
  }

  [Fact]
  public async Task WithoutACardBuyerRegisteredTheWalletPathStillWorks()
  {
    var b = BuyingHarness.MakeBooking(BookStatus.Pending, 26m, null);
    b = b with { Principal = b.Principal with { PaymentMethod = PaymentMethod.Wallet } };
    var proxy = BookingRepoProxy.Make(b, out var repo);

    (await Service(repo, null).Buying(b.Principal.Id)).IsSuccess().Should().BeTrue();
    proxy.LastStatus.Should().Be(BookStatus.Buying);
  }

  [Fact]
  public async Task AFailedLookupIsAnErrorNeverASilentFallThroughToTheWalletPath()
  {
    var b = BuyingHarness.MakeBooking(BookStatus.Pending, 26m, null);
    var proxy = BookingRepoProxy.Make(b, out var repo);
    proxy.GetFails = true;
    var buyer = new SpyBuyer();

    var r = await Service(repo, buyer).Buying(b.Principal.Id);

    r.IsFailure().Should().BeTrue();
    buyer.Bought.Should().BeEmpty();
    proxy.UpdateCalls.Should().Be(0, "no wallet-path write may happen");
  }

  [Fact]
  public async Task ACardBookingWithoutACardBuyerIsRefusedNotBoughtThroughTheWalletPath()
  {
    var b = BuyingHarness.MakeBooking(BookStatus.Pending, 26m, null);
    var proxy = BookingRepoProxy.Make(b, out var repo);

    var r = await Service(repo, null).Buying(b.Principal.Id);

    r.FailureOrDefault().Should().BeOfType<Domain.Exceptions.InvalidBookingOperationException>();
    proxy.UpdateCalls.Should().Be(0);
  }

  [Fact]
  public async Task AnUnknownPaymentMethodIsRefused()
  {
    var b = BuyingHarness.MakeBooking(BookStatus.Pending, 26m, null);
    b = b with { Principal = b.Principal with { PaymentMethod = (PaymentMethod)7 } };
    var proxy = BookingRepoProxy.Make(b, out var repo);
    var buyer = new SpyBuyer();

    var r = await Service(repo, buyer).Buying(b.Principal.Id);

    r.IsFailure().Should().BeTrue();
    buyer.Bought.Should().BeEmpty();
    proxy.UpdateCalls.Should().Be(0);
  }
}
