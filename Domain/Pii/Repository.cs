using CSharp_Result;

namespace Domain.Pii;

// What a scoped door decided about the thing it read, inside the same
// transaction that wrote the audit row.
public record PiiScopeVerdict(bool Applies, string OwnerUserId);

public record PiiScopedAttempt<T>
{
  // null = nothing with that id exists
  public T? Snapshot { get; init; }
  public required bool Applies { get; init; }
  public required PiiRevealAudit Audit { get; init; }
}

// which row a scoped door serialises with (a state change on it waits for the audit commit)
public enum PiiLockTarget
{
  Withdrawal,
  Booking,
}

public interface IPiiAuditRepository
{
  // Atomically (one transaction): take the actor's lock, then pin the LIVE
  // subject (its row is share-locked, so a rename or wipe waits for the commit)
  // and read its username, then count the actor's Success/Mismatch attempts
  // inside the window; at or over the limit the row is written as RateLimited
  // and neither callback runs; otherwise isMatch(liveUsername) decides Success
  // or Mismatch. A wiped or missing subject has no username (null). On a match,
  // `load` reads the payload INSIDE the same transaction, so identity, username
  // and bundle are the data as of the commit. draft.SubjectUserId is the raw id
  // (stored as-is only when well formed and real).
  // The audit row is committed before this returns — if the write or the load
  // fails the Result fails and nothing is revealed. draft.Record.Outcome is ignored.
  Task<Result<PiiRevealAttempt>> RecordAttempt(
    PiiRevealAuditRecord draft,
    int limit,
    TimeSpan window,
    Func<string?, bool> isMatch,
    Func<Task<Result<PiiReveal>>> load
  );

  // A scoped door (no username): lock the target row, read it (`read` runs in
  // the transaction), judge it, append the audit row, commit. A concurrent
  // state change waits for the commit, so the status, the owner and the
  // payload are one snapshot and the audit row describes exactly what is
  // returned. A missing target is audited too (subject = hashed reference).
  // draft.Record.Outcome / SubjectUserId are decided here.
  Task<Result<PiiScopedAttempt<T>>> RecordScoped<T>(
    PiiRevealAuditRecord draft,
    PiiLockTarget target,
    Guid targetId,
    Func<Task<Result<T?>>> read,
    Func<T, PiiScopeVerdict> judge
  )
    where T : class;

  // plain append of one audit row (rejected / invalid requests)
  Task<Result<PiiRevealAudit>> Add(PiiRevealAuditRecord record);

  Task<Result<PiiAuditPage>> Search(PiiAuditSearch search);
}

// username-only lookup: the reveal door compares against it and nothing else
// about the user is loaded to do so
public interface IPiiSubjectLookup
{
  Task<Result<string?>> UsernameOf(string userId);
}
