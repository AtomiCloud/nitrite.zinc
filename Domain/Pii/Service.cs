using System.Security.Cryptography;
using System.Text;
using CSharp_Result;
using Domain.Booking;
using Domain.Exceptions;
using Domain.Passenger;
using Domain.User;

namespace Domain.Pii;

public class PiiRevealService(
  IUserService users,
  IPassengerService passengers,
  IBookingService bookings,
  IPiiAuditRepository audit,
  TimeProvider clock
) : IPiiRevealService
{
  public Task<Result<PiiAuditPage>> SearchAudit(PiiAuditSearch search) => audit.Search(search);

  public async Task<Result<PiiReveal>> Reveal(PiiRevealRequest request)
  {
    // your own data is never masked from you: nothing to reveal, nothing to audit
    if (request.ActorUserId == request.SubjectUserId)
      return await this.Load(request.SubjectUserId);

    var actor = await users.GetById(request.ActorUserId);
    if (actor.IsFailure())
      return actor.FailureOrDefault()!;
    var actorUsername = actor.SuccessOrDefault()?.Principal.Record.Username ?? string.Empty;

    var draft = new PiiRevealAuditRecord
    {
      ActorUserId = request.ActorUserId,
      ActorUsername = actorUsername,
      SubjectUserId = request.SubjectUserId,
      Reason = request.Reason.Trim(),
      Outcome = PiiRevealOutcome.Mismatch,
      RequesterIp = request.RequesterIp,
    };

    var attempt = await audit.RecordAttempt(
      draft,
      PiiRevealPolicy.AttemptLimit,
      PiiRevealPolicy.AttemptWindow,
      () => this.UsernameMatches(request.SubjectUserId, request.Username)
    );
    if (attempt.IsFailure())
      return attempt.FailureOrDefault()!;

    var done = attempt.SuccessOrDefault()!;
    return done.Audit.Record.Outcome switch
    {
      PiiRevealOutcome.Success => await this.Load(request.SubjectUserId),
      PiiRevealOutcome.RateLimited => (Result<PiiReveal>)new PiiRevealRateLimitedException(
                (int)Math.Ceiling((done.RetryAfter ?? PiiRevealPolicy.AttemptWindow).TotalSeconds),
                PiiRevealPolicy.AttemptLimit,
                (int)PiiRevealPolicy.AttemptWindow.TotalMinutes
              ),
      _ => (Result<PiiReveal>)new PiiRevealMismatchException(),
    };
  }

  // exact: ordinal, case-sensitive; only the ends of what was typed are trimmed.
  // An unknown user is simply "no match", indistinguishable from a wrong name.
  private async Task<Result<bool>> UsernameMatches(string subjectUserId, string typed)
  {
    var subject = await users.GetById(subjectUserId);
    if (subject.IsFailure())
      return subject.FailureOrDefault()!;
    var actual = subject.SuccessOrDefault()?.Principal.Record.Username;
    if (string.IsNullOrEmpty(actual))
      return false;
    return CryptographicOperations.FixedTimeEquals(
      Encoding.UTF8.GetBytes(typed.Trim()),
      Encoding.UTF8.GetBytes(actual)
    );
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
