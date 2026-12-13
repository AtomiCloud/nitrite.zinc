using Domain.Booking;
using Domain.Timings;

namespace Domain.Invoice;

// Everything the partner-invoice engine needs for one calendar month, derived
// from zinc's own records so nobody has to assemble it by hand. The shape
// mirrors `MonthInput` in the invoices/ toolchain (calc.ts) field-for-field:
// that engine remains the authority on the arithmetic, this is purely the
// gathering step it used to depend on a human for.
//
// GRAIN: the invoice reports per DIRECTION (JB->Woodlands, Woodlands->JB),
// which is finer than the existing analysis endpoints report for anything
// except tickets/gross/ktmbCost. Every measure here is per-direction where
// the invoice prints it per-direction.
//
// BUCKETING: SGT calendar month, on the source event — payment CreatedAt,
// booking CompletedAt, gateway-fee TransactedAt, withdrawal CompletedAt.
// Matches the existing P&L endpoints exactly so the two reconcile.
//
// SNAPSHOT WARNING: booking status is mutated in place, so a month recomputed
// later will NOT match the invoice issued at the time (June: 2,713 tickets
// issued, 2,672 in Completed today — the rest were later refunded or
// terminated). See invoices/PROVENANCE.md. Callers that intend to issue a
// document must freeze this payload, not re-derive it.

// Which SGT month to gather. Single month rather than a range: the invoice is
// a monthly document and the period label, issue date and due date all derive
// from it.
public record InvoiceInputQuery
{
  // first day of the SGT month being invoiced
  public required DateOnly Month { get; init; }
}

// Direction as the invoice prints it. Mirrors the DB's Bookings."Direction"
// (1 = JToW, 2 = WToJ) rather than the domain TrainDirection enum (0 = JToW,
// 1 = WToJ) — the two disagree and the DB column is what we aggregate on.
public enum InvoiceDirection
{
  JbToWoodlands = 1,
  WoodlandsToJb = 2,
}

// One DB-side daily subtotal, sparse per source: each UNION ALL arm fills
// only its own measures and zeroes the rest. Keeping the SGT date and the
// direction until this pure boundary lets the calculator own month bucketing
// and the per-route fold while the repository keeps every source scan
// aggregated. Same shape of contract as PnlTerminalDailySum.
public record InvoiceInputDailySum
{
  public required DateOnly Date { get; init; }

  // 0 for measures that carry no direction (deposits, gateway fees,
  // withdrawals); 1/2 for booking-sourced measures
  public required int Direction { get; init; }

  // ---- money in (no direction) ----

  // captured payment amounts (Payments.Status = 'SUCCEEDED')
  public required decimal Deposits { get; init; }

  // gateway fees on accepting deposits (SourceType = Payment)
  public required decimal PaymentMethodFees { get; init; }

  // account-level gateway billings (SourceType = AccountFee)
  public required decimal GatewayFees { get; init; }

  // fees charged on refunds (SourceType = Refund), excluded from the invoice's
  // processing-fee base and reported separately
  public required decimal RefundFees { get; init; }

  // ---- completed bookings (per direction) ----

  public required int CompletedCount { get; init; }

  // the booking's REQUEST transaction amount only. Surcharges and discounts
  // are already baked in; the priority fee is NOT (it is its own ledger row)
  // and is reported separately below.
  public required decimal CompletedRevenue { get; init; }

  // boosts that were paid for
  public required int PriorityPaidCount { get; init; }

  public required decimal PriorityFee { get; init; }

  // boosts granted at no charge — earn nothing, shown for context (and they
  // drive the partner-recovery assumption)
  public required int PriorityFreeCount { get; init; }

  // ---- terminated bookings (per direction) ----

  public required int TerminatedCount { get; init; }

  // everything collected on bookings that terminated. The invoice keeps the
  // non-refunded share of this; the refund split is applied by the calculator
  // so the rate lives in exactly one place.
  public required decimal TerminatedCollected { get; init; }

  // ---- withdrawals (no direction) ----

  public required int WithdrawalCount { get; init; }

  public required decimal WithdrawalTotal { get; init; }

