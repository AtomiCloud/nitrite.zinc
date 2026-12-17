using FluentValidation;

namespace App.Modules.Pii.API.V1;

public class RevealPiiReqValidator : AbstractValidator<RevealPiiReq>
{
  public RevealPiiReqValidator()
  {
    // the username is compared as sent, so it is validated as sent (no trimming)
    this.RuleFor(x => x.Username)
      .NotNull()
      .Must(x => !string.IsNullOrEmpty(x))
      .WithMessage("Username is required")
      .Must(x => x.Length <= 256)
      .WithMessage("Username must be at most 256 characters");
    this.RuleFor(x => x.Reason)
      .NotNull()
      .Must(x => x != null && Domain.Pii.PiiScopes.RevealReasons.Contains(x))
      .WithMessage(
        "Reason must be one of: " + string.Join(", ", Domain.Pii.PiiScopes.RevealReasons)
      );
    this.RuleFor(x => x.Note).MaximumLength(200);
  }
}

public class PiiAuditQueryValidator : AbstractValidator<PiiAuditQuery>
{
  public PiiAuditQueryValidator()
  {
    this.RuleFor(x => x.Page).InclusiveBetween(1, 10000).When(x => x.Page != null);
    this.RuleFor(x => x.SubjectUserId).MaximumLength(128);
    this.RuleFor(x => x.ActorUserId).MaximumLength(128);
    this.RuleFor(x => x.Kind)
      .Must(x =>
        Enum.TryParse<Domain.Pii.PiiAccessKind>(x, true, out var k) && Enum.IsDefined(k) && !char.IsDigit(x![0])
      )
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
