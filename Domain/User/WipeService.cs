using CSharp_Result;
using Domain.Booking;
using Domain.Exceptions;
using Domain.Passenger;
using Domain.Withdrawal;

namespace Domain.User;

// PDPA right-to-erasure: deletes/anonymizes the user's personal data while
// retaining the financial records (bookings' revenue fields, wallets,
// transactions, payments, withdrawals) for the 5-year accounting retention.
// The surgical alternative to DELETE /User/{id}, which removes the row (and
// cascades) entirely.
public interface IUserWipeService
{
  // null = no such user (404); InvalidUserWipeOperationException (409) when
  // the wallet still holds money, a payout is in flight, or already wiped
  Task<Result<UserWipe?>> Wipe(string userId, string wipedById);
}

public class UserWipeService(
  IUserRepository userRepo,
  IPassengerRepository passengerRepo,
  IBookingRepository bookingRepo,
  IBookingStorage bookingStorage,
  IWithdrawalRepository withdrawalRepo,
  ITransactionManager transaction,
  Domain.Card.ICardWipeGuard? cardGuard = null,
  ITicketDeletionJobs? ticketJobs = null,
  ILogtoUserDeletionJobs? logtoJobs = null,
  TimeSpan? logtoDrainBudget = null,
  Domain.PayNow.IPayNowProfileRepository? payNowProfiles = null
) : IUserWipeService
{
  public static readonly TimeSpan DefaultLogtoDrainBudget = TimeSpan.FromSeconds(10);

  // payout states that still move money — the user must be fully paid out
  // (Completed / Rejected / Cancel) before erasure
  private static readonly WithdrawStatus[] InFlightStatuses =
  [
    WithdrawStatus.Pending,
    WithdrawStatus.Processing,
    WithdrawStatus.RequireManualIntervention,
  ];

  // the pinned anonymization shape: 'deleted-' + first 8 chars of the user
  // id — deterministic, so re-runs and audits can recognize a wiped row
  public static string AnonymizedUsername(string id) =>
    "deleted-" + id[..Math.Min(8, id.Length)];

  public Task<Result<UserWipe?>> Wipe(string userId, string wipedById)
  {
    return userRepo
      .GetById(userId)
      .ThenAwait(user =>
        user == null
          ? Task.FromResult((Result<UserWipe?>)(UserWipe?)null)
          : this.WipeExisting(user, wipedById)
      );
  }

  private async Task<Result<UserWipe?>> WipeExisting(User user, string wipedById)
  {
    var userId = user.Principal.Id;

    // refuse re-wipe: the stamp marks the row as already anonymized
    if (user.Principal.WipedAt != null)
      return new InvalidUserWipeOperationException(
        $"User '{userId}' has already been wiped",
        userId,
        "already_wiped"
      );

    // every cent must be paid out first — erasing while money is held would
    // orphan funds we can no longer attribute or return
    var w = user.Wallet.Record;
    if (w.Usable > 0 || w.WithdrawReserve > 0 || w.BookingReserve > 0)
      return new InvalidUserWipeOperationException(
        $"User '{userId}' still holds money in the wallet; pay the user out fully before wiping",
        userId,
        "wallet_not_empty"
      );

    var inFlight = await this.GuardNoInFlightWithdrawals(userId);
    if (inFlight.IsFailure())
      return inFlight.FailureOrDefault();

    // card money: early read-only refusal (before any blob is removed). The authoritative,
    // race-free check + card retirement run INSIDE the erasure transaction below.
    if (cardGuard != null)
    {
      var early = await cardGuard.EnsureSettled(userId);
      if (early.IsFailure())
        return early.FailureOrDefault();
    }

    // Nothing is deleted from object storage until the erasure has COMMITTED. The ticket keys are
    // read inside the erasure transaction and written there as a durable deletion job (so a
    // refused / failed / rolled-back wipe never touches an object, and a committed one always
    // gets its objects removed, retried by a worker until the storage confirms).
    var keys = Array.Empty<string>();
    var wiped = await transaction
      .Start(() =>
        (cardGuard?.SettleForWipe(userId) ?? Task.FromResult(new Result<Unit>(new Unit())))
          .ThenAwait(_ => bookingRepo.ListTicketKeys(userId))
          .ThenAwait(k =>
          {
            keys = k;
            return ticketJobs?.Enqueue(k) ?? Task.FromResult(new Result<Unit>(new Unit()));
          })
          // the sign-in (Logto) account goes with the erasure: a durable job, written here so it exists
          // iff the erasure commits (always queued; nothing calls Logto while the feature flag is off)
          .ThenAwait(_ => logtoJobs?.Enqueue(userId) ?? Task.FromResult(new Result<Unit>(new Unit())))
          .ThenAwait(_ => passengerRepo.DeleteByUser(userId))
          .ThenAwait(_ => bookingRepo.WipePersonalData(userId))
          .ThenAwait(_ => userRepo.Wipe(userId, wipedById))
          // The PayNow payout target (legal name + phone) is personal data: gone with the erasure. It is
          // deleted AFTER the user row is updated (which holds that row's lock to the commit), because a
          // profile save share-locks the same row and re-checks WipedAt: a save that won the lock is
          // deleted here, a save that lost it finds the user wiped and writes nothing.
          .ThenAwait(async p =>
          {
            if (payNowProfiles == null || p == null)
              return new Result<UserPrincipal?>(p);
            var gone = await payNowProfiles.Delete(userId);
            return gone.IsFailure() ? gone.FailureOrDefault()! : new Result<UserPrincipal?>(p);
          })
          // the row was read above; vanishing mid-transaction is a hard fault
          .NullToError(userId)
      );
    if (wiped.IsFailure())
      return wiped.FailureOrDefault()!;

    // committed: now (best effort) remove the objects; whatever fails here is retried by the worker
    if (ticketJobs != null)
      await ticketJobs.Drain(Math.Max(keys.Length, 1));
    else
      await this.RemoveTickets(keys);

    // best effort too: a Logto outage or a disabled flag leaves the job open for the worker. The
    // drain gets a short TOTAL budget so a slow Logto can never turn a committed wipe into a client
    // timeout; whatever it did not finish stays durable for the worker.
    if (logtoJobs != null)
    {
      using var budget = new CancellationTokenSource(logtoDrainBudget ?? DefaultLogtoDrainBudget);
      try
      {
        await logtoJobs.Drain(5, budget.Token);
      }
      catch (OperationCanceledException)
      {
        // budget spent: the wipe has committed and must still succeed
      }
    }

    var p = wiped.SuccessOrDefault()!;
    return (UserWipe?)new UserWipe { Id = p.Id, WipedAt = p.WipedAt!.Value };
  }

  private async Task<Result<Unit>> GuardNoInFlightWithdrawals(string userId)
  {
    foreach (var status in InFlightStatuses)
    {
      var r = await withdrawalRepo.Search(
        new WithdrawalSearch
        {
          UserId = userId,
          Status = status,
          Limit = 1,
        }
      );
      if (r.IsFailure())
        return r.FailureOrDefault();
      if (r.Get().Any())
        return new InvalidUserWipeOperationException(
          $"User '{userId}' has a withdrawal in state '{status}'; it must settle before wiping",
          userId,
          "withdrawal_in_flight"
        );
    }

    return new Unit();
  }

  private async Task<Result<Unit>> RemoveTickets(string[] keys)
  {
    foreach (var key in keys)
    {
      var r = await bookingStorage.Remove(key);
      if (r.IsFailure())
        return r.FailureOrDefault();
    }

    return new Unit();
  }
}