  // fee SnatcherSeal keeps on each completed withdrawal (user receives
  // Amount - Fee). Collected on the way OUT, so it carries no inbound gateway
  // fee — distinct from the wastedFee line.
  public required decimal WithdrawalFeeIncome { get; init; }

  public required int WithdrawalWithFeeCount { get; init; }

  // ---- KTMB card top-ups (no direction) ----
  //
  // Money moved onto the Airwallex issuing card to buy tickets with. Charged
  // in MYR, billed to us in SGD; the ratio of the two over the month IS the
  // rate the invoice converts fares at. A measured rate, not a quoted one.
  //
  // Kept as two separate sums rather than a rate: the blend has to be
  // sum-over-sum across the whole month, and averaging per-day rates would
  // weight a RM 500 day the same as a RM 10,000 one.
  public required decimal TopupMyr { get; init; }

  public required decimal TopupSgd { get; init; }

  // ---- measured KTMB fare (completed bookings, per direction) ----
  //
  // What tin actually paid KTMB, recorded per booking (Bookings.KtmbAmount).
  // Only MYR amounts count: the fare is quoted in ringgit and a row in any
  // other currency cannot be averaged with them. Defaulted rather than
  // required so every non-booking arm can leave them out.
  public int PricedCount { get; init; }

  public decimal PricedMyr { get; init; }
}

// Where a route's fare came from. Null on the route = no usable fare.
public static class InvoiceFareSource
{
  // a KtmbCosts row in force for the month, entered by the owner
  public const string Override = "override";

  // the average recorded per-ticket amount for the month
  public const string Measured = "measured";
}

// One route's figures as the invoice prints them.
public record InvoiceInputRoute
{
  // "jbw" / "wjb" — the invoice data files' route keys
  public required string Key { get; init; }

  public required InvoiceDirection Direction { get; init; }

  public required int Tickets { get; init; }

  public required decimal Revenue { get; init; }

  public required InvoiceInputTerminated Terminated { get; init; }

  public required InvoiceInputPriority Priority { get; init; }

  // RM per ticket the invoice prices this route at, for THIS month — see
  // InvoiceInputCalculator.ResolveFare for the precedence. Null = no usable
  // fare, which the caller must show as missing rather than price at zero.
  public decimal? KtmbFare { get; init; }

  // InvoiceFareSource.Override / .Measured, or null with KtmbFare
  public string? KtmbFareSource { get; init; }

  // the month's average recorded MYR amount per priced ticket, reported even
  // when it is not the fare used (override in force, low coverage, open
  // month) so the owner can compare; null when no ticket was priced
  public decimal? MeasuredFare { get; init; }

  // completed tickets with a recorded MYR KTMB amount
  public int PricedTickets { get; init; }

  // PricedTickets / Tickets in [0, 1]; null when the route sold nothing
  public decimal? PricedCoverage { get; init; }
}

public record InvoiceInputTerminated
{
  public required int Count { get; init; }

  // the share of collected money kept after refunding the rider
  public required decimal KeptRevenue { get; init; }
}

public record InvoiceInputPriority
{
  public required int Paid { get; init; }

  public required decimal Fee { get; init; }

  public required int Free { get; init; }
}

public record InvoiceInputWithdrawals
{
  public required int Count { get; init; }

  public required decimal Total { get; init; }

  public required decimal Income { get; init; }

  public required int WithFee { get; init; }
}

// The month's KTMB card funding, as a single blended pair.
//
// One day-bucketed row per top-up is deliberately NOT reported. The invoice
// prints a table of individual top-ups with their dates, but that table is
// presentation: the only figure the arithmetic uses is the ratio of the two
// totals. Reporting the pair keeps this endpoint's contract about what the
// engine needs, and a caller wanting the itemized table can read the ledger.
public record InvoiceInputTopups
{
  public required decimal Myr { get; init; }

  public required decimal Sgd { get; init; }
}

public record InvoiceInputFees
{
  // account-level Airwallex billings (SourceType = AccountFee)
  public required decimal Gateway { get; init; }

  // per-payment acceptance fees (SourceType = Payment)
  public required decimal PaymentMethod { get; init; }
}

// The gathered month. Deliberately NOT a computed invoice: no profit, no
// split, no rounding decisions. Those belong to the engine.
public record InvoiceInputRow
{
  // "MM-yyyy"
  public required string Month { get; init; }

