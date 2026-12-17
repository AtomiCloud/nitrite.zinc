using System.Security.Cryptography;
using System.Text;
using CSharp_Result;
using Domain.Booking;
using Domain.Exceptions;
using Domain.Passenger;
using Domain.User;

namespace Domain.Pii;

public class PiiRevealService(
  IPiiSubjectLookup lookup,
  IUserService users,
  IPassengerService passengers,
  IBookingService bookings,
  IPiiAuditRepository audit,
  TimeProvider clock
) : IPiiRevealService
{
  // hashed in place of the stored username when the user does not exist, so a
  // miss does exactly the work of a mismatch
  private const string SentinelText = "pii-reveal-no-such-user";

  public Task<Result<PiiAuditPage>> SearchAudit(PiiAuditSearch search) => audit.Search(search);

  public async Task<Result<PiiReveal>> Reveal(PiiRevealRequest request)
  {
    // the SAME gates apply to everyone, including a staff member naming their
    // own id: exact username, rate limit, audit row. No special path.
    var actorName = await lookup.UsernameOf(request.ActorUserId);
    if (actorName.IsFailure())
      return actorName.FailureOrDefault()!;

    var subjectName = await lookup.UsernameOf(request.SubjectUserId);
    if (subjectName.IsFailure())
      return subjectName.FailureOrDefault()!;
    var actual = subjectName.SuccessOrDefault();

    var draft = new PiiRevealAuditRecord
    {
      ActorUserId = request.ActorUserId,
      ActorUsername = actorName.SuccessOrDefault() ?? string.Empty,
      SubjectUserId = PiiSubject.Stored(request.SubjectUserId, actual != null),
      Reason = request.Reason,
      Note = Cap(request.Note, 200),
      Outcome = PiiRevealOutcome.Mismatch,
      RequesterIp = request.RequesterIp,
    };

    var attempt = await audit.RecordAttempt(
      draft,
      PiiRevealPolicy.AttemptLimit,
      PiiRevealPolicy.AttemptWindow,
      () => Task.FromResult(Matches(request.Username, actual)),
      () => this.Load(request.SubjectUserId)
    );
    if (attempt.IsFailure())
      return attempt.FailureOrDefault()!;

    var done = attempt.SuccessOrDefault()!;
    return done.Audit.Record.Outcome switch
    {
      PiiRevealOutcome.Success when done.Reveal != null => done.Reveal,
      PiiRevealOutcome.RateLimited => (Result<PiiReveal>)new PiiRevealRateLimitedException(
        (int)Math.Ceiling((done.RetryAfter ?? PiiRevealPolicy.AttemptWindow).TotalSeconds),
        PiiRevealPolicy.AttemptLimit,
        (int)PiiRevealPolicy.AttemptWindow.TotalMinutes
      ),
      _ => (Result<PiiReveal>)new PiiRevealMismatchException(),
    };
  }

  // A request that failed validation still leaves a row (and counts toward the
  // limit), so probing with malformed bodies is visible and bounded.
  public async Task<Result<Unit>> RecordRejected(string actorUserId, string subjectUserId, string? requesterIp)
  {
    var actorName = await lookup.UsernameOf(actorUserId);
    if (actorName.IsFailure())
      return actorName.FailureOrDefault()!;
    var subjectName = await lookup.UsernameOf(subjectUserId);
    if (subjectName.IsFailure())
      return subjectName.FailureOrDefault()!;
    var row = await audit.Add(
      new PiiRevealAuditRecord
      {
        ActorUserId = actorUserId,
        ActorUsername = actorName.SuccessOrDefault() ?? string.Empty,
        SubjectUserId = PiiSubject.Stored(subjectUserId, subjectName.SuccessOrDefault() != null),
        Reason = PiiScopes.InvalidRequest,
        Outcome = PiiRevealOutcome.Mismatch,
        RequesterIp = requesterIp,
      }
    );
    return row.IsFailure() ? row.FailureOrDefault()! : new Unit().ToResult();
  }

  // Exact: ordinal, case-sensitive, NOTHING trimmed (the customer's username is
  // compared as typed). Both sides are hashed to a fixed size and compared in
  // constant time; an unknown user compares against a sentinel, so a miss does
  // the same work as a wrong name and looks identical from outside.
  public static bool Matches(string typed, string? actual)
  {
    var a = SHA256.HashData(Encoding.UTF8.GetBytes(typed));
    var b = SHA256.HashData(Encoding.UTF8.GetBytes(actual ?? SentinelText));
    var equal = CryptographicOperations.FixedTimeEquals(a, b);
    return equal & actual != null;
  }

  private static string? Cap(string? s, int max)
  {
    var t = s?.Trim();
    if (string.IsNullOrEmpty(t))
      return null;
    return t.Length > max ? t[..max] : t;
  }

  private async Task<Result<PiiReveal>> Load(string subjectUserId)
  {
    var user = await users.GetById(subjectUserId);
    if (user.IsFailure())
      return user.FailureOrDefault()!;
    var subject = user.SuccessOrDefault();
    if (subject == null)
      return new PiiRevealMismatchException();

    var pax = await passengers.Search(
      new PassengerSearch { UserId = subjectUserId, Limit = PiiRevealPolicy.MaxPassengers, Skip = 0 }
    );
    if (pax.IsFailure())
      return pax.FailureOrDefault()!;

    // one extra row tells us whether the newest-N cut dropped anything
    var found = await bookings.Search(
      new BookingSearch
      {
        UserId = subjectUserId,
        Sort = BookingSort.BuyTime,
        Limit = PiiRevealPolicy.MaxBookings + 1,
        Skip = 0,
      }
    );
    if (found.IsFailure())
      return found.FailureOrDefault()!;
    var all = found.SuccessOrDefault()!.ToArray();

    var now = clock.GetUtcNow().UtcDateTime;
    return new PiiReveal
    {
      SubjectUserId = subjectUserId,
      RevealedAt = now,
      ExpiresAt = now + PiiRevealPolicy.RevealTtl,
      Email = subject.Principal.Record.Email,
      Passengers = pax.SuccessOrDefault()!.ToArray(),
      Bookings = all
        .Take(PiiRevealPolicy.MaxBookings)
        .Select(b => new PiiRevealBooking
        {
          BookingId = b.Id,
          Passenger = b.Record.Passenger,
          TicketKey = b.Complete.Ticket,
        })
        .ToArray(),
      BookingsTruncated = all.Length > PiiRevealPolicy.MaxBookings,
    };
  }
}
