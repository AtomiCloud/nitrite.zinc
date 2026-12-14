using App.Modules.Schedules.API.V1;
using CSharp_Result;
using Domain.Schedule;

namespace UnitTest.Schedules;

// ZINC-19: Update returns the Schedule aggregate like Get does; the public
// response (SchedulePrincipalRes) is produced by a dedicated mapper, so the
// API shape is unchanged.
public class ScheduleUpdateTests
{
  private static readonly DateOnly Day = new(2026, 7, 3);

  private static ScheduleRecord Record() =>
    new()
    {
      Confirmed = true,
      JToWExcluded = [new TimeOnly(8, 0)],
      WToJExcluded = [new TimeOnly(9, 30), new TimeOnly(18, 0)],
    };

  [Fact]
  public async Task Update_returns_the_aggregate_the_repository_saved()
  {
    var repo = new FakeScheduleRepository();
    var subject = new ScheduleService(repo);

    var actual = await subject.Update(Day, Record());

    actual.IsSuccess().Should().BeTrue();
    var schedule = actual.SuccessOrDefault();
    schedule.Should().BeOfType<Schedule>();
    schedule.Principal.Date.Should().Be(Day);
    schedule.Principal.Record.Confirmed.Should().BeTrue();
    repo.Updated.Should().ContainSingle().Which.Date.Should().Be(Day);
  }

  [Fact]
  public async Task Update_and_get_assemble_the_same_aggregate()
  {
    var repo = new FakeScheduleRepository();
    var subject = new ScheduleService(repo);

    var updated = (await subject.Update(Day, Record())).SuccessOrDefault();
    var fetched = (await subject.Get(Day)).SuccessOrDefault();

    fetched.Principal.Should().BeEquivalentTo(updated.Principal);
  }

  [Fact]
  public async Task The_response_mapper_keeps_the_existing_public_shape()
  {
    var subject = new ScheduleService(new FakeScheduleRepository());
    var schedule = (await subject.Update(Day, Record())).SuccessOrDefault();

    var actual = schedule.ToRes();

    actual.Should().BeEquivalentTo(schedule.Principal.ToRes());
    actual.Date.Should().Be("03-07-2026");
    actual.Confirmed.Should().BeTrue();
    actual.WToJExcluded.Should().Equal("09:30:00", "18:00:00");
  }

  [Fact]
  public async Task A_repository_failure_flows_through_unchanged()
  {
    var boom = new InvalidOperationException("db down");
    var subject = new ScheduleService(new FakeScheduleRepository { Failure = boom });

    var actual = await subject.Update(Day, Record());

    actual.IsFailure().Should().BeTrue();
    actual.FailureOrDefault().Should().BeSameAs(boom);
  }

  private sealed class FakeScheduleRepository : IScheduleRepository
  {
    private Schedule? _stored;

    public Exception? Failure { get; init; }

    public List<SchedulePrincipal> Updated { get; } = [];

    public Task<Result<DateOnly?>> Latest() => throw new NotSupportedException();

    public Task<Result<IEnumerable<SchedulePrincipal>>> Range(DateOnly start, DateOnly end) =>
      throw new NotSupportedException();

    public Task<Result<Schedule?>> Get(DateOnly date) =>
      Task.FromResult((Result<Schedule?>)_stored);

    public Task<Result<Schedule>> Update(DateOnly date, ScheduleRecord record)
    {
      if (Failure is not null)
        return Task.FromResult((Result<Schedule>)Failure);
      var principal = new SchedulePrincipal { Date = date, Record = record };
      Updated.Add(principal);
      _stored = new Schedule { Principal = principal };
      return Task.FromResult((Result<Schedule>)_stored);
    }

    public Task<Result<Unit>> BulkUpdate(IEnumerable<SchedulePrincipal> record) =>
      throw new NotSupportedException();

    public Task<Result<Unit?>> Delete(DateOnly date) => throw new NotSupportedException();
  }
}