  public required decimal GrossDeposits { get; init; }

  public required InvoiceInputFees Fees { get; init; }

  // fees charged on refunds — reported so the processing-fee base can exclude
  // them explicitly rather than silently
  public required decimal RefundFeesExcluded { get; init; }

  public required InvoiceInputRoute[] Routes { get; init; }

  public required InvoiceInputWithdrawals Withdrawals { get; init; }

  // The last figure that was still collected by hand. An admin downloaded the
  // Airwallex issuing ledger every month and transcribed the totals; with this
  // reported here, nothing about a month is hand-assembled.
  //
  // Zero is possible and means "no top-up posted in this month", which is a
  // real answer for a month invoiced before the issuing sweep existed. The
  // caller has to notice that and either back-enter the top-ups or say so —
  // it must not be read as an FX rate of zero.
  public required InvoiceInputTopups Topups { get; init; }
}

public static class InvoiceInputCalculator
{
  // Share of a terminated booking's collected amount refunded to the rider.
  // The remainder is kept as revenue. Verified against production June:
  // collected 856.00 / 848.00 by direction, kept 428.00 / 424.00 on the
  // issued invoice — exactly half. One named constant so the day this policy
  // changes there is a single place to change it.
  public const decimal TerminationRefundRate = 0.50m;

  // Route keys as the invoice data files spell them.
  public static string RouteKey(InvoiceDirection direction) =>
    direction switch
    {
      InvoiceDirection.JbToWoodlands => "jbw",
      InvoiceDirection.WoodlandsToJb => "wjb",
      _ => throw new ArgumentOutOfRangeException(nameof(direction)),
    };

  // SGT is a fixed UTC+8 (no DST), the same offset the gathering SQL buckets on
  private static readonly TimeSpan SgtOffset = TimeSpan.FromHours(8);

  // The last instant of the SGT calendar month, in UTC: the fare in force
  // then is what applied to the month's tickets. A change effective at
  // 00:00 SGT on the 1st of the NEXT month is excluded (EffectiveAt <= at).
  public static DateTime MonthEndUtc(DateOnly month) =>
    DateTime.SpecifyKind(
      new DateTime(month.Year, month.Month, 1).AddMonths(1).Subtract(SgtOffset).AddTicks(-1),
      DateTimeKind.Utc
    );

  public static TrainDirection TrainDirectionOf(InvoiceDirection direction) =>
    direction switch
    {
      InvoiceDirection.JbToWoodlands => TrainDirection.JToW,
      InvoiceDirection.WoodlandsToJb => TrainDirection.WToJ,
      _ => throw new ArgumentOutOfRangeException(nameof(direction)),
    };

  // Fold sparse daily rows into the one month requested. Routes are always
  // emitted for both directions, in a stable order, even when a direction
  // sold nothing that month — the invoice prints both lines and a missing
  // route would silently drop a section rather than show a zero.
  // Share of a route's completed tickets that must carry a recorded MYR KTMB
  // amount before their average is trusted as the month's fare. Below it the
  // unpriced tickets could be the expensive (or cheap) ones and the average
  // would misprice the whole route. Production Jun-Oct 2026 sits at ~100%
  // after the backfill; 99% tolerates the handful tin could not read back.
  public const decimal MeasuredFareMinCoverage = 0.99m;

  // Measured fares are rounded to cents, the precision every fare has been
  // quoted and issued at (17.50 / 16.05 / 16.15). The document prints the
  // fare at 2dp next to tickets x fare, so a full-precision average would
  // print a fare that does not multiply out to the KTMB total beside it.
  // MeasuredFare on the route is reported at the same precision.
  public const int MeasuredFareDecimals = 2;

  public static decimal? MeasuredFare(int pricedCount, decimal pricedMyr) =>
    pricedCount <= 0
      ? null
      : Math.Round(pricedMyr / pricedCount, MeasuredFareDecimals, MidpointRounding.AwayFromZero);

  public static decimal? Coverage(int pricedCount, int tickets) =>
    tickets <= 0 ? null : Math.Min(1m, (decimal)pricedCount / tickets);

  // The month is over in SGT: its last instant is in the past.
  public static bool IsClosed(DateOnly month, DateTime now) => MonthEndUtc(month) < now;

