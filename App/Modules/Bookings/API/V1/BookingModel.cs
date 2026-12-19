using System.Text.Json.Serialization;
using App.Modules.Discounts.API.V1;
using App.Modules.Users.API.V1;

namespace App.Modules.Bookings.API.V1;

public record SearchBookingQuery(
  string? Date,
  string? Direction,
  string? Status,
  string? Time,
  string? UserId,
  string? PassportNumber,
  string? PassengerName,
  int? StuckForMinutes,
  // true = only Completed bookings without a ticket file reference — the
  // ticket-repair worklist
  bool? MissingTicket,
  string? SortBy,
  int? Limit,
  int? Skip,
  // admin filters (multi-slot bookings): true = only bookings with several accepted times, false = only single-time ones
  bool? MultiSlot = null,
  // only the members of this party
  Guid? PartyId = null
);

public record BookingStatsQueryReq(string? After, string? Before);

// sales/revenue analysis range (dd-MM-yyyy, inclusive SGT dates; null =
// unbounded) — the admin Analysis page source. Estimate=true opts back into
// the legacy KtmbCosts-estimate fallback for bookings without an actual KTMB
// cost; absent/false (the default — the admin UI dropped its estimate input
// now that actuals are backfilled) costs those bookings at 0 (coverage stays
// visible via ktmbActualCoverage)
public record BookingAnalysisQueryReq(string? After, string? Before, bool? Estimate);

// travel-date demand range (dd-MM-yyyy, inclusive TRAVEL dates — not
// completion dates; null = unbounded) — the admin demand view source
public record BookingTravelAnalysisQueryReq(string? After, string? Before);

// travel-day profit range (dd-MM-yyyy, inclusive TRAVEL dates — not
// completion dates; null = unbounded) — the admin profit view source
public record BookingProfitAnalysisQueryReq(string? After, string? Before);

// monthly P&L range (dd-MM-yyyy, inclusive SGT source-event dates; null =
// unbounded)
public record BookingPnlAnalysisQueryReq(string? After, string? Before);

// terminal-event P&L range (dd-MM-yyyy, inclusive SGT source-event dates;
// null = unbounded)
public record BookingPnlTerminalQueryReq(string? After, string? Before);

// the boost ledger page (dd-MM-yyyy inclusive SGT dates; Limit default 50
// max 200, Skip offset)
public record BookingBoostQueryReq(string? After, string? Before, int? Limit, int? Skip);

// KTMB cost: queue a per-direction ticket-cost change; EffectiveAt omitted =
// immediate
public record SetKtmbCostReq(string Direction, decimal Cost, DateTime? EffectiveAt);

// the optional actual-cost capture on POST complete/{id}: what tin actually
// paid KTMB for the ticket — both form fields together or neither (old tin
// clients send neither; the backfill records it after the fact)
public record CompleteKtmbCostReq(decimal? KtmbAmount, string? KtmbCurrency);

// record the actual KTMB-paid cost of a Completed booking after the fact
// (the tin backfill); idempotent — already-recorded values win
public record SetBookingKtmbCostReq(decimal Amount, string Currency);

public record BookingKtmbCostRes(Guid Id, decimal Amount, string Currency);

// capture the actual KTMB termination refund (tin's terminator sends KTMB's
// GetRefundPolicy amount; the backfill records it for history) — PINNED wire
// shape with the parallel tin PR: refundAmount >= 0, refundCurrency 3-8
// chars.
// Upsert: a repeat call overwrites
public record SetBookingKtmbRefundReq(decimal RefundAmount, string RefundCurrency);

public record BookingKtmbRefundRes(Guid Id, decimal RefundAmount, string RefundCurrency);

// tin's terminator: KTMB confirmed the cancellation. AttemptId = the terminator's own run id (1-64 of [A-Za-z0-9_-]),
// kept as the audit proof of which confirmation made a card refund payable
public record KtmbCancellationConfirmedReq(string AttemptId);

public record RecoveryExpireReq(IReadOnlyList<Guid>? Exclude);

// Returned only to the caller that just acquired the single-use pay grant.
public record BookingPayGrantRes(
  [property: JsonPropertyName("payStartedAt")] DateTimeOffset PayStartedAt,
  [property: JsonPropertyName("attemptId")] Guid AttemptId,
  [property: JsonPropertyName("payToken")] Guid PayToken
);

public record KtmbCancellationConfirmedRes(Guid Id, string? RefundStatus);

// the tin backfill worklist page: Limit/Skip paging, oldest CompletedAt
// first; Status picks the worklist (2 = Completed, the default; 5 =
// Terminated for terminated-then-refunded history)
public record KtmbCostMissingQuery(int? Limit, int? Skip, int? Status);

