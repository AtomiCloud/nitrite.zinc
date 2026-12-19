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
    ).DoAwait(DoType.Ignore, _ => this.VoidAfterCommit(toVoid));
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
    transaction.StartReadCommitted(() => repo.RecordAttemptEvidence(id, attemptId, payToken, request));

  public Task<Result<IReadOnlyList<BookingAttemptEvidence>>> AttemptEvidence(Guid id, Guid attemptId) =>
    repo.AttemptEvidence(id, attemptId);

  public Task<Result<BookingPaymentCheck>> RecordPaymentCheck(Guid id, Guid attemptId,
    BookingPaymentCheckRequest request) =>
    transaction.StartReadCommitted(() => repo.RecordPaymentCheck(id, attemptId, request));

  public Task<Result<IReadOnlyList<BookingPaymentCheck>>> PaymentChecks(Guid id, Guid? attemptId) =>
    repo.PaymentChecks(id, attemptId);

  // KTMB did not take the money of an unclear (Recovering) attempt: reopen the fenced row. One transaction, the same
  // shape as PayNotSent: the audit row and the cleared fence, then this attempt's card authorisation claimed for
  // voiding and the status back to Pending (the update commits the CDC outbox row tin reads Pending from).
  public Task<Result<BookingPrincipal?>> KtmbNotPaid(Guid id, Guid attemptId, Guid payToken, KtmbNotPaidProof proof,
    TimeSpan departureBuffer, TimeSpan maxAge)
  {
    Domain.Card.CardCharge? toVoid = null;
    return transaction.StartReadCommitted(
      () => repo.GetForTransition(null, id)
        .NullToError(id.ToString())
        .DoAwait(DoType.MapErrors, b => Task.FromResult(KtmbNotPaidRules.CheckState(b.Principal, attemptId, payToken)))
        .DoAwait(DoType.MapErrors, _ => repo.ResolveKtmbNotPaid(id, attemptId, payToken, proof, departureBuffer, maxAge))
        .DoAwait(DoType.MapErrors, b => this.BeginCardVoid(b, c => toVoid = c))
        .ThenAwait(_ => repo.Update(null, id,
          new BookingStatus { Status = BookStatus.Pending, CompletedAt = null }, null, null))
    ).DoAwait(DoType.Ignore, _ => this.VoidAfterCommit(toVoid));
  }

  private Task<Result<int>> GuardFence(Booking b, bool acceptLoss = false) =>
    Task.FromResult(MultiSlotBooking.CheckFence(b.Principal, acceptLoss));

  private Task<Result<Unit>> PublishCdc(string action, BookingPrincipal? b) =>
    b != null && MultiSlotBooking.IsFeature(b)
      ? Task.FromResult(new Unit().ToResult()) : cdcRepository.Add(action);

  private Task<Result<Unit>> PublishCdc(string action, Booking? b) => this.PublishCdc(action, b?.Principal);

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
