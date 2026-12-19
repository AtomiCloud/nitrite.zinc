using CSharp_Result;
using Domain;
using Domain.Booking;
using Domain.User;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using UnitTest.Cards;

namespace UnitTest.Bookings;

// ZINC-R9-05: cleanup intent is durable BEFORE the PDF is published
public class TicketIntentBeforeUploadTests
{
  private sealed class OrderedStorage(List<string> log, bool crashAfterIntent = false) : IBookingStorage
  {
    public Task<Result<string>> Save(Stream stream) => throw new InvalidOperationException("must use the intent overload");

    public async Task<Result<string>> Save(Stream stream, Func<string, Task<Result<Unit>>> beforeUpload)
    {
      const string key = "bookings/new.pdf";
      var intent = await beforeUpload(key);
      if (!intent.IsSuccess())
        return intent.FailureOrDefault()!;
      if (crashAfterIntent)
        throw new InvalidOperationException("crashed mid-upload");
      log.Add("upload:" + key);
      return key;
    }

    public Task<Result<string>> Get(string key) => throw new NotImplementedException();

    public Task<Result<bool>> Exists(string key) => throw new NotImplementedException();

    public Task<Result<Unit>> Remove(string key)
    {
      log.Add("remove:" + key);
      return Task.FromResult((Result<Unit>)new Unit());
    }
  }

  private sealed class Jobs(List<string> log, bool failIntent = false) : ITicketDeletionJobs
  {
    public Task<Result<Unit>> Enqueue(string[] keys) => throw new NotImplementedException();

    public Task<Result<Unit>> EnqueueOrphanCandidate(string key, TimeSpan grace)
    {
      log.Add("intent:" + key);
      Result<Unit> r = failIntent ? new InvalidOperationException("db down") : new Unit();
      return Task.FromResult(r);
    }

    public Task<int> Drain(int limit, CancellationToken ct = default) => Task.FromResult(0);
  }

  private sealed class PassThrough : ITransactionManager
  {
    public Task<Result<T>> Start<T>(Func<Task<Result<T>>> func) => func();
  }

  private static BookingService Service(IBookingStorage storage, ITicketDeletionJobs jobs)
  {
    var repo = Stub<IBookingRepository>.Make(out var stub);
    stub.Handlers["Get"] = _ => Task.FromResult((Result<Booking?>)(Booking?)null);
    stub.Handlers["GetForTransition"] = stub.Handlers["Get"];
    return new BookingService(
      repo, storage, null!, null!, new PassThrough(), null!, null!, null!, null!, null!, null!, null!, null!,
      NullLogger<BookingService>.Instance, null, null, jobs);
  }

  [Fact]
  public async Task The_cleanup_intent_is_recorded_before_the_object_is_uploaded()
  {
    // Arrange
    var log = new List<string>();
    var service = Service(new OrderedStorage(log), new Jobs(log));

    // Act
    await service.AttachTicket(Guid.NewGuid(), null, null, new MemoryStream([1]));

    // Assert
    log.Take(2).Should().Equal("intent:bookings/new.pdf", "upload:bookings/new.pdf");
  }

  [Fact]
  public async Task When_the_intent_cannot_be_recorded_nothing_is_uploaded()
  {
    // Arrange
    var log = new List<string>();
    var service = Service(new OrderedStorage(log), new Jobs(log, failIntent: true));

    // Act
    var result = await service.AttachTicket(Guid.NewGuid(), null, null, new MemoryStream([1]));

    // Assert
    result.IsSuccess().Should().BeFalse();
    log.Should().Equal("intent:bookings/new.pdf");
    log.Should().NotContain(x => x.StartsWith("upload:"), "no object may exist without a durable record");
  }

  [Fact]
  public async Task A_crash_during_the_upload_leaves_a_durable_job_for_the_key()
  {
    // Arrange
    var log = new List<string>();
    var service = Service(new OrderedStorage(log, crashAfterIntent: true), new Jobs(log));

    // Act
    var act = () => service.AttachTicket(Guid.NewGuid(), null, null, new MemoryStream([1]));

    // Assert
    await act.Should().ThrowAsync<InvalidOperationException>();
    log.Should().ContainSingle().Which.Should().Be("intent:bookings/new.pdf");
  }
}