// the tin refund-backfill worklist page: Limit/Skip paging, oldest
// CompletedAt first
public record KtmbRefundMissingQuery(int? Limit, int? Skip);

// one worklist row: a booking with KTMB identifiers but no actual paid
// amount (or no captured KTMB refund) recorded yet
public record KtmbCostMissingRes(Guid Id, string BookingNo, string TicketNo, DateTime CompletedAt);

// KTMB FX: queue an MYR -> SGD rate change (SGD per 1 MYR); EffectiveAt
// omitted = immediate
public record SetKtmbFxRateReq(decimal Rate, DateTime? EffectiveAt);

// one rate row on the wire — argon's hand-added contract shape, exactly
// { rate, effectiveAt, createdAt }
public record KtmbFxRateRowRes(decimal Rate, DateTime EffectiveAt, DateTime CreatedAt);

// the row in effect right now (null before any row) + every entered row,
// most recent first — argon's { current, recent } contract shape
public record KtmbFxRateRes(KtmbFxRateRowRes? Current, IEnumerable<KtmbFxRateRowRes> Recent);

public record ReserveBookingQuery(string Date, string Direction, string Time);

public record BookingCountQuery(string Date, string Direction);

// REQ
public record BookingPassengerReq(
  string FullName,
  string Gender,
  string PassportExpiry,
  string PassportNumber
);

public record CreateBookingReq(
  string Date,
  string Time,
  string Direction,
  BookingPassengerReq Passenger,
  // Canonical quote returned by Cost/summary. Purchase rejects atomically if
  // pricing changed after the customer opened confirmation. Optional for one
  // release: old (raichu) argon clients don't send the quote yet — tighten to
  // required after raichu argon ships it.
  string? ExpectedCost,
  // "wallet" (default) or "card" (CARD-V1): a card booking charges the user's saved
  // card only when a seat is secured; nothing is charged at booking time
  string? PaymentMethod = null
);

public record UpdateBookingReq(
  string Date,
  string Time,
  string Direction,
  BookingPassengerReq Passenger
);

// RESP
public record BookingPassengerRes(
  string FullName,
  string Gender,
  string PassportExpiry,
  string PassportNumber
);

public record BookingPrincipalRes(
  Guid Id,
  string UserId,
  string Date,
  string Time,
  string Direction,
  BookingPassengerRes Passenger,
  DateTime CreatedAt,
  DateTime? CompletedAt,
  string? TicketLink,
  string? TicketNo,
  string? BookingNo,
  string Status,
  bool Priority,
  // times this booking was recycled from Recovering back to Pending
  int RecoveryRetries,
  // when the booking was first parked in Recovering (its first
  // duplicate-passport rejection) — the recovery window's start; null if never
  DateTime? FirstRecoveringAt,
  // "wallet", "card" or "paynow"
  string PaymentMethod = "wallet",
  // card booking, buying response only: pass it back on machine/complete (form field attemptId)
  Guid? PaymentAttemptId = null,
  // machine read only: the current attempt is still authorising / unknown
  bool? PaymentAttemptUncertain = null,
  // machine read only, while uncertain: when that attempt began (UTC)
  DateTime? PaymentAttemptUncertainAt = null,
  // Customer-facing payment summary (else all null). Set on the booking list and the single read; null elsewhere.
  // Card: Authorized | Captured | CaptureFailed | Voided, or null when nothing is held / taken.
  // PayNow: AwaitingPayment (the order's QR is not paid yet) | Paid.
  string? PaymentState = null,
  // SGD held (Authorized, Voided, CaptureFailed) or taken (Captured) on the card
  decimal? PaymentAmount = null,
  // the card actually charged / held (not the user's current card)
  string? CardBrand = null,
  string? CardLast4 = null,
  // None | Pending | Settled | Failed; null for a wallet booking (PayNow: the refund by PayNow transfer)
  string? RefundState = null,
  decimal? RefundAmount = null,
  // Multi-slot / party bookings ONLY (every property below is OMITTED from the JSON of an ordinary booking):
  // the customer's requested times in their order
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? SlotOptions = null,
  // the passengers of one submit that must travel on the same train
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? PartyId = null,
  // the times the booking accepts right now (the party pin, else SlotOptions, else Time)
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? AcceptedTimes = null,
  // when tin's pay-fence write was granted for the current attempt; set = never re-opened for another train
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTime? PayStartedAt = null,
  // the party's pinned train, while pinned (the other members can only take this time; list the members with ?partyId=)
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PartyPinnedTime = null,
  // the latest REQUESTED departure: when an unfilled booking ends (never the pin)
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DeadlineTime = null,
  // set by the fence sweep once the latest requested departure passed: the pay fence no longer holds the passenger
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTime? FenceResolvedAt = null
);