  // Fare precedence for one route of one month:
  //   1. a KtmbCosts row in force at the month's end — the owner's explicit
  //      override, any month;
  //   2. else, for a CLOSED month only, the measured average when coverage
  //      reaches MeasuredFareMinCoverage (an open month is still collecting
  //      tickets and never auto-prices);
  //   3. else none — the invoice blocks on it.
  public static (decimal? Fare, string? Source) ResolveFare(
    decimal? overrideFare,
    decimal? measuredFare,
    decimal? coverage,
    bool closed
  )
  {
    if (overrideFare is { } o)
      return (o, InvoiceFareSource.Override);
    if (closed && measuredFare is { } m && coverage is { } c && c >= MeasuredFareMinCoverage)
      return (m, InvoiceFareSource.Measured);
    return (null, null);
  }

  public static InvoiceInputRow Gather(
    IEnumerable<InvoiceInputDailySum> days,
    DateOnly month,
    IEnumerable<KtmbCostChange>? ktmbCosts = null,
    DateTime? now = null
  )
  {
    var costs = (ktmbCosts ?? []).ToArray();
    var fareAt = MonthEndUtc(month);
    var closed = IsClosed(month, now ?? DateTime.UtcNow);
    var inMonth = days.Where(d => d.Date.Year == month.Year && d.Date.Month == month.Month)
      .ToArray();

    var routes = new[] { InvoiceDirection.JbToWoodlands, InvoiceDirection.WoodlandsToJb }
      .Select(dir =>
      {
        var rows = inMonth.Where(d => d.Direction == (int)dir).ToArray();
        var collected = rows.Sum(d => d.TerminatedCollected);
        var tickets = rows.Sum(d => d.CompletedCount);
        var priced = rows.Sum(d => d.PricedCount);
        var measured = MeasuredFare(priced, rows.Sum(d => d.PricedMyr));
        var coverage = Coverage(priced, tickets);
        var (fare, source) = ResolveFare(
          KtmbCostSchedule.EffectiveChange(costs, TrainDirectionOf(dir), fareAt)?.Cost,
          measured,
          coverage,
          closed
        );
        return new InvoiceInputRoute
        {
          Key = RouteKey(dir),
          Direction = dir,
          Tickets = tickets,
          Revenue = rows.Sum(d => d.CompletedRevenue),
          Terminated = new InvoiceInputTerminated
          {
            Count = rows.Sum(d => d.TerminatedCount),
            KeptRevenue = collected * (1m - TerminationRefundRate),
          },
          Priority = new InvoiceInputPriority
          {
            Paid = rows.Sum(d => d.PriorityPaidCount),
            Fee = rows.Sum(d => d.PriorityFee),
            Free = rows.Sum(d => d.PriorityFreeCount),
          },
          KtmbFare = fare,
          KtmbFareSource = source,
          MeasuredFare = measured,
          PricedTickets = priced,
          PricedCoverage = coverage,
        };
      })
      .ToArray();

    return new InvoiceInputRow
    {
      Month = month.ToString("MM-yyyy"),
      GrossDeposits = inMonth.Sum(d => d.Deposits),
      Fees = new InvoiceInputFees
      {
        Gateway = inMonth.Sum(d => d.GatewayFees),
        PaymentMethod = inMonth.Sum(d => d.PaymentMethodFees),
      },
      RefundFeesExcluded = inMonth.Sum(d => d.RefundFees),
      Routes = routes,
      Withdrawals = new InvoiceInputWithdrawals
      {
        Count = inMonth.Sum(d => d.WithdrawalCount),
        Total = inMonth.Sum(d => d.WithdrawalTotal),
        Income = inMonth.Sum(d => d.WithdrawalFeeIncome),
        WithFee = inMonth.Sum(d => d.WithdrawalWithFeeCount),
      },
      Topups = new InvoiceInputTopups
      {
        Myr = inMonth.Sum(d => d.TopupMyr),
        Sgd = inMonth.Sum(d => d.TopupSgd),
      },
    };
  }
}

public interface IInvoiceInputRepository
{
  Task<CSharp_Result.Result<InvoiceInputRow>> Gather(InvoiceInputQuery query);
}
