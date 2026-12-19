using System.Globalization;
using FluentValidation;
using App.Utility;

namespace App.Modules.Invoices.API.V1;

public class InvoiceInputQueryReqValidator : AbstractValidator<InvoiceInputQueryReq>
{
  public InvoiceInputQueryReqValidator()
  {
    this.RuleFor(x => x.Month)
      .NotEmpty()
      .Must(x =>
        DateOnly.TryParseExact(
          x,
          InvoiceMapper.MonthFormat,
          CultureInfo.InvariantCulture,
          DateTimeStyles.None,
          out _
        )
      )
      .WithMessage($"Month must be in the format of {InvoiceMapper.MonthFormat}");
  }
}

// Bounds on the agreed terms. These are guard rails against a typo, not
// business rules — the numbers themselves are the partners' agreement.
public class SetInvoiceSettingsReqValidator : AbstractValidator<SetInvoiceSettingsReq>
{
  public SetInvoiceSettingsReqValidator()
  {
    // 100% would pay out every cent of profit; above it we would pay out more
    // than we made. Both are almost certainly a fat finger, so the ceiling is
    // the full pool.
    this.RuleFor(x => x.MarketingSharePct).InclusiveBetween(0m, 100m);

    // costs and recovery rates are never negative — a negative infrastructure
    // charge would silently inflate profit
    this.RuleFor(x => x.Infrastructure).GreaterThanOrEqualTo(0m);
    this.RuleFor(x => x.RecoveryPerBoost).GreaterThanOrEqualTo(0m);
    this.RuleFor(x => x.RecoveryPerTicket).GreaterThanOrEqualTo(0m);
    // agreed SGD terms are typed money: whole cents (the share stays a free-form percentage)
    this.RuleFor(x => x.Infrastructure).WholeCents();
    this.RuleFor(x => x.RecoveryPerBoost).WholeCents();
    this.RuleFor(x => x.RecoveryPerTicket).WholeCents();
  }
}

public class SetInvoicePartnerReqValidator : AbstractValidator<SetInvoicePartnerReq>
{
  public SetInvoicePartnerReqValidator()
  {
    // the suffix is the partner's identity across rows AND the letter on the
    // invoice reference (BB-2026-0801-C), so it has to be short and present
    this.RuleFor(x => x.Suffix).NotEmpty().MaximumLength(8);
    this.RuleFor(x => x.Name).NotEmpty().MaximumLength(128);

    this.RuleFor(x => x.RoundingPreference)
      .Must(x =>
        string.Equals(x, InvoiceMapper.RoundUp, StringComparison.OrdinalIgnoreCase)
        || string.Equals(x, InvoiceMapper.RoundDown, StringComparison.OrdinalIgnoreCase)
      )
      .WithMessage(
        $"RoundingPreference must be '{InvoiceMapper.RoundUp}' or '{InvoiceMapper.RoundDown}'"
      );

    this.RuleFor(x => x.Position).GreaterThanOrEqualTo(0);
  }
}