public record BookingRes(BookingPrincipalRes Principal, UserPrincipalRes User,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<Guid>? PartyMembers = null);

// TicketsNeeded = Priority + Normal (kept as the total for old argon
// clients; new argon reads the split for the /schedules queue badges)
public record BookingCountRes(
  string Date,
  string Time,
  string Direction,
  int TicketsNeeded,
  int Priority,
  int Normal
);

// total rows matching a search, ignoring Limit/Skip — for real page numbers
public record SearchCountRes(int Total);

// Position/Total (and the PriorityTotal/NormalTotal split of Total) null when
// the booking is no longer queued; Position is 1-based (1 = next to be bought)
public record BookingQueuePositionRes(
  string Status,
  int? Position,
  int? Total,
  int? PriorityTotal,
  int? NormalTotal,
  // multi-slot / party bookings only (omitted otherwise): the place in each accepted time's queue
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<BookingQueueSlotRes>? Slots = null
);

public record BookingQueueSlotRes(string Time, int Position, int Total);

// GET machine/capabilities: tin turns slot-aware mode on only while both are true
public record BookingCapabilitiesRes(bool MultiSlot, bool PayFence);

// ticket reference health: HasRef = the booking carries a ticket key,
// RefValid = that key resolves to a real object in block storage
public record BookingTicketHealthRes(bool HasRef, bool RefValid);

// Sales/revenue analysis. Revenue figures are GROSS; costs are what leaves
// SnatcherSeal's pocket: KtmbCost (admin-configured effective-dated ticket
// cost; 0 for every row when never configured) and Airwallex's own gateway
// fees (synced after the fact — see GatewayFeesRes.Coverage). Rows bucket
// completed bookings by the SGT calendar date of CompletedAt (same
// wall-clock convention as booking_stats), direction and departure time;
// GrossRevenue = the booking cost collected at completion.
public record BookingAnalysisRowRes(
  string Date,
  string Direction,
  string Time,
  int TicketsCompleted,
  decimal GrossRevenue,
  decimal KtmbCost
);

// one travel-demand row — argon's hand-added contract shape, exactly
// { date, direction, quarterStartHour, tickets }: completed tickets
// travelling on this dd-MM-yyyy date, in this direction, departing within
// the 6-hour bucket starting at QuarterStartHour (0, 6, 12 or 18); only
// buckets with tickets > 0 are returned
public record BookingTravelAnalysisRowRes(
  string Date,
  string Direction,
  int QuarterStartHour,
  int Tickets
);

// one travel-day profit row — argon's contract shape, exactly { date,
// quarterStartHour, tickets, revenue, cost, withActualCost }: completed
// bookings travelling on this dd-MM-yyyy date departing within the 6-hour
// bucket starting at QuarterStartHour (0, 6, 12 or 18), BOTH directions
// combined. Revenue = what customers paid (SGD); Cost = the ACTUAL KTMB
// amounts in SGD (no estimate fallback — bookings without one contribute 0);
// WithActualCost = how many of the block's bookings carry an actual, so the
// client can show coverage and compute profit = revenue − cost itself. Only
// blocks with tickets > 0 are returned.
public record BookingProfitAnalysisRowRes(
  string Date,
  int QuarterStartHour,
  int Tickets,
  decimal Revenue,
  decimal Cost,
  int WithActualCost
);

// Monthly P&L wire contract. WithdrawalTotal is the gross wallet debit (the
// user's payout is Amount - Fee); the client derives cash and earned nets.
public record BookingPnlAnalysisRowRes(
  string Month,
  decimal Deposits,
  int WithdrawalCount,
  decimal WithdrawalTotal,
  decimal WithdrawalFeeIncome,
  decimal GatewayFees,
  decimal TicketRevenue,
  decimal KtmbCost
);

// Terminal-event P&L wire contract (PINNED — argon builds its P&L view
// against these exact names/shapes). The client computes all profits:
// completedProfit  = collected − ktmbCost − gwRate×collected
// terminatedProfit = kept − ktmbCostNet − gwRate×kept
// withdrawalProfit = feeIncome − gwRate×gross − payoutFees
// contribution     = the three summed
// ebitda           = contribution − infrastructure.amount
// WithActual < Count means KtmbCost is UNDERSTATED: it sums actual captured
// KTMB costs only and contributes 0 for bookings that have none, so an
// uncosted month reports a near-zero ticket cost and an inflated
// completedProfit rather than an error. Clients must surface the shortfall
// (mirrors WithExactRefund on Terminated below).
public record BookingPnlTerminalCompletedRes(
  int Count,
  decimal Collected,
  decimal KtmbCost,
  int WithActual
);

