using System.Text;
using CSharp_Result;
using Domain.Exceptions;

namespace Domain.Payout;

// POC (not wired, not deployed): send money to a person's PayNow (mobile number) through Airwallex Transfers.
// SnatcherSeal use: automatic refunds when a PayNow-paid booking is terminated or we fail to get the ticket.
// One payout per refund id; every call is idempotent (see PayNowPayoutClient).

// who gets the money: the person's legal name and the PayNow mobile number they registered
public record PayNowPayee
{
  public required string LegalName { get; init; }

  // E.164, always +65XXXXXXXX (see PayNowMobile)
  public required string Mobile { get; init; }
}

public enum PayoutOutcome
{
  // the gateway has the transfer; it is neither paid nor dead yet
  InFlight = 0,
  Paid = 1,
  Failed = 2,

  // the gateway has no transfer for this request id
  NotFound = 3,
}

// what the gateway says about one transfer
public record PayNowTransfer
{
  public required string Id { get; init; }
  public required string RequestId { get; init; }

  // the gateway's own status word (PAID, FAILED, ...), kept for the admin
  public required string Status { get; init; }
  public required PayoutOutcome Outcome { get; init; }

  // why it failed (the gateway's failure code), when it did
  public string? FailureCode { get; init; }

  // the gateway's human text for the failure (e.g. "90701: Account closed")
  public string? FailureDetail { get; init; }
  public decimal? Fee { get; init; }
}

// One payout to ask for. PayoutKey is the id of the refund (or booking refund leg) it settles: the same key and
// attempt always map to the same gateway request id, so a repeated or concurrent call can never pay twice.
public record PayNowPayoutRequest
{
  public required string PayoutKey { get; init; }

  // 1, 2, ...: bump ONLY after the gateway proved the earlier attempt failed (a new attempt = a new request id)
  public int Attempt { get; init; } = 1;
  public required PayNowPayee Payee { get; init; }

  // known beneficiary at the gateway (saved from an earlier payout); null = create one
  public string? BeneficiaryId { get; init; }

  // SGD, positive, two decimals
  public required decimal Amount { get; init; }

  // shown to the recipient on their bank statement (see PayoutReference)
  public required string Reference { get; init; }

  // internal description (not shown to the recipient)
  public string? Remarks { get; init; }
}

public record PayNowPayoutResult
{
  public required string RequestId { get; init; }
  public string? BeneficiaryId { get; init; }
  public required PayNowTransfer Transfer { get; init; }
}

// The payment gateway as the payout client sees it. A DEFINITIVE rejection (the gateway says it did not create the
// thing) must come back as a PayoutRejectedException; every other failure is ambiguous (timeout, 5xx, ...).
public interface IPayNowPayoutGateway
{
  // creates a beneficiary for the payee and returns its id
  Task<Result<string>> CreateBeneficiary(PayNowPayee payee);

  // the transfer created under this request id, or null
  Task<Result<PayNowTransfer?>> FindTransfer(string requestId);

  Task<Result<PayNowTransfer>> CreateTransfer(string requestId, string beneficiaryId, decimal amount, string reference, string? remarks);

  // null when the gateway has no such transfer
  Task<Result<PayNowTransfer?>> GetTransfer(string transferId);
}

public static class PayNowMobile
{
  // Singapore mobile numbers: 8 digits starting 8 or 9 (6 is landline: PayNow cannot use it). Accepts 91234567,
  // +6591234567, 65 9123 4567, 9123-4567. Anything else is not a PayNow mobile.
  public static string? Normalize(string? raw)
  {
    if (string.IsNullOrWhiteSpace(raw))
      return null;
    var digits = new string(raw.Where(char.IsDigit).ToArray());
    if (digits.Length == 10 && digits.StartsWith("65", StringComparison.Ordinal))
      digits = digits[2..];
    if (digits.Length != 8 || digits[0] is not ('8' or '9'))
      return null;
    // a pasted '+' that was not +65 (e.g. +44...) never reaches here: its digits would not have been 8 long
    if (raw.TrimStart().StartsWith('+') && !raw.TrimStart().StartsWith("+65", StringComparison.Ordinal))
      return null;
    return "+65" + digits;
  }

  // The form the gateway accepts as a PayNow phone proxy (sandbox-verified): "+65-91234567" (the other forms give error 092)
  public static string ToProxy(string e164) => e164.Length == 11 && e164.StartsWith("+65", StringComparison.Ordinal) ? "+65-" + e164[3..] : e164;

  // "+65 ••••4567": the last four digits only (for emails and logs)
  public static string Mask(string e164) => e164.Length >= 4 ? $"+65 ••••{e164[^4..]}" : "+65 ••••";
}

// The text the recipient sees on their bank statement. The id is what matters (it ties the credit to our refund), so
// when the full text does not fit the limit the rest is shortened and the id is kept.
public static class PayoutReference
{
  // Sandbox-verified 17 Dec 2026 on a plain SG bank (FAST) transfer: reference 1..140 chars, $ and % accepted, 141 rejected
  // (error 018 length_max 140). The PayNow proxy rail could not be tested (not enabled), so pass a smaller limit if it differs.
  public const int DefaultMaxLength = 140;

