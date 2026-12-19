using System.Collections.Concurrent;
using System.Data;
using App.Modules.Bookings;
using App.Modules.Bookings.Data;
using App.Modules.Cards.Data;
using App.StartUp.Database;
using CSharp_Result;
using Domain;
using Domain.Booking;
using Domain.Card;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using UnitTest.Cards;
using L = UnitTest.Bookings.MultiSlotLifecyclePostgresTests;

namespace UnitTest.Bookings;

[Collection("MultiSlotSafety")]
public class BookingCdcOutboxPostgresTests
{
  private static readonly string? Conn = Environment.GetEnvironmentVariable("ZINC_TEST_PG");

  private sealed class SlowRedis : IBookingCdcRepository
  {
    public int Calls;
    public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly ConcurrentQueue<string> Delivered = new();
    public Task<Result<Unit>> Add(string action)
    {
      if (Interlocked.Increment(ref this.Calls) == 1)
      {
        this.Started.TrySetResult();
        Thread.Sleep(TimeSpan.FromSeconds(10));
      }
      this.Delivered.Enqueue(action);
      return Task.FromResult(new Unit().ToResult());
    }
  }

  private static ServiceProvider Provider(SlowRedis redis)
  {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<TimeProvider>(TimeProvider.System);
    services.AddSingleton<IBookingCdcRepository>(redis);
    services.AddScoped(_ => L.NewDb());
    services.AddScoped<IBookingRepository>(s => L.Repo(s.GetRequiredService<MainDbContext>()));
    services.AddScoped<ICardRepository, CardRepository>();
    services.AddScoped<ICardChargeRepository, CardChargeRepository>();
    services.AddScoped<ICardBuyer>(s => new CardBuyer(
      s.GetRequiredService<IBookingRepository>(), L.Tx(), s.GetRequiredService<ICardRepository>(),
      s.GetRequiredService<ICardChargeRepository>(), new FakePayGateway(), null!, null!, new CardSettings(),
      TimeProvider.System, NullLogger<CardBuyer>.Instance));
    services.AddScoped(s => new BookingService(s.GetRequiredService<IBookingRepository>(), null!, null!, null!,
      L.Tx(), null!, null!, null!, s.GetRequiredService<IBookingCdcRepository>(), null!, null!, null!, null!,
      NullLogger<BookingService>.Instance, cardBuyer: s.GetRequiredService<ICardBuyer>()));
    services.AddScoped<BookingCdcOutboxPublisher>();
    return services.BuildServiceProvider();
  }

  [Fact]
  public async Task TenSecondsOfSynchronousRedisNeverDelayBuyingAndTheCommittedEventIsDeliveredLater()
  {
    if (Conn == null) return;
    await using var setup = L.NewDb();
    await L.GuardOn(setup);
    var first = await L.Seed(setup);
    var second = await L.Seed(setup);
    var party = new BookingPartyData { Id = Guid.NewGuid(), UserId = first.UserId, CreatedAt = DateTime.UtcNow };
    setup.BookingParties.Add(party);
    first.PartyId = party.Id;
    await setup.SaveChangesAsync();
    var redis = new SlowRedis();
    await using var provider = Provider(redis);
    async Task<BookingPrincipal> Buy(Guid id)
    {
      await using var scope = provider.CreateAsyncScope();
      var result = await scope.ServiceProvider.GetRequiredService<BookingService>().Buying(id, L.Early);
      result.IsSuccess().Should().BeTrue(result.FailureOrDefault()?.ToString());
      return result.Get()!;
    }
    var adopted = await Task.Run(() => Buy(first.Id)).WaitAsync(TimeSpan.FromSeconds(5));
    redis.Calls.Should().Be(0, "no Redis I/O is on the committed buying response path");
    var queued = await setup.BookingCdcOutbox.AsNoTracking().SingleAsync(x => x.BookingId == first.Id);
    queued.Action.Should().Be("pin");
    await using var publishingScope = provider.CreateAsyncScope();
    var publisher = publishingScope.ServiceProvider.GetRequiredService<BookingCdcOutboxPublisher>();
    var publishing = Task.Run(() => publisher.PublishOne(eventId: queued.Id));
    try
    {
      await redis.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
      // The publisher is inside a synchronous 10 s Redis call and holds only
      // its outbox row. A second replica skips it, and another buy still commits.
      await using var otherScope = provider.CreateAsyncScope();
      (await otherScope.ServiceProvider.GetRequiredService<BookingCdcOutboxPublisher>()
        .PublishOne(eventId: queued.Id)).Should().BeFalse();
      var another = await Task.Run(() => Buy(second.Id)).WaitAsync(TimeSpan.FromSeconds(5));
      another.Status.Status.Should().Be(BookStatus.Buying);
      publishing.IsCompleted.Should().BeFalse("buying finishes before the slow Redis publication");
      (await setup.BookingCdcOutbox.AsNoTracking().AnyAsync(x => x.Id == queued.Id)).Should().BeTrue();
      (await setup.CardCharges.AsNoTracking().SingleAsync(x => x.Id == adopted.BuyAttemptId)).State
        .Should().Be((byte)CardChargeState.Authorized);
      (await setup.BookingParties.AsNoTracking().SingleAsync(x => x.Id == party.Id)).PinnedTime.Should().Be(L.Early);
      (await publishing.WaitAsync(TimeSpan.FromSeconds(20))).Should().BeTrue();
      redis.Delivered.Should().Equal("pin");
      (await setup.BookingCdcOutbox.AsNoTracking().AnyAsync(x => x.Id == queued.Id)).Should().BeFalse();
    }
    finally
    {
      await publishing;
    }
  }

  [Fact]
  public async Task ABookingAndItsPinEventBothRollBackAndNoWorkerCanSeeTheUncommittedEvent()
  {
    if (Conn == null) return;
    await using var db = L.NewDb();
    await L.GuardOn(db);
    var booking = await L.Seed(db);
    var party = new BookingPartyData { Id = Guid.NewGuid(), UserId = booking.UserId, CreatedAt = DateTime.UtcNow };
    db.BookingParties.Add(party);
    booking.PartyId = party.Id;
    await db.SaveChangesAsync();
    await using (var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted))
    {
      var row = await BookingMultiSlotSafety.Lock(db, booking.Id);
      await BookingMultiSlotSafety.StartBuying(db, row!, L.Late, Guid.NewGuid());
      row!.Status = (byte)BookStatus.Buying;
      await db.SaveChangesAsync();
      await using var outside = L.NewDb();
      (await outside.BookingCdcOutbox.AnyAsync(x => x.BookingId == booking.Id)).Should().BeFalse();
      await tx.RollbackAsync();
    }
    await using var check = L.NewDb();
    (await check.Bookings.AsNoTracking().SingleAsync(x => x.Id == booking.Id)).Status.Should().Be((byte)BookStatus.Pending);
    (await check.BookingParties.AsNoTracking().SingleAsync(x => x.Id == party.Id)).PinnedTime.Should().BeNull();
    (await check.BookingCdcOutbox.AnyAsync(x => x.BookingId == booking.Id)).Should().BeFalse();
  }
}
