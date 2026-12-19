using CSharp_Result;
using Domain.Exceptions;

namespace Domain.Booking;

public partial class BookingService
{
  public Task<Result<BookingPrincipal?>> Paying(Guid id, Guid attemptId, Guid payToken) =>
    transaction.StartReadCommitted(() => repo.WritePayFence(id, attemptId, payToken, this.Clock.GetUtcNow()));

  public Task<Result<BookingPrincipal?>> PayNotSent(Guid id, Guid attemptId, Guid payToken)
  {
    Domain.Card.CardCharge? toVoid = null;
    return transaction.StartReadCommitted(
      () => repo.GetForTransition(null, id)
        .NullToError(id.ToString())
        .DoAwait(DoType.MapErrors, b => Task.FromResult(CheckPayAbort(b.Principal, attemptId, payToken)))
        .DoAwait(DoType.MapErrors, _ => repo.ClearPayFence(id, attemptId, payToken))
        .DoAwait(DoType.MapErrors, b => this.BeginCardVoid(b, c => toVoid = c))
        .ThenAwait(_ => repo.Update(null, id,
          new BookingStatus { Status = BookStatus.Pending, CompletedAt = null }, null, null))
    ).DoAwait(DoType.Ignore, _ => this.VoidAfterCommit(toVoid))
      .DoAwait(DoType.Ignore, b => this.FeatureCdc(b));
  }

  private static Result<int> CheckPayAbort(BookingPrincipal b, Guid attemptId, Guid token)
  {
    if (!MultiSlotBooking.IsFeature(b) || b.Status.Status != BookStatus.Buying
      || b.Complete.BookingNumber != null || b.BuyAttemptId != attemptId
      || (b.PayToken != null && b.PayToken != token))
      return MultiSlotBooking.Refuse("stale", "The pay abort no longer owns a live, uncaptured attempt");
    return 0;
  }

  public Task<Result<BookingAttemptEvidence>> RecordAttemptEvidence(Guid id, Guid attemptId,
    Guid? payToken, BookingAttemptEvidenceRequest request) =>
    transaction.StartReadCommitted(() => repo.RecordAttemptEvidence(id, attemptId, payToken, request))
      .DoAwait(DoType.Ignore, e => e.Unreconciled
        ? cdcRepository.Add("pin") : Task.FromResult(new Unit().ToResult()));

  public Task<Result<IReadOnlyList<BookingAttemptEvidence>>> AttemptEvidence(Guid id, Guid attemptId) =>
    repo.AttemptEvidence(id, attemptId);

  private Task<Result<int>> GuardFence(Booking b, bool acceptLoss = false) =>
    Task.FromResult(MultiSlotBooking.CheckFence(b.Principal, acceptLoss));

  private Task<Result<Unit>> FeatureCdc(BookingPrincipal? b) =>
    b != null && MultiSlotBooking.IsFeature(b)
      ? cdcRepository.Add("update") : Task.FromResult(new Unit().ToResult());

  private Task<Result<int>> GuardRefundDeadline(Booking b, bool acceptLoss)
  {
    if (!MultiSlotBooking.IsFeature(b.Principal) || (acceptLoss
      && b.Principal.Status.Status == BookStatus.RequireManualIntervention))
      return Task.FromResult<Result<int>>(0);
    return Task.FromResult<Result<int>>(
      BookingPurchaseTiming.LeadTime(b.Principal.Record.Date, MultiSlotBooking.Deadline(b.Principal),
        this.Clock.GetUtcNow()) <= TimeSpan.Zero
        ? 0 : MultiSlotBooking.Refuse("deadline_not_reached", "The latest requested departure has not passed"));
  }
}
