using System.Reflection;
using App.Modules.Bookings.API.V1;
using App.Modules.Pii.Data;
using CSharp_Result;
using Domain.Booking;
using Domain.Passenger;
using Domain.Pii;
using Domain.User;

namespace UnitTest.Pii;

// Builders + a tiny interface stub shared by the PII tests.
internal static class PiiKit
{
  public const string Victim = "victim-1";
  public const string Staff = "staff-1";
  public const string Other = "other-1";

  public const string VictimName = "LIM MEI LING";
  public const string VictimPassport = "E7612341B";
  public const string VictimEmail = "mei.ling@example.com";
  public const string VictimUsername = "meiling";

  public static UserPrincipal UserOf(string id, string? username = null, string? email = null) =>
    new()
    {
      Id = id,
      Record = new UserRecord
      {
        Username = username ?? (id == Victim ? VictimUsername : id),
        Email = email ?? (id == Victim ? VictimEmail : $"{id}@example.com"),
      },
    };

  public static PassengerRecord PassengerOf(
    string name = VictimName,
    string passport = VictimPassport
  ) =>
    new()
    {
      FullName = name,
      Gender = PassengerGender.F,
      PassportExpiry = new DateOnly(2031, 5, 4),
      PassportNumber = passport,
    };

  public static BookingPrincipal BookingPrincipalOf(string userId = Victim, string? ticket = "tickets/a.pdf") =>
    new()
    {
      Id = Guid.NewGuid(),
      UserId = userId,
      CreatedAt = DateTime.UtcNow,
      Record = new BookingRecord
      {
        Date = new DateOnly(2026, 12, 20),
        Time = new TimeOnly(8, 30),
        Direction = Domain.Timings.TrainDirection.WToJ,
        Passenger = PassengerOf(),
      },
      Status = new BookingStatus { Status = BookStatus.Completed, CompletedAt = DateTimeOffset.UtcNow },
      Complete = new BookingComplete
      {
        Ticket = ticket,
        BookingNumber = ticket == null ? null : "B-1",
        TicketNumber = ticket == null ? null : "T-1",
      },
    };

  public static Domain.Booking.Booking BookingOf(string userId = Victim) =>
    new()
    {
      Principal = BookingPrincipalOf(userId),
      User = UserOf(userId),
      Transaction = null!,
      Wallet = null!,
    };

  public static PassengerPrincipal PassengerPrincipalOf(string userId = Victim) =>
    new() { Id = Guid.NewGuid(), UserId = userId, Record = PassengerOf() };
}

// Implements ANY interface: calls are routed to handlers registered by method
// name; an unhandled call throws, so a test never silently talks to nothing.
public class StubProxy : DispatchProxy
{
  private readonly Dictionary<string, Func<object?[], object?>> handlers = new();

  public List<string> Calls { get; } = [];

  public static T Of<T>(Action<StubProxy> setup)
    where T : class
  {
    var proxy = Create<T, StubProxy>();
    setup((StubProxy)(object)proxy);
    return proxy;
  }

  public StubProxy On(string method, Func<object?[], object?> handler)
  {
    this.handlers[method] = handler;
    return this;
  }

  protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
  {
    var name = targetMethod!.Name;
    this.Calls.Add(name);
    if (!this.handlers.TryGetValue(name, out var handler))
      throw new NotImplementedException($"{targetMethod.DeclaringType!.Name}.{name} was not expected");
    return handler(args ?? []);
  }
}

internal static class Done
{
  public static Task<Result<T>> Of<T>(T value) => Task.FromResult((Result<T>)value);
}

// in-memory audit repo: the same contract as the SQL one (count, then decide)
internal class FakePiiAuditRepository(TimeProvider clock) : IPiiAuditRepository
{
  public List<PiiRevealAudit> Rows { get; } = [];

  public bool FailWrites { get; set; }

  // the live subject lookup the SQL repository does under a row lock
  public IPiiSubjectLookup? Lookup { get; set; }

