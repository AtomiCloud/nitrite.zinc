using CSharp_Result;

namespace Domain.User;

// Ticket PDFs of an erased user. Object storage cannot join the database transaction, so the
// deletion is a DURABLE JOB: it is written in the same transaction as the erasure (so it exists
// if and only if the erasure committed) and is then carried out - now, and retried by a worker
// until the storage confirms. A refused or failed wipe therefore never deletes a single object.
public interface ITicketDeletionJobs
{
  // part of the CALLER's transaction; idempotent per key
  Task<Result<Unit>> Enqueue(string[] keys);

  // an object that was just stored but may never get referenced (the booking write can be refused or
  // crash): queued NOW, deleted after `grace` unless some booking references it by then
  Task<Result<Unit>> EnqueueOrphanCandidate(string key, TimeSpan grace);

  // tries the open jobs; returns how many objects were removed
  // stops before starting any further provider/storage effect once `ct` fires; unfinished
  // jobs stay durable for the next worker
  Task<int> Drain(int limit, CancellationToken ct = default);
}
