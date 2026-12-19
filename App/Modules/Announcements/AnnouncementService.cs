using App.Error.V1;
using App.Modules.Users.Data;
using App.StartUp.Database;
using App.StartUp.Email;
using App.StartUp.Options;
using App.StartUp.Registry;
using App.StartUp.Smtp;
using App.Utility;
using CSharp_Result;
using Domain;
using Domain.User;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace App.Modules.Announcements;

public class AnnouncementService(
  MainDbContext db,
  ISmtpClientFactory smtpClientFactory,
  IEmailRenderer emailRenderer,
  IOptionsMonitor<BrandOptions> options,
  IFeeCalculator feeCalculator,
  IFeeRepository feeRepository,
  ILogger<AnnouncementService> logger
) : IAnnouncementService
{
  private const string DefaultReasoning =
    "Recently, we've seen widespread abuse of our wallet system, with large sums being deposited "
    + "and withdrawn purely to churn funds through the platform. This activity drives up costs "
    + "for everyone and puts the smooth, reliable service you count on at risk. To protect the "
    + "platform and the community of genuine travelers who use it, we're adjusting our fees.";

  // The fully-composed email content, resolved ONCE per announcement (not per
  // recipient) so a broadcast describes the same change to every user.
  private record AnnouncementContent
  {
    public required string FeeKind { get; init; }

    public required string Subject { get; init; }

    public required string Reasoning { get; init; }

    public required string ChangeLine { get; init; }

    public required string DeductLine { get; init; }

    public required string EffectiveLine { get; init; }
  }

  // What the announcement announces: the specific queued change when ChangeId
  // is given, else the NEXT scheduled change of the type, else the live fee
  // as an immediate change. Keeps the email in lockstep with what an admin
  // just scheduled in the fee editor.
  private async Task<Result<AnnouncementContent>> Resolve(FeeAnnouncementSpec spec)
  {
    decimal percentage,
      flatAmount;
    string? effectiveDate;

    var upcomingR = await feeRepository.GetUpcoming(spec.Type);
    if (upcomingR.IsFailure())
      return upcomingR.FailureOrDefault();
    var upcoming = upcomingR.SuccessOrDefault().ToArray();

    if (spec.ChangeId is { } changeId)
    {
      var change = upcoming.FirstOrDefault(x => x.Id == changeId);
      if (change != null)
      {
        (percentage, flatAmount) = (change.Percentage, change.FlatAmount);
        effectiveDate = FormatDate(change.EffectiveAt);
      }
      else
      {
        // an immediate change (or one that just took effect) is no longer in
        // the queue — announce it as the live fee instead of 404ing the
        // add-then-announce flow
        var liveR = await feeRepository.GetCurrent(spec.Type);
        if (liveR.IsFailure())
          return liveR.FailureOrDefault();
        var live = liveR.SuccessOrDefault();
        if (live == null || live.Id != changeId)
          return new EntityNotFound(
            "Queued Fee Change Not Found",
            typeof(FeeChange),
            changeId.ToString()
          ).ToException();
        (percentage, flatAmount) = (live.Percentage, live.FlatAmount);
        effectiveDate = null;
      }
    }
    else if (upcoming.FirstOrDefault() is { } next)
    {
      (percentage, flatAmount) = (next.Percentage, next.FlatAmount);
      effectiveDate = FormatDate(next.EffectiveAt);
    }
    else
    {
      var currentR = await feeCalculator.Current(spec.Type);
      if (currentR.IsFailure())
        return currentR.FailureOrDefault();
      var current = currentR.SuccessOrDefault();
      (percentage, flatAmount) = (current.Percentage, current.FlatAmount);
      effectiveDate = null;
    }

    var kind = spec.Type == FeeType.Withdrawal ? "withdrawal" : "deposit";
    var kindTitle = spec.Type == FeeType.Withdrawal ? "Withdrawal" : "Deposit";
    var removal = percentage == 0 && flatAmount == 0;
    var feeText = (Percentage: percentage, Flat: flatAmount) switch
    {
      { Percentage: > 0, Flat: > 0 } => $"{percentage:0.##}% + SGD {flatAmount:0.00}",
      { Percentage: > 0 } => $"{percentage:0.##}%",
      _ => $"SGD {flatAmount:0.00}",
    };

    return new AnnouncementContent
    {
      FeeKind = kind,
      Subject = removal
        ? $"{options.CurrentValue.Name} - Removing the {kindTitle} Fee"
          + (effectiveDate == null ? "" : $" on {effectiveDate}")
        : $"{options.CurrentValue.Name} - {kindTitle} Fee Update: {feeText}"
          + (effectiveDate == null ? "" : $" from {effectiveDate}"),
      Reasoning = string.IsNullOrWhiteSpace(spec.Reasoning)
        ? DefaultReasoning
        : spec.Reasoning.Trim(),
      ChangeLine = removal
        ? $"The {kind} fee is being removed — {kind}s will be free"
        : $"A {feeText} fee will apply to all wallet {kind}s",
      DeductLine = removal
        ? $"No fee will be charged on {kind}s"
        : spec.Type == FeeType.Withdrawal
          ? "The fee is deducted from the withdrawn amount"
          : "The fee is collected from the deposited amount",
      EffectiveLine =
        effectiveDate == null
          ? "This change is effective immediately"
          : $"This change takes effect on {effectiveDate}",
    };
  }

  // The only users an announcement may reach: an address that is present AND verified (null counts as
  // unverified). One predicate for the broadcast query and, via RecipientProblem, the single send.
  public static readonly global::System.Linq.Expressions.Expression<Func<UserData, bool>> Mailable =
    x => x.Email != null && x.Email != "" && x.EmailVerified == true;

  public const string NoEmail = "no-email";
  public const string NotVerified = "not-verified";

  // why this user cannot be mailed (null = mailable)
  public static string? RecipientProblem(UserData user) =>
    string.IsNullOrWhiteSpace(user.Email) ? NoEmail
    : user.EmailVerified != true ? NotVerified
    : null;

  private static ValidationError ProblemOf(string problem) =>
    problem == NoEmail
      ? new ValidationError(
          "User does not have an email address",
          new Dictionary<string, string[]>
          {
            ["Email"] = ["The user exists but has no email address to send to"],
          }
        )
      : new ValidationError(
          "User email address is not verified",
          new Dictionary<string, string[]>
          {
            ["Email"] = ["The user's email address is not verified, so it cannot be mailed"],
          }
        );

  // user-facing emails always speak SGT (GMT+8), never UTC
  private static string FormatDate(DateTime utc) =>
    utc.AddHours(8).ToString("d MMMM yyyy, h:mm tt 'SGT'");

  public async Task<Result<UserPrincipal>> SendFeeAnnouncement(
    string userId,
    FeeAnnouncementSpec spec
  )
  {
    try
    {
      logger.LogInformation(
        "Sending {Type} fee announcement to user {UserId}",
        spec.Type,
        userId
      );
      var user = await db.Users.Where(x => x.Id == userId).FirstOrDefaultAsync();
      if (user == null)
        return new EntityNotFound("User Not Found", typeof(UserPrincipal), userId).ToException();
      if (RecipientProblem(user) is { } problem)
        return ProblemOf(problem).ToException();

      var contentR = await this.Resolve(spec);
      if (contentR.IsFailure())
        return contentR.FailureOrDefault();

      var principal = user.ToPrincipal();
      return await this.Send(principal, contentR.SuccessOrDefault())
        .Then(_ => principal, Errors.MapNone);
    }
    catch (Exception e)
    {
      logger.LogError(
        e,
        "Failed to send {Type} fee announcement to user {UserId}",
        spec.Type,
        userId
      );
      return e;
    }
  }

  public async Task<Result<AnnouncementBroadcastResult>> BroadcastFeeAnnouncement(
    FeeAnnouncementSpec spec
  )
  {
    try
    {
      var contentR = await this.Resolve(spec);
      if (contentR.IsFailure())
        return contentR.FailureOrDefault();
      var content = contentR.SuccessOrDefault();

      var users = await db.Users.Where(Mailable).ToArrayAsync();
      logger.LogInformation(
        "Broadcasting {Type} fee announcement to {Count} users",
        spec.Type,
        users.Length
      );

      var tally = new BroadcastTally();
      foreach (var user in users)
      {
        var r = await this.Send(user.ToPrincipal(), content);
        if (!r.IsSuccess())
          logger.LogWarning(
            r.FailureOrDefault(),
            "Failed to send {Type} fee announcement to user {UserId}",
            spec.Type,
            user.Id
          );
        tally.Record(user.Id, r);
      }
      var sent = tally.Sent;
      var suppressed = tally.Suppressed;
      var failed = tally.Failed;

      logger.LogInformation(
        "{Type} fee announcement broadcast complete: {Sent} sent, {Suppressed} suppressed, {Failed} failed",
        spec.Type,
        sent,
        suppressed,
        failed.Count
      );
      return new AnnouncementBroadcastResult
      {
        Sent = sent,
        Suppressed = suppressed,
        Failed = failed.Count,
        FailedUserIds = [.. failed],
      };
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to broadcast {Type} fee announcement", spec.Type);
      return e;
    }
  }

  private async Task<Result<DeliveryOutcome>> Send(UserPrincipal user, AnnouncementContent content)
  {
    var o = options.CurrentValue;
    var smtpClient = smtpClientFactory.Get(SmtpProviders.Transactional);
    return await emailRenderer
      .RenderEmail(
        "fee-announcement",
        new
        {
          baseUrl = o.SiteUrl,
          brandName = o.Name,
          logoUrl = o.LogoUrl,
          tagline = o.Tagline,
          whatsappUrl = o.WhatsAppUrl,
          telegramUrl = o.TelegramUrl,
          supportEmail = o.SupportEmail,
          hasWhatsApp = BrandEmailContacts.IsReal(o.WhatsAppUrl),
          hasTelegram = BrandEmailContacts.IsReal(o.TelegramUrl),
          hasSupportEmail = BrandEmailContacts.IsReal(o.SupportEmail),
          hasContact = BrandEmailContacts.HasAny(o),
          userName = user.Record.Username.CapitalizeUsername(),
          userEmail = user.Record.Email,
          feeKind = content.FeeKind,
          reasoning = content.Reasoning,
          changeLine = content.ChangeLine,
          deductLine = content.DeductLine,
          effectiveLine = content.EffectiveLine,
        }
      )
      .ThenAwait(
        async html =>
        {
          var smtpMessage = new SmtpEmailMessage
          {
            To = user.Record.Email!,
            Subject = content.Subject,
            Body = html,
            IsHtml = true,
            FromEmail = o.SenderEmail,
            FromName = o.SenderName,
          };
          // user id only: email addresses are PII and do not belong in logs
          logger.LogInformation("Sending fee announcement email to user {UserId}", user.Id);
          return await smtpClient.SendAsync(smtpMessage);
        },
        Errors.MapNone
      );
  }
}