// Kept is straight from the ledger (collected − refunded-to-wallet);
// WithExactRefund < Count means KtmbCostNet is partly estimated
public record BookingPnlTerminalTerminatedRes(
  int Count,
  decimal Kept,
  decimal KtmbCostNet,
  int WithExactRefund
);

// Gross is the gross wallet debit (the user receives Gross - FeeIncome)
public record BookingPnlTerminalWithdrawalsRes(
  int Count,
  decimal Gross,
  decimal FeeIncome,
  decimal PayoutFees
);

// The fixed monthly operating cost for the covered days of the month (see
// InfrastructureSchedule). Amount is what EBITDA subtracts; Days of
// DaysInMonth says whether a range edge prorated it; Source is "settings",
// "assumed" (a day before the first InvoiceSettings row, charged at the
// earliest row) or "none" (never configured — charged 0).
public record BookingPnlTerminalInfrastructureRes(
  decimal Amount,
  int Days,
  int DaysInMonth,
  string Source
);

public record BookingPnlTerminalRowRes(
  string Month,
  decimal Deposits,
  decimal PaymentFees,
  decimal GwRate,
  BookingPnlTerminalCompletedRes Completed,
  BookingPnlTerminalTerminatedRes Terminated,
  BookingPnlTerminalWithdrawalsRes Withdrawals,
  BookingPnlTerminalInfrastructureRes Infrastructure
);

public record DepositSummaryRes(int Count, decimal Captured);

// Priority is NET (charges minus refunds); Termination = collected cost of
// terminated bookings minus what was refunded
public record InternalFeesRes(
  decimal Deposit,
  decimal Withdrawal,
  decimal Priority,
  decimal Termination
);

// gateway-fee sync coverage over the range's captured intents — fees post
// with delay, so PaymentsWithFee < PaymentsTotal means "sync again later"
public record GatewayFeeCoverageRes(int PaymentsWithFee, int PaymentsTotal);

// actual-KTMB-cost capture coverage over the range's completed bookings —
// tin records/backfills with delay, so WithActual < Total means estimates
// still cost part of the range
public record KtmbActualCoverageRes(int WithActual, int Total);

// Airwallex's own fees: Payments = fees on captured intents (money in),
// Payouts = fees on transfers + card refunds (money out)
public record GatewayFeesRes(decimal Payments, decimal Payouts, GatewayFeeCoverageRes Coverage);

// per-direction slice of the completed rows
public record DirectionBreakdownRes(
  string Direction,
  int Tickets,
  decimal Gross,
  decimal KtmbCost
);

// One SGT calendar month ("MM-yyyy").
// NET = Gross − KtmbCost − GatewayPaymentFees − GatewayPayoutFees.
// InternalFees (deposit + withdrawal + net priority) is SnatcherSeal's own
// fee revenue that month — context only, never subtracted.
public record MonthlyAnalysisRes(
  string Month,
  decimal Gross,
  decimal KtmbCost,
  decimal GatewayPaymentFees,
  decimal GatewayPayoutFees,
  decimal InternalFees,
  decimal Net,
  IEnumerable<DirectionBreakdownRes> ByDirection
);

// one pricing component's aggregate: kind = "policy" (signed delta) |
// "discount" (negative) | "priorityFee" (positive) — ranks which components
// make or lose money over the range
public record PriceComponentRes(string Kind, string Name, int TimesApplied, decimal TotalDelta);

// breakdown persistence started with the release that added it — completed
// bookings without a stored breakdown are excluded from Components
public record ComponentsCoverageRes(int WithBreakdown, int Total);

public record BookingAnalysisSummaryRes(
  int TotalTickets,
  decimal TotalGross,
  decimal TotalKtmbCost,
  DepositSummaryRes Deposits,
  InternalFeesRes InternalFees,
  GatewayFeesRes GatewayFees,
  // serializes as "ktmbActualCoverage" — argon's hand-added contract name
  KtmbActualCoverageRes KtmbActualCoverage,
  IEnumerable<DirectionBreakdownRes> ByDirection
);

public record BookingAnalysisRes(
  IEnumerable<BookingAnalysisRowRes> Rows,
  BookingAnalysisSummaryRes Summary,
  IEnumerable<MonthlyAnalysisRes> Monthly,
  IEnumerable<PriceComponentRes> Components,
  ComponentsCoverageRes ComponentsCoverage
);

