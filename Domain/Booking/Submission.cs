using System.Text.Json;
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

// A PayNow order's database half: the submission (= order id), its bookings (AwaitingPayment) and the order row,
// committed together. Created = false on an idempotent replay of the same key and body.
public record PayNowSubmitted(Guid OrderId, bool Created);

// A purchase keeps only the booking id: a replay re-reads that booking, so no passenger data is stored twice.
public record PurchaseResponse(Guid BookingId);
public record StoredPurchase(string RequestHash, PurchaseResponse Result);

// What the repository reads back for a user's key. The row may belong to a submit-lines or a purchase call; the
// request hash decides whether it is the same request, and only then is the result read as the right type.
public record StoredIdempotency(string RequestHash, JsonElement Result);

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
  Task<Result<StoredIdempotency?>> Get(string userId, string key);
  // Sorted slot locks serialize duplicate checks and priority-cap decisions across users.
  Task<Result<Unit>> LockSlots(IReadOnlyList<BookingSubmitLine> lines);
  // THIS account already holds an active booking of the passport on the train. Never another account's: whether somebody
  // else booked a passenger is KTMB's rule to enforce at buy time, not something a customer may probe.
  Task<Result<bool>> AlreadyBooked(string userId, BookingRecord line);
  // cardId null = a PayNow order (no card behind it)
  Task<Result<Unit>> Create(Guid id, string userId, string key, Guid? cardId,
    StoredBookingSubmission response);
  Task<Result<Unit>> Attach(Guid bookingId, Guid submissionId, bool priority, decimal fee);
  Task<Result<Unit>> StoreResponse(Guid id, StoredBookingSubmission response);
  // POST purchase with an Idempotency-Key: one audit row per key, same table and unique (user, key) index.
  Task<Result<Unit>> CreatePurchase(Guid id, string userId, string key, Guid? cardId, decimal total,
    StoredPurchase response);
  // A wallet purchase reads and rewrites the wallet balance; hold its row so other writers cannot interleave.
  Task<Result<Unit>> LockWallet(string userId);
}

public interface IBookingSubmitService
{
  // payNow = quote for a PayNow order: the saved card is neither needed nor checked
  Task<Result<BookingLinesQuote>> Quote(string userId, IReadOnlyList<BookingSubmitLine> lines,
    string[]? callerTokenRoles, int maxLines, bool payNow = false);

  // The database half of a PayNow order under the SAME rules as Submit (user lock, slot locks, quote check, one
  // commit, replay or 409 per Idempotency-Key). The bookings are created AwaitingPayment, outside the queue.
  Task<Result<PayNowSubmitted>> SubmitPayNow(string userId, string key, string requestHash,
    BookingSubmitRequest request, string[]? callerTokenRoles, int maxLines, Func<Task<Result<Domain.PayNow.PayNowPayee?>>> payee,
    TimeSpan ttl, string currency);
  Task<Result<BookingSubmitResponse>> Submit(string userId, string key, string requestHash,
    BookingSubmitRequest request, string[]? callerTokenRoles, int maxLines);
  // true when this key already carries a stored submission of a DIFFERENT request (the documented 409, which must win
  // over a field-validation 400 of the new body)
  Task<Result<bool>> KeyReusedWithDifferentRequest(string userId, string key, string requestHash);

  // Replay lookup for a purchase, before any validation or pricing. null = a first request; 409 on a different body.
  Task<Result<BookingPrincipal?>> FindPurchase(string userId, string key, string requestHash);

  // The booking purchase under the SAME idempotency rules as Submit (one user lock, replay or 409, one commit).
  Task<Result<BookingPrincipal>> Purchase(string userId, string key, string requestHash, decimal cost,
    BookingRecord record, BookingPriceBreakdown? breakdown, PaymentMethod paymentMethod);
}
