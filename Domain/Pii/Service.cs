using System.Security.Cryptography;
using System.Text;
using CSharp_Result;
using Domain.Booking;
using Domain.Exceptions;
using Domain.Passenger;
using Domain.PayNow;
using Domain.User;

namespace Domain.Pii;

public class PiiRevealService(
  IPiiSubjectLookup lookup,
  IUserService users,
  IPassengerService passengers,
  IBookingService bookings,
  IPiiAuditRepository audit,
  TimeProvider clock,
  Domain.PayNow.IPayNowProfileRepository? payNowProfiles = null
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
    // a failed actor lookup must not skip the audit row: the name is only a label
    var actorName = await lookup.UsernameOf(request.ActorUserId);

    var draft = new PiiRevealAuditRecord
    {
      ActorUserId = request.ActorUserId,
      ActorUsername = actorName.SuccessOrDefault() ?? string.Empty,
      // the repository pins the live subject and decides how the id is stored
      SubjectUserId = request.SubjectUserId,
      Reason = request.Reason,
      Outcome = PiiRevealOutcome.Mismatch,
      RequesterIp = request.RequesterIp,
    };

    var attempt = await audit.RecordAttempt(
      draft,
      PiiRevealPolicy.AttemptLimit,
      PiiRevealPolicy.AttemptWindow,
      live => Matches(request.Username, live),
      () => this.Load(request.SubjectUserId)
    );
    if (attempt.IsFailure())
    {
      // the read or the audit transaction failed: leave a row saying so (best
      // effort; if the audit store itself is down this fails too and is logged by the
      // repository), and reveal nothing
      await audit.Add(draft with { SubjectUserId = PiiSubject.Reference(request.SubjectUserId), Outcome = PiiRevealOutcome.Failed });
      return attempt.FailureOrDefault()!;
    }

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
    // the SAME locked, counted path as a real attempt (it can only ever be a mismatch),
    // so malformed requests are bounded by the same limit and leave the same kind of row
    var attempt = await audit.RecordAttempt(
      new PiiRevealAuditRecord
      {
        ActorUserId = actorUserId,
        ActorUsername = actorName.SuccessOrDefault() ?? string.Empty,
        SubjectUserId = subjectUserId,
        Reason = PiiScopes.InvalidRequest,
        Outcome = PiiRevealOutcome.Mismatch,
        RequesterIp = requesterIp,
      },
      PiiRevealPolicy.AttemptLimit,
      PiiRevealPolicy.AttemptWindow,
      _ => false,
      () => Task.FromResult((Result<PiiReveal>)new PiiRevealMismatchException())
    );
    if (attempt.IsFailure())
      return attempt.FailureOrDefault()!;
    var done = attempt.SuccessOrDefault()!;
    return done.Audit.Record.Outcome == PiiRevealOutcome.RateLimited
      ? new PiiRevealRateLimitedException(
        (int)Math.Ceiling((done.RetryAfter ?? PiiRevealPolicy.AttemptWindow).TotalSeconds),
        PiiRevealPolicy.AttemptLimit,
        (int)PiiRevealPolicy.AttemptWindow.TotalMinutes
      )
      : new Unit().ToResult();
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

    // read in the same audit transaction as everything else the reveal returns
    PayNowProfile? payNow = null;
    if (payNowProfiles != null)
    {
      var profile = await payNowProfiles.Get(subjectUserId);
      if (profile.IsFailure())
        return profile.FailureOrDefault()!;
      payNow = profile.SuccessOrDefault();
    }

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
      PayNow = payNow,
    };
  }
}
