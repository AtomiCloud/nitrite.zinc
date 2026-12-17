using FluentValidation;

namespace App.Modules.Pii.API.V1;

public class RevealPiiReqValidator : AbstractValidator<RevealPiiReq>
{
  public RevealPiiReqValidator()
  {
    this.RuleFor(x => x.Username)
      .NotNull()
      .Must(x => !string.IsNullOrWhiteSpace(x))
      .WithMessage("Username is required")
      .Must(x => x.Trim().Length <= 256)
      .WithMessage("Username must be at most 256 characters");
    this.RuleFor(x => x.Reason)
      .NotNull()
      .Must(x => x != null && x.Trim().Length is >= 5 and <= 500)
      .WithMessage("Reason must be 5 to 500 characters");
  }
}

public class PiiAuditQueryValidator : AbstractValidator<PiiAuditQuery>
{
  public PiiAuditQueryValidator()
  {
    this.RuleFor(x => x.Page).GreaterThanOrEqualTo(1).When(x => x.Page != null);
    this.RuleFor(x => x.SubjectUserId).MaximumLength(128);
    this.RuleFor(x => x.ActorUserId).MaximumLength(128);
    this.RuleFor(x => x.Kind)
      .Must(x => Enum.TryParse<Domain.Pii.PiiAccessKind>(x, true, out _))
      .When(x => !string.IsNullOrEmpty(x.Kind))
      .WithMessage("Kind must be UsernameReveal, ManualPayout or BookingAccess");
    this.RuleFor(x => x)
      .Must(x => x.From == null || x.To == null || x.From < x.To)
      .WithMessage("From must be before To");
  }
}

public class BookingPiiAccessReqValidator : AbstractValidator<BookingPiiAccessReq>
{
  public static readonly string[] Purposes = ["manual_intervention", "ticket_repair", "terminate_refund"];

  public BookingPiiAccessReqValidator()
  {
    this.RuleFor(x => x.Purpose)
      .NotNull()
      .Must(x => x != null && Purposes.Contains(x))
      .WithMessage("Purpose must be manual_intervention, ticket_repair or terminate_refund");
  }
}
