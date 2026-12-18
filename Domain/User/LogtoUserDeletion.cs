using CSharp_Result;

namespace Domain.User;

// The erased user's sign-in account (Logto: username, password hash, sign-in logs) must go too.
// Logto cannot join the database transaction, so the deletion is a DURABLE JOB, exactly like
// ITicketDeletionJobs: it is written in the same transaction as the erasure (so it exists if and
// only if the erasure committed) and is then carried out - now, and retried by a worker with
// back-off until Logto confirms (2xx, or 404 = already gone).
//
// The job is ALWAYS enqueued (it is only a row). Nothing talks to Logto while the
// LogtoUserDeletion:Enabled flag is off; erasures done while it is off are deleted once the flag
// is turned on, because the worker then finds the still-open jobs.
//
// zinc's user id IS the Logto user id: UserData.Id is the JWT `sub` (AuthService maps `sub` to
// the identity name) and a Logto `sub` is the Logto user id.
public interface ILogtoUserDeletionJobs
{
  // part of the CALLER's transaction; idempotent per user id
  Task<Result<Unit>> Enqueue(string userId);

  // tries the due jobs; returns how many accounts were confirmed deleted. A no-op while the
  // feature is disabled. Never throws (except shutdown): failures leave the job open with back-off.
  Task<int> Drain(int limit, CancellationToken ct = default);
}

// What one Logto delete attempt came to. Detail is a short, PII-free code ("http_500",
// "timeout") that is safe to store and log.
public record LogtoDeleteOutcome(bool Done, string Detail);

public interface ILogtoUserClient
{
  Task<LogtoDeleteOutcome> DeleteUser(string userId, CancellationToken ct = default);
}