// Structural guard rails on a previewed month. Deliberately NOT a
// plausibility check on the money: the operator is allowed to preview a
// loss-making month, a month with a huge correction, or a deliberately odd
// what-if. What is rejected is a payload the engine cannot make sense of —
// a route with no key, a partner with no suffix, a share above 100%.
public class PreviewInvoiceReqValidator : AbstractValidator<PreviewInvoiceReq>
{
  public PreviewInvoiceReqValidator()
  {
    this.RuleFor(x => x.Period).NotNull();
    this.RuleFor(x => x.Fees).NotNull();
    this.RuleFor(x => x.Withdrawals).NotNull();
    this.RuleFor(x => x.Priority).NotNull();
    this.RuleFor(x => x.Surcharge).NotNull();
    this.RuleFor(x => x.WithdrawalFee).NotNull();
    this.RuleFor(x => x.Promotional).NotNull();
    this.RuleFor(x => x.Duplicates).NotNull();

    this.RuleFor(x => x.MarketingSharePct).InclusiveBetween(0m, 100m);

    // An invoice with no route prints nothing and divides by zero ticket
    // count. The engine guards it, but a caller that sent this meant something
    // else.
    this.RuleFor(x => x.Routes).NotEmpty();
    this.RuleForEach(x => x.Routes)
      .ChildRules(rt =>
      {
        rt.RuleFor(x => x.Key).NotEmpty();
        // Negative tickets are not a what-if, they are a bug upstream.
        rt.RuleFor(x => x.Tickets).GreaterThanOrEqualTo(0);
        rt.RuleFor(x => x.FareRm).GreaterThanOrEqualTo(0m);
        rt.RuleFor(x => x.Terminated).NotNull();
      });

    // No partners means nobody to pay. The engine returns an empty share list
    // rather than throwing, but as a request it is meaningless.
    this.RuleFor(x => x.Partners).NotEmpty();
    this.RuleForEach(x => x.Partners)
      .ChildRules(p =>
      {
        p.RuleFor(x => x.Suffix).NotEmpty().MaximumLength(8);
        p.RuleFor(x => x.Name).NotEmpty().MaximumLength(128);
        p.RuleFor(x => x.RoundingPreference)
          .Must(x =>
            string.Equals(x, InvoiceMapper.RoundUp, StringComparison.OrdinalIgnoreCase)
            || string.Equals(x, InvoiceMapper.RoundDown, StringComparison.OrdinalIgnoreCase)
          )
          .WithMessage(
            $"RoundingPreference must be '{InvoiceMapper.RoundUp}' or '{InvoiceMapper.RoundDown}'"
          );
      });

    // Two partners cannot share one suffix — the allocation keys on it and the
    // invoice reference letter would collide.
    this.RuleFor(x => x.Partners)
      .Must(ps =>
        ps.Select(p => p.Suffix)
          .Distinct(StringComparer.OrdinalIgnoreCase)
          .Count() == ps.Length
      )
      .WithMessage("Partner suffixes must be unique")
      .When(x => x.Partners is { Length: > 0 });

    // Coverage below 100% means the surcharge figures are understated, which
    // is reported. Coverage ABOVE 100% is impossible and would print a
    // nonsense percentage.
    // Every rule below reaches INTO Surcharge, so each is gated on it being
    // present. FluentValidation does not stop at a failed NotNull — without
    // the gate a null payload dereferences instead of returning 400.
    this.RuleFor(x => x.Surcharge.Coverage.WithBreakdown)
      .GreaterThanOrEqualTo(0)
      .When(x => x.Surcharge?.Coverage is not null);
    this.RuleFor(x => x.Surcharge.Coverage.Total)
      .GreaterThanOrEqualTo(0)
      .When(x => x.Surcharge?.Coverage is not null);
    this.RuleFor(x => x.Surcharge)
      .Must(s => s.Coverage.WithBreakdown <= s.Coverage.Total)
      .WithMessage("Surcharge coverage cannot exceed the total")
      .When(x => x.Surcharge?.Coverage is not null);

    // Written as a Must over the whole dictionary rather than RuleForEach over
    // `PerRoute.Values.SelectMany(...)`: FluentValidation infers the reported
    // property name from the expression, and a SelectMany projection is not a
    // property, so that form throws InvalidOperationException at validation
    // time — for EVERY request, valid or not.
    this.RuleFor(x => x.Surcharge)
      .Must(s =>
        s.PerRoute.Values.SelectMany(v => v ?? []).All(l => IsKnownPriceLineKind(l.Kind))
      )
      .WithMessage(
        $"Price line kind must be '{InvoiceMapper.LinePolicy}' or '{InvoiceMapper.LineDiscount}'"
      )
      .When(x => x.Surcharge?.PerRoute is not null);

    // The recovery is an advance against the partner's share. A negative rate
    // would pay them MORE for money they collected outside the system.
    this.RuleFor(x => x.PartnerRecovery!.FreeBoosts)
      .GreaterThanOrEqualTo(0)
      .When(x => x.PartnerRecovery is not null);
    this.RuleFor(x => x.PartnerRecovery!.Tickets)
      .GreaterThanOrEqualTo(0)
      .When(x => x.PartnerRecovery is not null);
    this.RuleFor(x => x.PartnerRecovery!.PerBoost)
      .GreaterThanOrEqualTo(0m)
      .When(x => x.PartnerRecovery is not null);
    this.RuleFor(x => x.PartnerRecovery!.PerTicket)
      .GreaterThanOrEqualTo(0m)
      .When(x => x.PartnerRecovery is not null);

    // A pinned rate only exists to reproduce an issued document; outside 0-100
    // it is a typo.
    this.RuleFor(x => x.FeeRateOverride!.Value)
      .InclusiveBetween(0m, 100m)
      .When(x => x.FeeRateOverride is not null);
  }

  private static bool IsKnownPriceLineKind(string kind) =>
    string.Equals(kind, InvoiceMapper.LinePolicy, StringComparison.OrdinalIgnoreCase)
    || string.Equals(kind, InvoiceMapper.LineDiscount, StringComparison.OrdinalIgnoreCase);
}

