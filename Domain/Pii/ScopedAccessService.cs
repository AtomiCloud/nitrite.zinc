using CSharp_Result;
using Domain.Booking;
using Domain.Exceptions;
using Domain.User;
using Domain.Withdrawal;

namespace Domain.Pii;

public class PiiScopedAccessService(
  IUserService users,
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
    var read = await withdrawals.Get(withdrawalId, null).NullToError(withdrawalId.ToString());
    if (read.IsFailure())
      return read.FailureOrDefault()!;
    var w = read.SuccessOrDefault()!;

    var status = w.Principal.Status.Status;
    var applies =
      w.Principal.Record.Method == WithdrawalMethod.PayNow
      && w.Principal.Record.PayNowNumber is { Length: > 0 }
      && status is WithdrawStatus.Pending or WithdrawStatus.RequireManualIntervention;

    var written = await this.Audit(
      actorUserId,
      w.User.Id,
      PiiScopes.ManualPayout,
      applies ? PiiRevealOutcome.Success : PiiRevealOutcome.NotApplicable,
      PiiAccessKind.ManualPayout,
      requesterIp,
      withdrawalId: withdrawalId
    );
    if (written.IsFailure())
      return written.FailureOrDefault()!;
    if (!applies)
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
    var read = await bookings.Get(null, bookingId).NullToError(bookingId.ToString());
    if (read.IsFailure())
      return read.FailureOrDefault()!;
    var b = read.SuccessOrDefault()!.Principal;

    var status = b.Status.Status;
    var applies = purpose switch
    {
      PiiBookingPurpose.ManualIntervention => status == BookStatus.RequireManualIntervention,
      PiiBookingPurpose.TicketRepair => status == BookStatus.Completed,
      PiiBookingPurpose.TerminateRefund => status is BookStatus.Terminated or BookStatus.Refunded,
      _ => false,
    };
    var reason = purpose switch
    {
      PiiBookingPurpose.ManualIntervention => PiiScopes.ManualIntervention,
      PiiBookingPurpose.TicketRepair => PiiScopes.TicketRepair,
      _ => PiiScopes.TerminateRefund,
    };

    var written = await this.Audit(
      actorUserId,
      b.UserId,
      reason,
      applies ? PiiRevealOutcome.Success : PiiRevealOutcome.NotApplicable,
      PiiAccessKind.BookingAccess,
      requesterIp,
      bookingId: bookingId
    );
    if (written.IsFailure())
      return written.FailureOrDefault()!;
    if (!applies)
      return new PiiScopeNotApplicableException(Snake(purpose), status.ToString());

    var now = clock.GetUtcNow().UtcDateTime;
    return new PiiBookingAccess
    {
      BookingId = bookingId,
      UserId = b.UserId,
      Status = status.ToString(),
      Purpose = purpose,
      Passenger = b.Record.Passenger,
      TicketKey = b.Complete.Ticket,
      RevealedAt = now,
      ExpiresAt = now + PiiRevealPolicy.RevealTtl,
    };
  }

  public static string Snake(PiiBookingPurpose p) =>
    p switch
    {
      PiiBookingPurpose.ManualIntervention => "manual_intervention",
      PiiBookingPurpose.TicketRepair => "ticket_repair",
      _ => "terminate_refund",
    };

  private async Task<Result<PiiRevealAudit>> Audit(
    string actorUserId,
    string subjectUserId,
    string reason,
    PiiRevealOutcome outcome,
    PiiAccessKind kind,
    string? ip,
    Guid? withdrawalId = null,
    Guid? bookingId = null
  )
  {
    var actor = await users.GetById(actorUserId);
    if (actor.IsFailure())
      return actor.FailureOrDefault()!;
    return await audit.Add(
      new PiiRevealAuditRecord
      {
        ActorUserId = actorUserId,
        ActorUsername = actor.SuccessOrDefault()?.Principal.Record.Username ?? string.Empty,
        SubjectUserId = subjectUserId,
        Reason = reason,
        Outcome = outcome,
        RequesterIp = ip,
        Kind = kind,
        WithdrawalId = withdrawalId,
        BookingId = bookingId,
      }
    );
  }
}
