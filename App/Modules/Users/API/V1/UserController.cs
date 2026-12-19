using System.Net.Mime;
using System.Text.RegularExpressions;
using App.Error.V1;
using App.Modules.Common;
using App.Modules.Payments;
using App.StartUp.Options;
using App.StartUp.Registry;
using App.StartUp.Services.Auth;
using App.Utility;
using Asp.Versioning;
using CSharp_Result;
using Domain;
using Domain.PayNow;
using Domain.User;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace App.Modules.Users.API.V1;

[ApiVersion(1.0)]
[ApiController]
[Consumes(MediaTypeNames.Application.Json)]
[Route("api/v{version:apiVersion}/[controller]")]
public class UserController(
  IUserService service,
  IUserWipeService wipeService,
  IPartnerEconomicsRepository partnerEconomicsRepo,
  CreateUserReqValidator createUserReqValidator,
  UpdateUserReqValidator updateUserReqValidator,
  UserSearchQueryValidator userSearchQueryValidator,
  ITokenDataExtractor tokenDataExtractor,
  IPayNowProfileRepository payNowProfiles,
  IOptions<PaymentOption> paymentOptions,
  IAuthHelper h
) : AtomiControllerBase(h)
{
  // ExtraRoles role format: 1-64 chars of lowercase letters, digits, '_' or
  // '-' — matching how JWT roles are written, so pricing unions compare
  // apples to apples
  private static readonly Regex RoleFormat = new("^[a-z0-9_-]{1,64}$", RegexOptions.Compiled);

  private static Result<string> ValidRole(string role) =>
    RoleFormat.IsMatch(role)
      ? role
      : new ValidationError(
        "Invalid role",
        new Dictionary<string, string[]>
        {
          ["Role"] =
          [
            "Role must be 1-64 characters of lowercase letters, digits, '_' or '-' (^[a-z0-9_-]{1,64}$)",
          ],
        }
      ).ToException();

  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpGet]
  public async Task<ActionResult<IEnumerable<UserPrincipalRes>>> Search(
    [FromQuery] SearchUserQuery query
  )
  {
    var x = await Task.FromResult(this.GuardHiddenFields(null, (nameof(query.Email), !string.IsNullOrEmpty(query.Email))))
      .ThenAwait(_ => userSearchQueryValidator.ValidateAsyncResult(query, "Invalid SearchUserQuery"))
      .ThenAwait(q => service.Search(q.ToDomain()))
      .Then(x => x.Select(u => u.ToRes()).ToResult());
    return this.ReturnResult(x);
  }

  // Owner-only listing of users explicitly tagged as partners through
  // ExtraRoles. Role matching is case-insensitive so legacy/manual role
  // casing cannot hide a partner or deny a legitimate owner.
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpGet("partners")]
  public async Task<ActionResult<IEnumerable<PartnerUserRes>>> Partners()
  {
    var x = await this.GuardRoleIgnoreCaseAsync(AuthRoles.Owner)
      .ThenAwait(_ => partnerEconomicsRepo.ListPartners())
      .Then(users => users.Select(u => u.ToRes()), Errors.MapAll);
    return this.ReturnResult(x);
  }

  // Owner-only monthly economics for this user's wallet. Each event is
  // bucketed by its inclusive SGT source date; empty months are omitted.
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpGet("{id}/pnl")]
  public async Task<ActionResult<IEnumerable<PartnerPnlRowRes>>> PartnerPnl(
    string id,
    [FromQuery] PartnerPnlQueryReq query,
    [FromServices] PartnerPnlQueryReqValidator partnerPnlValidator
  )
  {
    var x = await this.GuardRoleIgnoreCaseAsync(AuthRoles.Owner)
      .ThenAwait(_ => partnerPnlValidator.ValidateAsyncResult(query, "Invalid PartnerPnlQueryReq"))
      .ThenAwait(q =>
        partnerEconomicsRepo.Pnl(id, q.ToDomain().ClampHistory(fullHistory: true))
      )
      .Then(rows => rows.Select(r => r.ToRes()), Errors.MapAll);
    return this.ReturnResult(x);
  }

  [Authorize, HttpGet("Me")]
  public string Me()
  {
    return this.Sub() ?? "none";
  }

  [Authorize, HttpGet("Me/All")]
  public async Task<ActionResult<UserRes>> MeAll()
  {
    var sub = this.Sub();

    Result<UserRes?> nr = (UserRes?)null;

    if (sub == null)
      this.ReturnNullableResult(
        nr,
        new EntityNotFound("User Not Found", typeof(User), sub ?? "none")
      );

    var user = await this.GuardAsync(sub)
      .ThenAwait(_ => service.GetById(sub!))
      .Then(x => x?.ToRes(), Errors.MapAll);

    return this.ReturnNullableResult(
      user,
      new EntityNotFound("User Not Found", typeof(User), sub ?? "none")
    );
  }

  [Authorize, HttpGet("{id}")]
  public async Task<ActionResult<UserRes>> GetById(string id)
  {
    var user = await this.GuardOrAnyAsync(id, AuthRoles.Field, AuthRoles.Admin)
      .ThenAwait(_ => service.GetById(id))
      .Then(x => x?.ToRes(), Errors.MapAll);

    return this.ReturnNullableResult(user, new EntityNotFound("User Not Found", typeof(User), id));
  }

  [Authorize, HttpGet("username/{username}")]
  public async Task<ActionResult<UserRes>> GetByUsername(string username)
  {
    var user = await service
      .GetByUsername(username)
      .Then(x => x?.ToRes(), Errors.MapAll)
      .Then(x =>
        this.GuardOrAll(x?.Principal?.Id ?? "", AuthRoles.Field, AuthRoles.Admin)
          .Then(_ => x, Errors.MapAll)
      );
    return this.ReturnNullableResult(
      user,
      new EntityNotFound("User Not Found", typeof(User), username)
    );
  }

  [Authorize, HttpGet("exist/{username}")]
  public async Task<ActionResult<UserExistRes>> Exist(string username)
  {
    var exist = await service.Exists(username).Then(x => new UserExistRes(x), Errors.MapAll);
    return this.ReturnResult(exist);
  }

  [Authorize, HttpPost]
  public async Task<ActionResult<UserPrincipalRes>> Create([FromBody] CreateUserReq req)
  {
    var id = this.Sub();
    if (id == null)
    {
      Result<UserPrincipalRes> x = new Unauthenticated("You are not authenticated").ToException();
      return this.ReturnResult(x);
    }

    var validatedUser = await createUserReqValidator.ValidateAsyncResult(req, "Invalid CreateUserReq");
    var token = await tokenDataExtractor.ExtractFromToken(req.IdToken, req.AccessToken);

    var userRecord = from u in validatedUser
                     from t in token
                     select u.ToRecord(t);

    var user = await userRecord.ToAsyncResult()
      .ThenAwait(record => service.Create(id, record))
      .Then(x => x.ToRes(), Errors.MapAll);
    return this.ReturnResult(user);
  }

  [Authorize, HttpPut("{id}")]
  public async Task<ActionResult<UserPrincipalRes>> Update(string id, [FromBody] UpdateUserReq req)
  {
    var validatedUser = await this.GuardAsync(id)
      .ThenAwait(_ => updateUserReqValidator.ValidateAsyncResult(req, "Invalid UpdateUserReq"));
    var token = await tokenDataExtractor.ExtractFromToken(req.IdToken, req.AccessToken);
    var userRecord = from u in validatedUser
                     from t in token
                     select u.ToRecord(t);
    var user = await userRecord.ToAsyncResult()
      .ThenAwait(record => service.Update(id, record))
      .Then(x => (x?.ToRes()).ToResult());

    return this.ReturnNullableResult(
      user,
      new EntityNotFound("User Not Found", typeof(UserPrincipal), id)
    );
  }

  // Admin-managed extra roles for discount/pricing targeting. Writing
  // UserData.Roles directly would be silently reverted by the frontend token
  // sync (it re-reads the JWT roles on mismatch), so admin grants live in
  // ExtraRoles; pricing unions them with the JWT roles, authorization never
  // reads them.
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("{id}/roles/{role}")]
  public async Task<ActionResult<UserPrincipalRes>> AddExtraRole(string id, string role)
  {
    var x = await Task.FromResult(ValidRole(role))
      .ThenAwait(r => service.AddExtraRole(id, r))
      .Then(u => u?.ToRes(), Errors.MapNone);
    return this.ReturnNullableResult(
      x,
      new EntityNotFound("User Not Found", typeof(UserPrincipal), id)
    );
  }

  // 404 when the user does not exist OR does not have the role
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpDelete("{id}/roles/{role}")]
  public async Task<ActionResult<UserPrincipalRes>> RemoveExtraRole(string id, string role)
  {
    var x = await Task.FromResult(ValidRole(role))
      .ThenAwait(r => service.RemoveExtraRole(id, r))
      .Then(u => u?.ToRes(), Errors.MapNone);
    return this.ReturnNullableResult(
      x,
      new EntityNotFound("User or extra role not found", typeof(UserPrincipal), id)
    );
  }

  // the user (or an admin) turns booking emails on/off. The ticket-bought
  // email is always sent regardless (it carries the ticket).
  [Authorize, HttpPut("{id}/email-notifications")]
  public async Task<ActionResult<UserPrincipalRes>> SetEmailNotifications(
    string id,
    [FromBody] SetEmailNotificationsReq req
  )
  {
    var x = await this.GuardOrAnyAsync(id, AuthRoles.Field, AuthRoles.Admin)
      .ThenAwait(_ => service.SetEmailNotifications(id, req.Enabled))
      .Then(u => u?.ToRes(), Errors.MapAll);
    return this.ReturnNullableResult(
      x,
      new EntityNotFound("User Not Found", typeof(UserPrincipal), id)
    );
  }

  // the user (or an admin) opts in/out of marketing about OTHER products by
  // DurianCloud and its network. Opt-in, default false, idempotent, records
  // when the value last changed.
  [Authorize, HttpPut("{id}/marketing-consent")]
  public async Task<ActionResult<UserPrincipalRes>> SetMarketingConsent(
    string id,
    [FromBody] SetMarketingConsentReq req
  )
  {
    var x = await this.GuardOrAnyAsync(id, AuthRoles.Field, AuthRoles.Admin)
      .ThenAwait(_ => service.SetMarketingConsent(id, req.Enabled))
      .Then(u => u?.ToRes(), Errors.MapAll);
    return this.ReturnNullableResult(
      x,
      new EntityNotFound("User Not Found", typeof(UserPrincipal), id)
    );
  }

  // The PayNow PAYOUT profile (legal name + SG mobile): refunds are sent to this target, so only
  // the owner may write it. The owner reads the real values; an admin only a masked
  // view (masked=true). 404 "Feature disabled" while Payment:PayNow:Enabled is off.
  [Authorize, HttpGet("{id}/paynow")]
  public async Task<ActionResult<PayNowProfileRes>> GetPayNowProfile(string id)
  {
    this.Response.Headers.CacheControl = "no-store";
    var x = await Task.FromResult(PaymentFeatures.RequirePayNow(paymentOptions.Value))
      .ThenAwait(_ => this.GuardOrAnyAsync(id, AuthRoles.Field, AuthRoles.Admin))
      .ThenAwait(_ => payNowProfiles.Get(id))
      .Then(p => p?.ToRes(masked: this.Sub() != id), Errors.MapAll);
    return this.ReturnNullableResult(
      x,
      new EntityNotFound("PayNow profile not found", typeof(PayNowProfile), id)
    );
  }

  // owner only: staff may not set where someone else's money is sent. Values are stored normalised
  // (name: single spaces; phone: +65XXXXXXXX).
  [Authorize, HttpPut("{id}/paynow")]
  public async Task<ActionResult<PayNowProfileRes>> SetPayNowProfile(
    string id,
    [FromBody] SetPayNowProfileReq req,
    [FromServices] SetPayNowProfileReqValidator validator
  )
  {
    this.Response.Headers.CacheControl = "no-store";
    var x = await Task.FromResult(PaymentFeatures.RequirePayNow(paymentOptions.Value))
      .ThenAwait(_ => this.GuardAsync(id))
      .ThenAwait(_ => validator.ValidateAsyncResult(req, "Invalid SetPayNowProfileReq"))
      .ThenAwait(r =>
        payNowProfiles.Upsert(id, PayNowLegalName.Normalize(r.LegalName)!, PayNowPhone.Normalize(r.Phone)!)
      )
      .Then(p => p.ToRes(masked: false), Errors.MapAll);
    return this.ReturnResult(x);
  }

  // owner only; deleting a profile that is not there is still 204
  [Authorize, HttpDelete("{id}/paynow")]
  public async Task<ActionResult> DeletePayNowProfile(string id)
  {
    this.Response.Headers.CacheControl = "no-store";
    var x = await Task.FromResult(PaymentFeatures.RequirePayNow(paymentOptions.Value))
      .ThenAwait(_ => this.GuardAsync(id))
      .ThenAwait(_ => payNowProfiles.Delete(id));
    return this.ReturnUnitResult(x);
  }

  // PDPA right-to-erasure: anonymizes the user in place (PII gone, the row
  // and its financial records — wallet, transactions, payments, withdrawals,
  // booking revenue fields — stay for the IRAS 5-year retention). 409 when
  // the wallet still holds money, a payout is in flight, or already wiped.
  // The surgical alternative to DELETE /User/{id} below, which removes the
  // row entirely.
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("{id}/wipe")]
  public async Task<ActionResult<UserWipeRes>> Wipe(string id)
  {
    var admin = this.Sub();
    if (admin == null)
    {
      Result<UserWipeRes> r = new Unauthenticated("You are not authenticated").ToException();
      return this.ReturnResult(r);
    }

    var wiped = await wipeService.Wipe(id, admin).Then(x => x?.ToRes(), Errors.MapAll);
    return this.ReturnNullableResult(
      wiped,
      new EntityNotFound("User Not Found", typeof(UserPrincipal), id)
    );
  }

  // Admin-only hard delete of the row and whatever cascades from it. Records
  // that must be kept refuse it with a 409 that points staff at the PDPA wipe
  // above: user_has_records (the account owns a booking, or another kept row
  // still references it) or feature_protected (retained booking attempt
  // evidence). An account another request deleted meanwhile is a 404.
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpDelete("{id}")]
  public async Task<ActionResult> Delete(string id)
  {
    var user = await service.Delete(id);
    return this.ReturnUnitNullableResult(
      user,
      new EntityNotFound("User Not Found", typeof(UserPrincipal), id)
    );
  }
}