  public static string Refund(string brand, decimal amount, string bookingRef, int maxLength = DefaultMaxLength, string? shortBrand = null)
  {
    var b = Clean(brand).ToUpperInvariant();
    var initials = Clean(shortBrand ?? (b.Length <= 3 ? b : b[..2])).ToUpperInvariant();
    var id = Clean(bookingRef);
    var candidates = new[]
    {
      $"{b} REFUND ${amount:0.00} {id}",
      $"{b} REFUND {id}",
      $"{initials} REFUND {id}",
      $"{initials} {id}",
    };
    foreach (var c in candidates)
      if (c.Length <= maxLength)
        return c;
    // even the shortest does not fit: keep the TAIL of the id (the unique end of it)
    var prefix = $"{initials} ";
    return prefix + id[^Math.Max(1, maxLength - prefix.Length)..];
  }

  // letters, digits, space and . - / $ % only (what the bank rails accept without surprises)
  public static string Clean(string s)
  {
    var sb = new StringBuilder();
    foreach (var c in s.Trim())
      sb.Append(char.IsLetterOrDigit(c) && c < 128 || c is ' ' or '.' or '-' or '/' or '$' or '%' ? c : ' ');
    return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
  }
}

public static class PayNowStatuses
{
  // Airwallex transfer statuses (payout.transfer.* events carry the same words)
  public static PayoutOutcome Map(string? status) =>
    status?.Trim().ToUpperInvariant() switch
    {
      "PAID" or "SETTLED" => PayoutOutcome.Paid,
      "FAILED" or "CANCELLED" or "REJECTED" or "RETURNED" or "APPROVAL_REJECTED" => PayoutOutcome.Failed,
      // IN_APPROVAL, SCHEDULED, PROCESSING, SENT, OVERDUE, CANCELLATION_REQUESTED, ...: not decided yet
      _ => PayoutOutcome.InFlight,
    };
}

public class PayNowPayoutClient(IPayNowPayoutGateway gateway)
{
  public const string RequestPrefix = "ssp_";

  // deterministic: same refund + attempt = same request id = at most ONE transfer at the gateway (7-day dedupe window)
  public static string RequestIdFor(string payoutKey, int attempt) => $"{RequestPrefix}{payoutKey}_{attempt}";

  // The refund id is recovered from a request id of ours (for webhooks); null for ids not minted by us
  public static (string PayoutKey, int Attempt)? Parse(string requestId)
  {
    if (!requestId.StartsWith(RequestPrefix, StringComparison.Ordinal))
      return null;
    var rest = requestId[RequestPrefix.Length..];
    var cut = rest.LastIndexOf('_');
    return cut > 0 && int.TryParse(rest[(cut + 1)..], out var n) ? (rest[..cut], n) : null;
  }

  public static Result<PayNowPayee> Payee(string? legalName, string? mobile)
  {
    var name = Normalise(legalName);
    if (name is null or { Length: < 2 or > 140 })
      return new PayoutRejectedException("The payee's full legal name is required");
    return PayNowMobile.Normalize(mobile) is { } m
      ? new PayNowPayee { LegalName = name, Mobile = m }
      : new PayoutRejectedException("A Singapore mobile number (8 digits starting 8 or 9) is required for PayNow");
  }

  private static string? Normalise(string? s) =>
    string.IsNullOrWhiteSpace(s) ? null : string.Join(' ', s.Split(' ', StringSplitOptions.RemoveEmptyEntries));

  // Idempotent: asks the gateway what exists for this request id FIRST. A definitive rejection fails with
  // PayoutRejectedException (nothing was created: the caller may fix the data and try again, or bump the attempt);
  // anything ambiguous also looks the request id up before giving up, and otherwise fails with the original error so
  // the caller retries the SAME attempt (same request id) later.
  public async Task<Result<PayNowPayoutResult>> Send(PayNowPayoutRequest r)
  {
    if (r.Amount <= 0m || decimal.Round(r.Amount, 2) != r.Amount)
      return new PayoutRejectedException("The payout amount must be positive with at most two decimals");
    if (string.IsNullOrWhiteSpace(r.PayoutKey) || r.Attempt < 1 || string.IsNullOrWhiteSpace(r.Reference))
      return new PayoutRejectedException("A payout key, attempt and reference are required");
    var requestId = RequestIdFor(r.PayoutKey, r.Attempt);

    var existing = await gateway.FindTransfer(requestId);
    if (existing.IsFailure())
      return existing.FailureOrDefault()!;
    if (existing.SuccessOrDefault() is { } already)
      return new PayNowPayoutResult { RequestId = requestId, BeneficiaryId = r.BeneficiaryId, Transfer = already };

    var beneficiary = r.BeneficiaryId;
    if (beneficiary is null)
    {
      var made = await gateway.CreateBeneficiary(r.Payee);
      if (made.IsFailure())
        return made.FailureOrDefault()!;
      beneficiary = made.SuccessOrDefault()!;
    }

    var created = await gateway.CreateTransfer(requestId, beneficiary, r.Amount, r.Reference, r.Remarks);
    if (created.IsSuccess())
      return new PayNowPayoutResult { RequestId = requestId, BeneficiaryId = beneficiary, Transfer = created.SuccessOrDefault()! };

    var failure = created.FailureOrDefault()!;
    if (failure is PayoutRejectedException)
      return failure;
    // ambiguous: did it land anyway?
    var seen = await gateway.FindTransfer(requestId);
    if (seen.IsSuccess() && seen.SuccessOrDefault() is { } landed)
      return new PayNowPayoutResult { RequestId = requestId, BeneficiaryId = beneficiary, Transfer = landed };
    return failure;
  }

  // The state of a payout: by transfer id when known, else by request id. The webhook and a periodic sweep both call
  // this, so the two can never disagree.
  public async Task<Result<PayNowTransfer?>> Status(string requestId, string? transferId) =>
    transferId is { Length: > 0 } ? await gateway.GetTransfer(transferId) : await gateway.FindTransfer(requestId);
}
