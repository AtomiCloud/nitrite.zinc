using FluentValidation;

namespace App.Modules.Cards.API.V1;

public class CompleteCardSetupReqValidator : AbstractValidator<CompleteCardSetupReq>
{
  public CompleteCardSetupReqValidator()
  {
    this.RuleFor(x => x.ConsentId).NotEmpty().MaximumLength(128);
  }
}
