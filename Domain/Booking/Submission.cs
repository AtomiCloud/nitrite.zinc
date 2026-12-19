using System.Text.Json;
using System.Text.Json.Serialization;
using CSharp_Result;

namespace Domain.Booking;

// One cart line. AlternativeTimes (0-2 more departures of the same date and direction) and Together (a party that must
// travel on one train) are the multi-slot plan section 4.1 fields; both absent = an ordinary line, byte for byte.
public record BookingSubmitLine(BookingRecord Booking, bool Priority, string? ExpectedCost = null,
  IReadOnlyList<TimeOnly>? AlternativeTimes = null, bool Together = false)
{
  public bool HasAlternatives => this.AlternativeTimes is { Count: > 0 };

  // a "feature line": its booking will be a feature row (SlotOptions or PartyId set)
  public bool IsFeature => this.HasAlternatives || this.Together;

  // the REQUESTED times, in the customer's order (first = first choice); immutable once submitted
  public IReadOnlyList<TimeOnly> RequestedTimes =>
    this.HasAlternatives ? [this.Booking.Time, .. this.AlternativeTimes!] : [this.Booking.Time];
}

// What the shared multi-slot gate allows right now (the same function as Payment/features). Off = today's behaviour.
// CardPayment is false for a payment channel that is not the saved card (PayNow orders in v1): feature lines are
// card-only.
public record SlotAdmission(bool MultiSlot, bool PartyTogether, int MaxSlotsPerLine = 3, bool CardPayment = true)
{
  public static SlotAdmission Off { get; } = new(false, false);
}

// the quoted price of one accepted time (a multi-slot line quotes every time so the site can show them)
public record BookingSlotPrice(string Time, string Cost);
public record BookingSubmitRequest(IReadOnlyList<BookingSubmitLine> Lines, string ExpectedTotal);
public record BookingLineQuote(int Index, BookingPriceBreakdown Price, decimal PriorityFee,
  string Cost, IReadOnlyList<string> Problems,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<BookingSlotPrice>? SlotPrices = null);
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
  // The record carries the REQUESTED set (SlotOptions, else Time) and whether the line is a feature line (SlotOptions or
  // PartyId set): the widened rule applies only when either side is a feature row, ordinary vs ordinary keeps today's
  // exact-time check (plan 4.1.6).
  Task<Result<bool>> AlreadyBooked(string userId, BookingRecord line);
  // Shared read of the database passport guard under the shared guard advisory lock (feature admission only).
  // Off by default so a repository without a database never admits a feature line.
  Task<Result<bool>> LockPassportGuard() => Task.FromResult(new Result<bool>(false));
  // the BookingParties row that links the together lines of one submit (inside the submit transaction)
  Task<Result<Guid>> CreateParty(string userId) => Task.FromResult(new Result<Guid>(Guid.NewGuid()));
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
    string[]? callerTokenRoles, int maxLines, bool payNow = false, SlotAdmission? slots = null);
  Task<Result<BookingLinesQuote>> Quote(string userId, IReadOnlyList<BookingSubmitLine> lines,
    string[]? callerTokenRoles, int maxLines, SlotAdmission? slots) =>
    this.Quote(userId, lines, callerTokenRoles, maxLines, false, slots);

  // The database half of a PayNow order under the SAME rules as Submit (user lock, slot locks, quote check, one
  // commit, replay or 409 per Idempotency-Key). The bookings are created AwaitingPayment, outside the queue.
  Task<Result<PayNowSubmitted>> SubmitPayNow(string userId, string key, string requestHash,
    BookingSubmitRequest request, string[]? callerTokenRoles, int maxLines, Func<Task<Result<Domain.PayNow.PayNowPayee?>>> payee,
    TimeSpan ttl, string currency);
  Task<Result<BookingSubmitResponse>> Submit(string userId, string key, string requestHash,
    BookingSubmitRequest request, string[]? callerTokenRoles, int maxLines,
    SlotAdmission? slots = null);
  // true when this key already carries a stored submission of a DIFFERENT request (the documented 409, which must win
  // over a field-validation 400 of the new body)
  Task<Result<bool>> KeyReusedWithDifferentRequest(string userId, string key, string requestHash);

  // Replay lookup for a purchase, before any validation or pricing. null = a first request; 409 on a different body.
  Task<Result<BookingPrincipal?>> FindPurchase(string userId, string key, string requestHash);

  // The booking purchase under the SAME idempotency rules as Submit (one user lock, replay or 409, one commit).
  Task<Result<BookingPrincipal>> Purchase(string userId, string key, string requestHash, decimal cost,
    BookingRecord record, BookingPriceBreakdown? breakdown, PaymentMethod paymentMethod);
}
