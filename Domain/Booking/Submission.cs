using CSharp_Result;

namespace Domain.Booking;

public record BookingSubmitLine(BookingRecord Booking, bool Priority, string? ExpectedCost = null);
public record BookingSubmitRequest(IReadOnlyList<BookingSubmitLine> Lines, string ExpectedTotal);
public record BookingLineQuote(int Index, BookingPriceBreakdown Price, decimal PriorityFee,
  string Cost, IReadOnlyList<string> Problems);
public record BookingLinesQuote(IReadOnlyList<BookingLineQuote> Lines, string Total, string Message);
public record BookingSubmitResponse(Guid SubmissionId, IReadOnlyList<Guid> BookingIds,
  int LineCount, string Total, string Message);
public record StoredBookingSubmission(string RequestHash, BookingSubmitResponse Result);

// Only stable codes and indices: never include the request/passenger in an exception or log.
public class BookingSubmitException(int status, string code, string message,
  IReadOnlyList<BookingLineQuote>? lines = null) : Exception(message)
{
  public int Status { get; } = status;
  public string Code { get; } = code;
  public IReadOnlyList<BookingLineQuote> Lines { get; } = lines ?? [];
}

public interface IBookingCreateCore
{
  Task<Result<BookingPrincipal>> CreateCore(string userId, decimal cost, BookingRecord record,
    BookingPriceBreakdown? breakdown, PaymentMethod paymentMethod);
}

public interface IBookingSubmissionRepository
{
  Task<Result<bool>> LockUser(string userId);
  Task<Result<StoredBookingSubmission?>> Get(string userId, string key);
  // Sorted slot locks serialize duplicate checks and priority-cap decisions across users.
  Task<Result<Unit>> LockSlots(IReadOnlyList<BookingSubmitLine> lines);
  // THIS account already holds an active booking of the passport on the train. Never another account's: whether somebody
  // else booked a passenger is KTMB's rule to enforce at buy time, not something a customer may probe.
  Task<Result<bool>> AlreadyBooked(string userId, BookingRecord line);
  Task<Result<Unit>> Create(Guid id, string userId, string key, Guid cardId,
    StoredBookingSubmission response);
  Task<Result<Unit>> Attach(Guid bookingId, Guid submissionId, bool priority, decimal fee);
  Task<Result<Unit>> StoreResponse(Guid id, StoredBookingSubmission response);
}

public interface IBookingSubmitService
{
  Task<Result<BookingLinesQuote>> Quote(string userId, IReadOnlyList<BookingSubmitLine> lines,
    string[]? callerTokenRoles, int maxLines);
  Task<Result<BookingSubmitResponse>> Submit(string userId, string key, string requestHash,
    BookingSubmitRequest request, string[]? callerTokenRoles, int maxLines);
  // true when this key already carries a stored submission of a DIFFERENT request (the documented 409, which must win
  // over a field-validation 400 of the new body)
  Task<Result<bool>> KeyReusedWithDifferentRequest(string userId, string key, string requestHash);
}
