using App.Utility;
using Domain.PayNow;
using FluentValidation;

namespace App.Modules.Users.API.V1;

public class CreateUserReqValidator : AbstractValidator<CreateUserReq>
{
  public CreateUserReqValidator()
  {
    this.RuleFor(x => x.Username).NotNull().UsernameValid();
    this.RuleFor(x => x.IdToken);
  }
}

public class UpdateUserReqValidator : AbstractValidator<UpdateUserReq>
{
  public UpdateUserReqValidator()
  {
    this.RuleFor(x => x.Username).NotNull().UsernameValid();
    this.RuleFor(x => x.IdToken);
  }
}

public class UserSearchQueryValidator : AbstractValidator<SearchUserQuery>
{
  public UserSearchQueryValidator()
  {
    this.RuleFor(x => x.Limit).Limit();
    this.RuleFor(x => x.Skip).Skip();
  }
}

public class PartnerPnlQueryReqValidator : AbstractValidator<PartnerPnlQueryReq>
{
  public PartnerPnlQueryReqValidator()
  {
    this.RuleFor(x => x.After).NullableDateValid();
    this.RuleFor(x => x.Before).NullableDateValid();
  }
}

public class SetPayNowProfileReqValidator : AbstractValidator<SetPayNowProfileReq>
{
  public SetPayNowProfileReqValidator()
  {
    this.RuleFor(x => x.LegalName)
      .Must(x => PayNowLegalName.Normalize(x) != null)
      .WithMessage(PayNowLegalName.Message);
    this.RuleFor(x => x.Phone)
      .Must(x => PayNowPhone.Normalize(x) != null)
      .WithMessage(PayNowPhone.Message);
  }
}
