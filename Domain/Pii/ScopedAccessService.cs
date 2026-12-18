using CSharp_Result;
using Domain.Booking;
using Domain.Exceptions;
using Domain.Withdrawal;

namespace Domain.Pii;

public class PiiScopedAccessService(
  IPiiSubjectLookup lookup,
  IWithdrawalService withdrawals,
  IBookingService bookings,
  IPiiAuditRepository audit,
  TimeProvider clock
) : IPiiScopedAccessService
{
  public async Task<Result<PiiPayoutDetails>> PayoutDetails(
    string actorUserId,
    Guid withdrawalId,
    string? requesterIp
  )
  {
    var draft = await this.Draft(actorUserId, PiiScopes.ManualPayout, PiiAccessKind.ManualPayout, requesterIp);
    if (draft.IsFailure())
      return draft.FailureOrDefault()!;

    // lock + read + judge + audit + commit in ONE transaction: the status, the
    // number and the audit row describe the same moment
    var attempt = await audit.RecordScoped<Domain.Withdrawal.Withdrawal>(
      draft.SuccessOrDefault()! with { WithdrawalId = withdrawalId },
      PiiLockTarget.Withdrawal,
      withdrawalId,
      () => withdrawals.Get(withdrawalId, null),
      w => new PiiScopeVerdict(
        w.Principal.Record.Method == WithdrawalMethod.PayNow
          && w.Principal.Record.PayNowNumber is { Length: > 0 }
          && w.Principal.Status.Status is WithdrawStatus.Pending or WithdrawStatus.RequireManualIntervention,
        w.User.Id
      )
    );
    if (attempt.IsFailure())
    {
      await this.RecordFailed(draft.SuccessOrDefault()! with { WithdrawalId = withdrawalId }, withdrawalId);
      return attempt.FailureOrDefault()!;
    }
    var done = attempt.SuccessOrDefault()!;
    var w = done.Snapshot;
    if (w == null)
      return new NotFoundException(typeof(WithdrawalPrincipal), withdrawalId.ToString());
    var status = w.Principal.Status.Status;
    if (!done.Applies)
      return new PiiScopeNotApplicableException("manual_payout", status.ToString());

    var now = clock.GetUtcNow().UtcDateTime;
    return new PiiPayoutDetails
    {
      WithdrawalId = withdrawalId,
      UserId = w.User.Id,
      PayNowNumber = w.Principal.Record.PayNowNumber!,
      Status = status.ToString(),
      RevealedAt = now,
      ExpiresAt = now + PiiRevealPolicy.RevealTtl,
    };
  }

  public async Task<Result<PiiBookingAccess>> BookingAccess(
    string actorUserId,
    Guid bookingId,
    PiiBookingPurpose purpose,
    string? requesterIp
  )
  {
    var draft = await this.Draft(actorUserId, Reason(purpose), PiiAccessKind.BookingAccess, requesterIp);
    if (draft.IsFailure())
      return draft.FailureOrDefault()!;

    var attempt = await audit.RecordScoped<Domain.Booking.Booking>(
      draft.SuccessOrDefault()! with { BookingId = bookingId },
      PiiLockTarget.Booking,
      bookingId,
      () => bookings.Get(null, bookingId),
      b => new PiiScopeVerdict(Applies(purpose, b.Principal.Status.Status), b.Principal.UserId)
    );
    if (attempt.IsFailure())
    {
      await this.RecordFailed(draft.SuccessOrDefault()! with { BookingId = bookingId }, bookingId);
      return attempt.FailureOrDefault()!;
    }
    var done = attempt.SuccessOrDefault()!;
    var b = done.Snapshot?.Principal;
    if (b == null)
      return new NotFoundException(typeof(BookingPrincipal), bookingId.ToString());
    if (!done.Applies)
      return new PiiScopeNotApplicableException(Snake(purpose), b.Status.Status.ToString());

    var now = clock.GetUtcNow().UtcDateTime;
    return new PiiBookingAccess
    {
      BookingId = bookingId,
      UserId = b.UserId,
      Status = b.Status.Status.ToString(),
      Purpose = purpose,
      Passenger = b.Record.Passenger,
      TicketKey = b.Complete.Ticket,
      RevealedAt = now,
      ExpiresAt = now + PiiRevealPolicy.RevealTtl,
    };
  }

  public async Task<Result<Unit>> RecordRejected(
    string actorUserId,
    Guid? bookingId,
    string? requesterIp,
    PiiAccessKind kind = PiiAccessKind.BookingAccess
  )
  {
    var draft = await this.Draft(actorUserId, PiiScopes.InvalidRequest, kind, requesterIp);
    var row = await audit.Add(
      (draft.SuccessOrDefault() ?? this.Anonymous(actorUserId, requesterIp, kind)) with
      {
        SubjectUserId = PiiSubject.Reference(bookingId?.ToString()),
        Outcome = PiiRevealOutcome.NotApplicable,
        BookingId = bookingId,
      }
    );
    return row.IsFailure() ? row.FailureOrDefault()! : new Unit().ToResult();
  }

  // the read or the audit transaction failed and rolled back: leave a Failed row on a
  // clean state (best effort; the repository logs a stable code if the store is down)
  private async Task RecordFailed(PiiRevealAuditRecord draft, Guid target) =>
    await audit.Add(draft with { SubjectUserId = PiiSubject.Reference(target.ToString()), Outcome = PiiRevealOutcome.Failed });

  // the label lookup failed: the row is written anyway, with an empty username
  private PiiRevealAuditRecord Anonymous(string actorUserId, string? ip, PiiAccessKind kind) =>
    new()
    {
      ActorUserId = actorUserId,
      ActorUsername = string.Empty,
      SubjectUserId = string.Empty,
      Reason = PiiScopes.InvalidRequest,
      Outcome = PiiRevealOutcome.NotApplicable,
      RequesterIp = ip,
      Kind = kind,
    };

  public async Task<Result<Unit>> RecordTicketRepaired(
    string actorUserId,
    BookingPrincipal repaired,
    string? requesterIp
  )
  {
    var draft = await this.Draft(actorUserId, PiiScopes.TicketRepair, PiiAccessKind.TicketRepair, requesterIp);
    if (draft.IsFailure())
      return draft.FailureOrDefault()!;
    var row = await audit.Add(
      draft.SuccessOrDefault()! with
      {
        SubjectUserId = PiiSubject.Stored(repaired.UserId, true),
        Outcome = PiiRevealOutcome.Success,
        BookingId = repaired.Id,
      }
    );
    return row.IsFailure() ? row.FailureOrDefault()! : new Unit().ToResult();
  }

  public async Task<Result<Unit>> RecordTicketRepairRefused(
    string actorUserId,
    Guid bookingId,
    bool notApplicable,
    string? requesterIp
  )
  {
    var draft = await this.Draft(actorUserId, PiiScopes.TicketRepair, PiiAccessKind.TicketRepair, requesterIp);
    if (draft.IsFailure())
      return draft.FailureOrDefault()!;
    var row = await audit.Add(
      draft.SuccessOrDefault()! with
      {
        SubjectUserId = PiiSubject.Reference(bookingId.ToString()),
        Outcome = notApplicable ? PiiRevealOutcome.NotApplicable : PiiRevealOutcome.Failed,
        BookingId = bookingId,
      }
    );
    return row.IsFailure() ? row.FailureOrDefault()! : new Unit().ToResult();
  }

  private static bool Applies(PiiBookingPurpose purpose, BookStatus status) =>
    purpose switch
    {
      PiiBookingPurpose.ManualIntervention => status == BookStatus.RequireManualIntervention,
      PiiBookingPurpose.TicketRepair => status == BookStatus.Completed,
      PiiBookingPurpose.TerminateRefund => status is BookStatus.Terminated or BookStatus.Refunded,
      _ => false,
    };

  private static string Reason(PiiBookingPurpose p) =>
    p switch
    {
      PiiBookingPurpose.ManualIntervention => PiiScopes.ManualIntervention,
      PiiBookingPurpose.TicketRepair => PiiScopes.TicketRepair,
      _ => PiiScopes.TerminateRefund,
    };

  public static string Snake(PiiBookingPurpose p) => Reason(p);

  private async Task<Result<PiiRevealAuditRecord>> Draft(
    string actorUserId,
    string reason,
    PiiAccessKind kind,
    string? ip
  )
  {
    // the name is only a label: a failed lookup must not skip the audit row
    var actor = await lookup.UsernameOf(actorUserId);
    return new PiiRevealAuditRecord
    {
      ActorUserId = actorUserId,
      ActorUsername = actor.SuccessOrDefault() ?? string.Empty,
      SubjectUserId = string.Empty,
      Reason = reason,
      Outcome = PiiRevealOutcome.NotApplicable,
      RequesterIp = ip,
      Kind = kind,
    };
  }
}