  public async Task<Result<PiiRevealAttempt>> RecordAttempt(
    PiiRevealAuditRecord draft,
    int limit,
    TimeSpan window,
    Func<string?, bool> isMatch,
    Func<Task<Result<PiiReveal>>> load
  )
  {
    var now = clock.GetUtcNow().UtcDateTime;
    var recent = this.Rows
      .Where(r => r.Record.ActorUserId == draft.ActorUserId && r.CreatedAt > now - window)
      .Where(r => r.Record.Kind == PiiAccessKind.UsernameReveal)
      .Where(r => r.Record.Outcome is PiiRevealOutcome.Success or PiiRevealOutcome.Mismatch)
      .ToArray();

    var live = this.Lookup == null ? null : (await this.Lookup.UsernameOf(draft.SubjectUserId)).SuccessOrDefault();
    PiiRevealOutcome outcome;
    TimeSpan? retry = null;
    PiiReveal? payload = null;
    if (recent.Length >= limit)
    {
      outcome = PiiRevealOutcome.RateLimited;
      retry = recent.Min(r => r.CreatedAt) + window - now;
    }
    else
    {
      if (isMatch(live))
      {
        var loaded = await load();
        if (loaded.IsFailure())
          return loaded.FailureOrDefault()!;
        payload = loaded.SuccessOrDefault();
        outcome = PiiRevealOutcome.Success;
      }
      else
        outcome = PiiRevealOutcome.Mismatch;
    }

    if (this.FailWrites)
      return new InvalidOperationException("audit table unavailable");

    var row = new PiiRevealAudit
    {
      Id = Guid.NewGuid(),
      CreatedAt = now,
      Record = draft with { Outcome = outcome, SubjectUserId = PiiSubject.Stored(draft.SubjectUserId, live != null) },
    };
    this.Rows.Add(row);
    return new PiiRevealAttempt
    {
      Audit = row,
      RetryAfter = retry,
      Reveal = payload,
    };
  }

  public async Task<Result<PiiScopedAttempt<T>>> RecordScoped<T>(
    PiiRevealAuditRecord draft,
    PiiLockTarget target,
    Guid targetId,
    Func<Task<Result<T?>>> read,
    Func<T, PiiScopeVerdict> judge
  )
    where T : class
  {
    var snapshot = await read();
    if (snapshot.IsFailure())
      return snapshot.FailureOrDefault()!;
    var value = snapshot.SuccessOrDefault();
    var verdict = value == null ? null : judge(value);
    var applies = verdict?.Applies == true;
    if (this.FailWrites)
      return new InvalidOperationException("audit table unavailable");
    var row = new PiiRevealAudit
    {
      Id = Guid.NewGuid(),
      CreatedAt = clock.GetUtcNow().UtcDateTime,
      Record = draft with
      {
        SubjectUserId = verdict == null ? PiiSubject.Reference(targetId.ToString()) : verdict.OwnerUserId,
        Outcome = applies ? PiiRevealOutcome.Success : PiiRevealOutcome.NotApplicable,
      },
    };
    this.Rows.Add(row);
    return new PiiScopedAttempt<T>
    {
      Snapshot = value,
      Applies = applies,
      Audit = row,
    };
  }

  public Task<Result<PiiRevealAudit>> Add(PiiRevealAuditRecord record)
  {
    if (this.FailWrites)
      return Task.FromResult((Result<PiiRevealAudit>)new InvalidOperationException("audit table unavailable"));
    var row = new PiiRevealAudit
    {
      Id = Guid.NewGuid(),
      CreatedAt = clock.GetUtcNow().UtcDateTime,
      Record = record,
    };
    this.Rows.Add(row);
    return Done.Of(row);
  }

  public Task<Result<PiiAuditPage>> Search(PiiAuditSearch s)
  {
    var q = this.Rows.AsEnumerable();
    if (s.SubjectUserId != null)
      q = q.Where(r => r.Record.SubjectUserId == s.SubjectUserId);
    if (s.ActorUserId != null)
      q = q.Where(r => r.Record.ActorUserId == s.ActorUserId);
    if (s.Kind != null)
      q = q.Where(r => r.Record.Kind == s.Kind);
    if (s.From != null)
      q = q.Where(r => r.CreatedAt >= s.From);
    if (s.To != null)
      q = q.Where(r => r.CreatedAt < s.To);
    var all = q.OrderByDescending(r => r.CreatedAt).ToArray();
    return Done.Of(
      new PiiAuditPage
      {
        Items = all.Skip((s.Page - 1) * s.PageSize).Take(s.PageSize).ToArray(),
        Total = all.Length,
      }
    );
  }
}

internal class ManualClock(DateTimeOffset start) : TimeProvider
{
  private DateTimeOffset now = start;

  public override DateTimeOffset GetUtcNow() => this.now;

  public void Advance(TimeSpan by) => this.now += by;
}
