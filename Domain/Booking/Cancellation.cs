using CSharp_Result;

namespace Domain.Booking;

// The durable "cancel this ticket at KTMB" request of a Terminated card booking. It is committed WITH the status change
// (so a crash can never leave a Terminated booking whose cancellation nobody will ever ask for) and lives until tin's
// cancellation-confirmed report arrives; a worker publishes it to tin again meanwhile (tin dedupes by booking).
public interface IBookingCancellationOutbox
{
  // inside the caller's transaction; idempotent
  Task<Result<Unit>> Record(Guid bookingId);

  // inside the confirmation's transaction; idempotent, harmless when there is no row
  Task<Result<Unit>> Confirm(Guid bookingId);

  // after a publish attempt (success or not): counts it and pushes the next one out
  Task<Result<Unit>> Published(Guid bookingId);

  // unconfirmed requests that have waited since before `olderThan` and whose back-off is over
  Task<Result<IReadOnlyList<Guid>>> ListDue(DateTime olderThan, int limit);
}