// one boost-ledger row: Fee null = the boost was free; BoostedAt falls back
// to the booking's CreatedAt for boosts predating the PrioritizedAt stamp;
// GrantedBy = the admin's sub when an admin boosted someone else's booking
// (stamped from this release onward, null before and for self-boosts)
public record BookingBoostRes(
  Guid BookingId,
  string UserId,
  string UserIdentity,
  string Date,
  string Time,
  string Direction,
  decimal? Fee,
  bool Free,
  DateTime BoostedAt,
  string? GrantedBy
);

public record BookingBoostPageRes(int Total, IEnumerable<BookingBoostRes> Items);

// KTMB ticket cost: the current per-direction cost + queued future changes
public record KtmbCostChangeRes(
  Guid Id,
  string Direction,
  decimal Cost,
  DateTime EffectiveAt,
  DateTime CreatedAt
);

public record KtmbCostRes(
  // direction name -> current effective cost (0 when never configured)
  Dictionary<string, decimal> Current,
  IEnumerable<KtmbCostChangeRes> Upcoming
);

public record BookingStatRes(
  string DayOfWeek,
  string Time,
  string Direction,
  string Bucket,
  bool Priority,
  string DemandBucket,
  string? DeliveryBucket,
  int Total,
  int Completed,
  int Refunded,
  int Cancelled,
  int Terminated,
  int Other
);

// Priority queue

// REQ: replace the priority settings (insert-only latest, like Cost). THE
// unified system — one ordered policy list, first matching rule decides;
// an empty list means nobody may prioritize.
public record SetPrioritySettingsReq(List<PriorityPolicyReq> Policies);

// One rule. Conditions (unset = wildcard): Target (discount-target shape),
// SGT wall-clock window (HH:mm:ss, may wrap midnight, both bounds or
// neither), hours-to-departure interval [Min, Max). Decision for Allow
// rules: FeeKind "Flat" (SGD) or "Percent" (of the booking's charged ticket
// amount) with FeeValue (0 = free), and an optional per-timeslot SlotCap.
public record PriorityPolicyReq(
  string Name,
  bool Allow,
  DiscountTargetReq? Target = null,
  string? WindowStartSgt = null,
  string? WindowEndSgt = null,
  decimal? MinHoursToDeparture = null,
  decimal? MaxHoursToDeparture = null,
  string FeeKind = "Flat",
  decimal FeeValue = 0,
  int? SlotCap = null
);

// RESP
public record PrioritySettingsRes(List<PriorityPolicyRes> Policies);

public record PriorityPolicyRes(
  string Name,
  bool Allow,
  DiscountTargetRes? Target,
  string? WindowStartSgt,
  string? WindowEndSgt,
  decimal? MinHoursToDeparture,
  decimal? MaxHoursToDeparture,
  string FeeKind,
  decimal FeeValue,
  int? SlotCap
);

public record PriorityAccessRes(string UserId, DateTime CreatedAt);

// QUERY: optional slot context for the generic eligibility check — the
// purchase page knows the timeslot about to be bought before any booking
// exists. All three together (hour-bounded policies + slot cap apply) or
// none (the old any-timeslot answer); formats match the Reserve route
// (WToJ|JToW, dd-MM-yyyy, HH:mm:ss).
public record PriorityEligibilityQuery(
  string? Direction = null,
  string? Date = null,
  string? Time = null
);

// may the calling user prioritize right now, at what fee (null when a
// percent fee cannot be computed without a booking in scope), and free for
// them (Free => Fee is 0). SlotCap/SlotsLeft only when the matched rule caps
// the timeslot (SlotsLeft needs a booking or slot in scope). PolicyName =
// the rule that decided.
public record PriorityEligibilityRes(
  bool Eligible,
  decimal? Fee,
  bool Free,
  int? SlotCap = null,
  int? SlotsLeft = null,
  string? PolicyName = null
);

// admin "check our KTMB account" — the latest request and tin's answer.
// Status: Pending | Found | NotFound | Departed | Error. ClaimedBySelf =
// the Completed booking recording this KTMB booking number is this booking.
public record BookingKtmbCheckRes(
  Guid Id,
  Guid BookingId,
  string Status,
  DateTime RequestedAt,
  string? RequestedBy,
  DateTime? CheckedAt,
  string? KtmbBookingNo,
  string? KtmbTicketNo,
  Guid? ClaimedByBookingId,
  bool ClaimedBySelf,
  string? Error
);

// tin's answer to a KTMB check (Status any of the non-Pending values)
public record BookingKtmbCheckResultReq(
  string Status,
  string? KtmbBookingNo,
  string? KtmbTicketNo,
  Guid? ClaimedByBookingId,
  string? Error
);