public class SaveInvoiceDraftReqValidator : AbstractValidator<SaveInvoiceDraftReq>
{
  public SaveInvoiceDraftReqValidator()
  {
    // Every date is parsed with ParseExact downstream, so an unparseable one
    // would throw out of the mapper instead of returning 400. These rules are
    // what make that impossible.
    this.RuleFor(x => x.PeriodMonth).NotEmpty().Must(BeADate).WithMessage(DateMessage);
    this.RuleFor(x => x.IssueDate).NotEmpty().Must(BeADate).WithMessage(DateMessage);
    this.RuleFor(x => x.DueDate).NotEmpty().Must(BeADate).WithMessage(DateMessage);

    // A due date before the issue date is a typo every time, and it prints on
    // the document the partner reads.
    this.RuleFor(x => x)
      .Must(r => InvoiceMapper.ToDate(r.DueDate) >= InvoiceMapper.ToDate(r.IssueDate))
      .WithMessage("DueDate cannot be before IssueDate")
      .When(x => BeADate(x.IssueDate) && BeADate(x.DueDate));

    this.RuleFor(x => x.Seq).NotEmpty().MaximumLength(16);

    // Not constrained to the known values: ToTicketBasis falls back to
    // StatusToday, which is how July and August were actually produced, so an
    // unrecognized basis is recorded honestly rather than refused.
    this.RuleFor(x => x.TicketBasis).NotEmpty().MaximumLength(32);

    this.RuleFor(x => x.Inputs).NotNull().SetValidator(new PreviewInvoiceReqValidator()!);
  }

  private const string DateMessage = "Date must be dd-MM-yyyy";

  private static bool BeADate(string s) =>
    DateOnly.TryParseExact(
      s,
      InvoiceMapper.DateFormat,
      CultureInfo.InvariantCulture,
      DateTimeStyles.None,
      out _
    );
}

public class VoidInvoiceReqValidator : AbstractValidator<VoidInvoiceReq>
{
  public VoidInvoiceReqValidator()
  {
    // Required, and required to say something. "there is a void invoice for
    // August and nobody remembers why" is the failure this prevents, and a
    // one-character reason prevents it no better than none.
    this.RuleFor(x => x.Reason).NotEmpty().MinimumLength(3).MaximumLength(512);
  }
}

public class TranscribeInvoiceReqValidator : AbstractValidator<TranscribeInvoiceReq>
{
  public TranscribeInvoiceReqValidator()
  {
    this.RuleFor(x => x.PeriodMonth).NotEmpty().Must(BeADate).WithMessage(DateMessage);
    this.RuleFor(x => x.IssueDate).NotEmpty().Must(BeADate).WithMessage(DateMessage);
    this.RuleFor(x => x.DueDate).NotEmpty().Must(BeADate).WithMessage(DateMessage);

    this.RuleFor(x => x)
      .Must(r => InvoiceMapper.ToDate(r.DueDate) >= InvoiceMapper.ToDate(r.IssueDate))
      .WithMessage("DueDate cannot be before IssueDate")
      .When(x => BeADate(x.IssueDate) && BeADate(x.DueDate));

    this.RuleFor(x => x.Seq).NotEmpty().MaximumLength(16);

    // A future IssuedAt is the giveaway for a caller that meant to issue a new
    // invoice and reached for the wrong endpoint. This path exists only to
    // record something that already went out.
    this.RuleFor(x => x.IssuedAt)
      .Must(t => t <= DateTime.UtcNow.AddDays(1))
      .WithMessage("IssuedAt cannot be in the future — this records an invoice already sent");

    this.RuleFor(x => x.Inputs).NotNull().SetValidator(new PreviewInvoiceReqValidator()!);

    this.RuleFor(x => x.Attest).NotNull();

    // Not RuleForEach over the dictionary: FluentValidation cannot infer a
    // property name from a projection, and the resulting InvalidOperationException
    // would throw on every request rather than return 400. Whole-object Must
    // with an explicit message is the form that works here.
    this.RuleFor(x => x.Attest)
      .Must(a => a.Amounts.Count > 0)
      .WithMessage("Attest.Amounts must name at least one partner and what they were paid")
      .When(x => x.Attest is not null);

    this.RuleFor(x => x.Attest)
      .Must(a => a.Amounts.Keys.All(k => !string.IsNullOrWhiteSpace(k)))
      .WithMessage("Attest.Amounts keys must be partner suffixes")
      .When(x => x.Attest is not null);

    // Zero tickets is a legitimate what-if for a preview, but not for a month
    // somebody was actually invoiced for.
    this.RuleFor(x => x.Attest)
      .Must(a => a.Tickets > 0)
      .WithMessage("Attest.Tickets must be positive on an invoice that was issued")
      .When(x => x.Attest is not null);
  }

  private const string DateMessage = "Date must be dd-MM-yyyy";

  private static bool BeADate(string s) =>
    DateOnly.TryParseExact(
      s,
      InvoiceMapper.DateFormat,
      CultureInfo.InvariantCulture,
      DateTimeStyles.None,
      out _
    );
}
