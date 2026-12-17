using CSharp_Result;

namespace Domain.Pii;

public interface IPiiAuditRepository
{
  // Atomically (one transaction, serialised per actor): count the actor's
  // Success/Mismatch attempts inside the window; at or over the limit the
  // row is written as RateLimited and isMatch is NOT called; otherwise isMatch
  // decides Success or Mismatch. The audit row is committed before this
  // returns — if the write fails the Result fails and nothing is revealed.
  // draft.Record.Outcome is ignored.
  Task<Result<PiiRevealAttempt>> RecordAttempt(
    PiiRevealAuditRecord draft,
    int limit,
    TimeSpan window,
    Func<Task<Result<bool>>> isMatch
  );

  // plain append of one audit row (the scoped doors); a failed write fails the
  // caller, so nothing is revealed without its row
  Task<Result<PiiRevealAudit>> Add(PiiRevealAuditRecord record);

  Task<Result<PiiAuditPage>> Search(PiiAuditSearch search);
}
