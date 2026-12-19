using CSharp_Result;
using Domain.Card;
using Microsoft.Extensions.Logging.Abstractions;

namespace UnitTest.Cards;

public sealed class FakeClock(DateTimeOffset start) : TimeProvider
{
  private DateTimeOffset now = start;

  public override DateTimeOffset GetUtcNow() => this.now;

  public void Advance(TimeSpan by) => this.now += by;
}

// A faithful in-memory ICardRepository: the same invariants the SQL enforces
// (one current card per user, unique consent, guarded reactivate).
public sealed class FakeCardRepo(TimeProvider clock) : ICardRepository
{
  public readonly List<SavedCard> Cards = [];
  public readonly Dictionary<string, string> Customers = [];

  private DateTime Now => clock.GetUtcNow().UtcDateTime;

  private static bool Current(SavedCard c) =>
    c.Status is SavedCardStatus.Active or SavedCardStatus.Invalid;

  public void Put(SavedCard c)
  {
    var i = this.Cards.FindIndex(x => x.Id == c.Id);
    if (i >= 0)
      this.Cards[i] = c;
    else
      this.Cards.Add(c);
  }

  public SavedCard Seed(
    string userId,
    SavedCardStatus status,
    string? consent = null,
    int reactivations = 0,
    DateTime? invalidAt = null,
    string last4 = "4242"
  )
  {
    var c = new SavedCard
    {
      Id = Guid.NewGuid(),
      UserId = userId,
      Status = status,
      ConsentId = consent,
      Last4 = last4,
      Brand = "visa",
      Reactivations = reactivations,
      InvalidAt = invalidAt,
      CreatedAt = this.Now,
      UpdatedAt = this.Now,
    };
    this.Put(c);
    return c;
  }

  public Task<Result<SavedCard?>> GetCurrent(string userId) =>
    Task.FromResult(
      this.Cards.FirstOrDefault(x => x.UserId == userId && Current(x)).ToResult()
    );

  public Task<Result<SavedCard?>> GetById(Guid id) =>
    Task.FromResult(this.Cards.FirstOrDefault(x => x.Id == id).ToResult());

  public Task<Result<SavedCard?>> GetByConsentId(string consentId) =>
    Task.FromResult(this.Cards.FirstOrDefault(x => x.ConsentId == consentId).ToResult());

  public Task<Result<SavedCard?>> GetPendingBySetupRef(string setupRef) =>
    Task.FromResult(
      this.Cards.FirstOrDefault(x => x.SetupRef == setupRef && x.Status == SavedCardStatus.Pending).ToResult()
    );

  public Task<Result<SavedCard?>> GetLatestPending(string userId) =>
    Task.FromResult(
      this
        .Cards.Where(x => x.UserId == userId && x.Status == SavedCardStatus.Pending)
        .OrderByDescending(x => x.CreatedAt)
        .FirstOrDefault()
        .ToResult()
    );

  public int ListCalls;
  // the Nth and later ListSetupsSince calls fail (a database outage half way through a refusal)
  public int FailListFromCall = int.MaxValue;
  // TryCreatePending refuses as if a parallel request took the last slot after the service's own check
  public bool ForceCapRefusal;

  public Task<Result<IReadOnlyList<SavedCard>>> ListSetupsSince(string userId, DateTime since)
  {
    if (++this.ListCalls >= this.FailListFromCall)
      return Task.FromResult(
        (Result<IReadOnlyList<SavedCard>>)new CardOperationException(CardFailureKind.Unavailable, CardCodes.GatewayUnavailable, "db down")
      );
    IReadOnlyList<SavedCard> window = [.. this.Cards.Where(x => x.UserId == userId && x.CreatedAt > since).OrderBy(x => x.CreatedAt)];
    return Task.FromResult(window.ToResult());
  }

  public readonly HashSet<string> UnregisteredUsers = [];

  public Task<Result<bool>> UserExists(string userId) => Task.FromResult((!this.UnregisteredUsers.Contains(userId)).ToResult());

  public Task<Result<string?>> GetCustomerId(string userId) =>
    Task.FromResult(this.Customers.GetValueOrDefault(userId).ToResult());

  public Task<Result<string?>> GetUserIdByCustomer(string customerId) =>
    Task.FromResult(
      this.Customers.Where(x => x.Value == customerId).Select(x => x.Key).FirstOrDefault().ToResult()
    );

  public Task<Result<string>> SaveCustomer(string userId, string customerId)
  {
    this.Customers.TryAdd(userId, customerId);
    return Task.FromResult(this.Customers[userId].ToResult());
  }

  public readonly List<(Guid Id, string ConsentId, Guid CardId, bool Done, int Attempts)> Jobs = [];

  private void Queue(SavedCard? c)
  {
    if (c?.ConsentId is { } id && !this.Jobs.Any(j => j.ConsentId == id))
      this.Jobs.Add((Guid.NewGuid(), id, c.Id, false, 0));
  }

  public async Task<Result<SavedCard?>> TryCreatePending(string userId, DateTime since, int max, string setupRef, string intentId)
  {
    var r = await this.TryReplacePending(userId, since, max, setupRef, intentId);
    return r.IsFailure() ? r.FailureOrDefault()! : ((SavedCard?)r.SuccessOrDefault()?.Created).ToResult();
  }

  public Task<Result<PendingSetup?>> TryReplacePending(string userId, DateTime since, int max, string setupRef, string intentId)
  {
    if (this.ForceCapRefusal || this.Cards.Count(x => x.UserId == userId && x.CreatedAt > since) >= max)
      return Task.FromResult(((PendingSetup?)null).ToResult());
    var replaced = this.Cards.Where(x => x.UserId == userId && x.Status == SavedCardStatus.Pending).ToList();
    foreach (var p in replaced)
      this.Put(p with { Status = SavedCardStatus.Failed, UpdatedAt = this.Now });
    var made = this.Seed(userId, SavedCardStatus.Pending);
    this.Put(made with { SetupRef = setupRef, IntentId = intentId });
    return Task.FromResult(((PendingSetup?)new PendingSetup(this.Cards.First(x => x.Id == made.Id), replaced)).ToResult());
  }

  // the consent ledger: every consent id seen per user, terminal verdicts sticky
  public readonly Dictionary<string, (string UserId, bool Terminal)> Ledger = [];

  public readonly HashSet<string> WipedUsers = [];

  public Task<Result<SavedCard?>> GetSetupLocked(string userId, Guid setupId) =>
    Task.FromResult(
      (this.WipedUsers.Contains(userId) ? null : this.Cards.FirstOrDefault(x => x.Id == setupId && x.UserId == userId)).ToResult()
    );

  public Task<Result<ConsentResolution>> ResolveConsent(ConsentClaim c)
  {
    static Result<ConsentResolution> Done(ConsentOutcome o, SavedCard? card = null, SavedCard? replaced = null, CardOperationException? err = null) =>
      new ConsentResolution { Outcome = o, Card = card, Replaced = replaced, Error = err };

    if (this.WipedUsers.Contains(c.UserId))
    {
      this.QueueRevocation(c.ConsentId);
      return Task.FromResult(Done(ConsentOutcome.UserGone));
    }
    var terminalNow = c.Disabled || c.Verdict == ConsentVerdict.Rejected;
    var (UserId, Terminal) = this.Ledger.GetValueOrDefault(c.ConsentId);
    if (UserId != null && UserId != c.UserId)
      return Task.FromResult(Done(ConsentOutcome.NotBound, err: new CardOperationException(CardFailureKind.Conflict, CardCodes.ConsentMismatch, "taken")));
    this.Ledger[c.ConsentId] = (c.UserId, Terminal || terminalNow);
    var verdict = Terminal && c.Verdict == ConsentVerdict.Verified ? ConsentVerdict.Rejected : c.Verdict;
    var dead = terminalNow || Terminal;

    var holder = this.Cards.FirstOrDefault(x => x.ConsentId == c.ConsentId);
    if (holder != null)
    {
      if (Current(holder))
      {
        if (holder.UserId != c.UserId)
          return Task.FromResult(Done(ConsentOutcome.NotBound, err: new CardOperationException(CardFailureKind.Conflict, CardCodes.ConsentMismatch, "taken")));
        if (dead && holder.Status == SavedCardStatus.Active)
        {
          var inv = holder with { Status = SavedCardStatus.Invalid, InvalidReason = CardCodes.ConsentDisabled, InvalidAt = this.Now, UpdatedAt = this.Now };
          this.Put(inv);
          return Task.FromResult(Done(ConsentOutcome.Disabled, inv));
        }
        return Task.FromResult(Done(dead ? ConsentOutcome.Disabled : ConsentOutcome.AlreadyActive, holder));
      }
      this.QueueRevocation(c.ConsentId);
      return Task.FromResult(Done(ConsentOutcome.Revoked));
    }
    if (c.RequireSetupRef && c.SetupId == null && c.SetupRef == null)
      return Task.FromResult(Done(ConsentOutcome.Recorded));
    var setup = c.SetupId != null
      ? this.Cards.FirstOrDefault(x => x.Id == c.SetupId && x.UserId == c.UserId && x.Status == SavedCardStatus.Pending)
      : c.SetupRef != null
        ? this.Cards.FirstOrDefault(x => x.UserId == c.UserId && x.SetupRef == c.SetupRef && x.Status == SavedCardStatus.Pending)
        : this.Cards.Where(x => x.UserId == c.UserId && x.Status == SavedCardStatus.Pending).OrderByDescending(x => x.CreatedAt).FirstOrDefault();
    if (setup == null && dead && !c.FailSetupOnReject)
      return Task.FromResult(Done(ConsentOutcome.Recorded));
    if (setup == null)
    {
      this.QueueRevocation(c.ConsentId);
      return Task.FromResult(Done(ConsentOutcome.Revoked));
    }
    var bound = c.BoundTo?.Invoke(setup);
    if (bound != null)
      return Task.FromResult(Done(ConsentOutcome.NotBound, err: bound));
    switch (verdict)
    {
      case ConsentVerdict.Pending:
        return Task.FromResult(Done(ConsentOutcome.Recorded, setup));
      case ConsentVerdict.Rejected when !c.FailSetupOnReject:
        return Task.FromResult(Done(ConsentOutcome.Recorded, setup));
      case ConsentVerdict.Rejected:
        this.Put(setup with { Status = SavedCardStatus.Failed, UpdatedAt = this.Now });
        return Task.FromResult(Done(ConsentOutcome.Rejected, setup));
    }
    var act = this.Activate(setup.Id, c.Card!).Result.SuccessOrDefault()!;
    return Task.FromResult(Done(ConsentOutcome.Activated, act.Card, act.Replaced));
  }

  public Task<Result<Unit>> QueueRevocation(string consentId)
  {
    if (!this.Jobs.Any(j => j.ConsentId == consentId))
      this.Jobs.Add((Guid.NewGuid(), consentId, Guid.Empty, false, 0));
    return Task.FromResult(new Unit().ToResult());
  }

  public Task<Result<IReadOnlyList<ConsentDisableJob>>> ListDisableJobs(int limit) =>
    Task.FromResult(
      ((IReadOnlyList<ConsentDisableJob>)
        this.Jobs.Where(j => !j.Done)
          .Take(limit)
          .Select(j => new ConsentDisableJob { Id = j.Id, ConsentId = j.ConsentId, CardId = j.CardId, Attempts = j.Attempts })
          .ToList()).ToResult()
    );

  public Task<Result<Unit>> CompleteDisableJob(Guid id)
  {
    var i = this.Jobs.FindIndex(j => j.Id == id);
    this.Jobs[i] = this.Jobs[i] with { Done = true };
    return Task.FromResult(new Unit().ToResult());
  }

  public Task<Result<Unit>> FailDisableJob(Guid id, string error)
  {
    var i = this.Jobs.FindIndex(j => j.Id == id);
    this.Jobs[i] = this.Jobs[i] with { Attempts = this.Jobs[i].Attempts + 1 };
    return Task.FromResult(new Unit().ToResult());
  }

  public Task<Result<CardActivation>> Activate(Guid cardId, VerifiedCard v)
  {
    var card = this.Cards.First(x => x.Id == cardId);
    if (Current(card) && card.ConsentId == v.ConsentId)
      return Task.FromResult(new CardActivation { Card = card, Changed = false }.ToResult());
    if (card.Status != SavedCardStatus.Pending)
      return Task.FromResult(
        (Result<CardActivation>)
          new CardOperationException(CardFailureKind.Conflict, CardCodes.SetupNotPending, "not pending")
      );
    var old = this.Cards.FirstOrDefault(x => x.UserId == card.UserId && Current(x));
    if (old != null)
      this.Put(old with { Status = SavedCardStatus.Removed, UpdatedAt = this.Now });
    var made = card with
    {
      Status = SavedCardStatus.Active,
      ConsentId = v.ConsentId,
      PaymentMethodId = v.PaymentMethodId,
      Brand = v.Brand,
      Last4 = v.Last4,
      ExpMonth = v.ExpMonth,
      ExpYear = v.ExpYear,
      ThreeDsResult = v.ThreeDsResult,
      UpdatedAt = this.Now,
    };
    this.Queue(old);
    this.Put(made);
    return Task.FromResult(new CardActivation { Card = made, Replaced = old, Changed = true }.ToResult());
  }

  public Task<Result<Unit>> Fail(Guid cardId)
  {
    var c = this.Cards.FirstOrDefault(x => x.Id == cardId && x.Status == SavedCardStatus.Pending);
    if (c != null)
      this.Put(c with { Status = SavedCardStatus.Failed });
    return Task.FromResult(new Unit().ToResult());
  }

  public Task<Result<SavedCard?>> RemoveCurrent(string userId)
  {
    var c = this.Cards.FirstOrDefault(x => x.UserId == userId && Current(x));
    if (c == null)
      return Task.FromResult(((SavedCard?)null).ToResult());
    this.Put(c with { Status = SavedCardStatus.Removed });
    this.Queue(c);
    return Task.FromResult(c.ToResult());
  }

  public Task<Result<SavedCard?>> MarkRemoved(Guid cardId)
  {
    var c = this.Cards.FirstOrDefault(x => x.Id == cardId && Current(x));
    if (c == null)
      return Task.FromResult(((SavedCard?)null).ToResult());
    var r = c with { Status = SavedCardStatus.Removed };
    this.Put(r);
    this.Queue(c);
    return Task.FromResult(r.ToResult());
  }

  public Task<Result<SavedCard?>> MarkInvalid(Guid cardId, string reason, DateTime at)
  {
    var c = this.Cards.FirstOrDefault(x => x.Id == cardId && x.Status == SavedCardStatus.Active);
    if (c == null)
      return Task.FromResult(((SavedCard?)null).ToResult());
    var r = c with
    {
      Status = SavedCardStatus.Invalid,
      InvalidReason = reason,
      InvalidAt = at,
    };
    this.Put(r);
    return Task.FromResult(r.ToResult());
  }

  public Task<Result<SavedCard?>> Reactivate(Guid cardId, DateTime? expectedInvalidAt, int max)
  {
    var c = this.Cards.FirstOrDefault(x =>
      x.Id == cardId
      && x.Status == SavedCardStatus.Invalid
      && x.InvalidAt == expectedInvalidAt
      && x.Reactivations < max
    );
    if (c == null)
      return Task.FromResult(((SavedCard?)null).ToResult());
    var r = c with
    {
      Status = SavedCardStatus.Active,
      Reactivations = c.Reactivations + 1,
      InvalidAt = null,
      InvalidReason = null,
    };
    this.Put(r);
    return Task.FromResult(r.ToResult());
  }
}

public sealed class FakeCardGateway : ICardGateway
{
  public readonly Dictionary<string, ConsentView> Consents = [];
  public readonly List<string> Disabled = [];
  public int CustomersCreated;
  public bool Down;

  private Result<T> Unavailable<T>() =>
    new CardOperationException(CardFailureKind.Unavailable, CardCodes.GatewayUnavailable, "down");

  public Task<Result<string>> EnsureCustomer(string userId)
  {
    if (this.Down)
      return Task.FromResult(this.Unavailable<string>());
    this.CustomersCreated++;
    return Task.FromResult($"cus_{userId}".ToResult());
  }

  public readonly Dictionary<string, SetupIntentView> SetupIntents = [];

  // amount-0 setup intents created so far: (customer, setup ref, intent id)
  public readonly List<(string Customer, string SetupRef, string IntentId)> SetupIntentsCreated = [];

  public Task<Result<SetupIntent>> CreateSetupIntent(string customerId, string setupRef, string currency)
  {
    if (this.Down)
      return Task.FromResult(this.Unavailable<SetupIntent>());
    var id = $"int_{setupRef}";
    this.SetupIntentsCreated.Add((customerId, setupRef, id));
    // a fresh intent: the hosted page has not been used yet, so no card was attempted
    this.SetupIntents[id] = new SetupIntentView { Id = id, Status = "REQUIRES_PAYMENT_METHOD", Amount = 0m, CustomerId = customerId, SetupRef = setupRef, HasAttempt = false };
    return Task.FromResult(new SetupIntent { Id = id, ClientSecret = $"secret_{id}" }.ToResult());
  }

  // the customer typed a card on the hosted page (it was tried, whatever came of it)
  public void Attempt(string intentId) => this.SetupIntents[intentId] = this.SetupIntents[intentId] with { HasAttempt = true };

  public int SetupIntentReads { get; private set; }

  public Task<Result<SetupIntentView?>> GetSetupIntent(string intentId, string customerId)
  {
    this.SetupIntentReads++;
    return Task.FromResult(this.Down ? this.Unavailable<SetupIntentView?>() : this.SetupIntents.GetValueOrDefault(intentId).ToResult());
  }

  // the customer finished the hosted page: the intent succeeded and created this consent
  public void Succeed(string intentId, string? consentId) =>
    this.SetupIntents[intentId] = this.SetupIntents[intentId] with { Status = "SUCCEEDED", ConsentId = consentId };

  public bool? LastRead3ds;

  public Task<Result<ConsentView?>> GetConsent(string consentId, bool read3ds = true)
  {
    this.LastRead3ds = read3ds;
    return this.GetConsentCore(consentId);
  }

  private Task<Result<ConsentView?>> GetConsentCore(string consentId) =>
    Task.FromResult(
      this.Down ? this.Unavailable<ConsentView?>() : this.Consents.GetValueOrDefault(consentId).ToResult()
    );

  public bool DisableFails;

  // setup intents cancelled at the gateway (a newer setup replaced them), and a switch to make the cancel fail
  public readonly List<string> CancelledSetupIntents = [];
  public bool CancelFails;

  public Task<Result<Unit>> CancelSetupIntent(string intentId)
  {
    if (this.Down || this.CancelFails || !this.SetupIntents.TryGetValue(intentId, out var v) || v.HasAttempt || v.Cancelled)
      return Task.FromResult(this.Unavailable<Unit>());
    this.SetupIntents[intentId] = v with { Status = "CANCELLED" };
    this.CancelledSetupIntents.Add(intentId);
    return Task.FromResult(new Unit().ToResult());
  }

  public Task<Result<Unit>> DisableConsent(string consentId, string requestId)
  {
    if (this.DisableFails)
      return Task.FromResult(this.Unavailable<Unit>());
    this.Disabled.Add(consentId);
    return Task.FromResult(new Unit().ToResult());
  }

  public ConsentView Verified(string customerId, string id, string last4 = "4242", string? threeDs = "Y", string? setupRef = null, string? intentId = null)
  {
    var v = new ConsentView
    {
      ConsentId = id,
      CustomerId = customerId,
      Status = "VERIFIED",
      PaymentMethodId = "mtd_" + id,
      Brand = "visa",
      Last4 = last4,
      ExpMonth = 12,
      ExpYear = 2030,
      ThreeDsResult = threeDs,
      NextTriggeredBy = "merchant",
      MerchantTriggerReason = "unscheduled",
      SetupRef = setupRef,
      InitialPaymentIntentId = intentId,
      CreatedAt = new DateTime(2026, 12, 14, 3, 30, 0, DateTimeKind.Utc),
    };
    this.Consents[id] = v;
    return v;
  }
}

public sealed class CardHarness
{
  public readonly FakeClock Clock = new(new DateTimeOffset(2026, 12, 14, 3, 0, 0, TimeSpan.Zero));
  public readonly FakeCardRepo Repo;
  public readonly FakeCardGateway Gateway = new();
  public readonly CardSettings Settings;
  public readonly CardService Service;

  public CardHarness(Func<CardSettings, CardSettings>? tweak = null)
  {
    this.Repo = new FakeCardRepo(this.Clock);
    var s = new CardSettings { EmailTokenKey = "unit-test-email-token-key-123456" };
    this.Settings = tweak?.Invoke(s) ?? s;
    this.Signer = new CardTokenSigner(this.Settings, this.Clock);
    this.Service = new CardService(
      this.Repo,
      this.Gateway,
      this.Signer,
      this.Settings,
      this.Clock,
      NullLogger<CardService>.Instance
    );
  }

  public CardTokenSigner Signer { get; }

  // a user with a customer and a pending setup whose consent is verified
  public (SavedCard Setup, ConsentView Consent) ReadyToComplete(string user, string consent = "cst_1")
  {
    this.Repo.Customers[user] = $"cus_{user}";
    var setup = this.Repo.Seed(user, SavedCardStatus.Pending);
    var reference = "ref_" + setup.Id.ToString("N");
    this.Repo.Put(setup with { SetupRef = reference, IntentId = "int_" + reference });
    return (this.Repo.Cards.First(x => x.Id == setup.Id), this.Gateway.Verified($"cus_{user}", consent, setupRef: reference, intentId: "int_" + reference));
  }

  // The customer came back from the hosted page having made this consent: the setup's own intent succeeded and
  // created it (the consent is stamped with the intent unless the test already did). Then Complete.
  public Task<Result<SavedCard>> Complete(string user, Guid setupId, string? consentId)
  {
    this.Confirmed(setupId, user, consentId);
    return this.Service.Complete(user, setupId);
  }

  // the hosted page finished for this setup (see Complete), without calling Complete
  public void Confirmed(Guid setupId, string user, string? consentId)
  {
    var card = this.Repo.Cards.First(x => x.Id == setupId);
    var intent = card.IntentId ?? "int_" + (card.SetupRef ?? card.Id.ToString("N"));
    if (card.IntentId == null)
      this.Repo.Put(card with { IntentId = intent });
    this.Gateway.SetupIntents[intent] = new SetupIntentView
    {
      Id = intent, Status = "SUCCEEDED", Amount = 0m, CustomerId = $"cus_{user}", SetupRef = card.SetupRef, ConsentId = consentId,
    };
    if (consentId != null && this.Gateway.Consents.TryGetValue(consentId, out var c) && c.InitialPaymentIntentId == null)
      this.Gateway.Consents[consentId] = c with { InitialPaymentIntentId = intent };
  }

  // a pending setup that carries its setup ref, like the real Setup()
  public SavedCard Pending(string user)
  {
    var s = this.Repo.Seed(user, SavedCardStatus.Pending);
    this.Repo.Put(s with { SetupRef = "ref_" + s.Id.ToString("N"), IntentId = "int_ref_" + s.Id.ToString("N") });
    return this.Repo.Cards.First(x => x.Id == s.Id);
  }

  public static CardOperationException Err<T>(Result<T> r) =>
    (CardOperationException)r.FailureOrDefault()!;
}

public static class CardRepoTestExtensions
{
  // tests that do not care about the daily quota
  public static async Task<Result<SavedCard>> CreatePending(this ICardRepository r, string userId)
  {
    var x = await r.TryCreatePending(userId, DateTime.UtcNow.AddDays(-1), 1000, "ref_" + Guid.NewGuid().ToString("N"), "int_" + Guid.NewGuid().ToString("N"));
    return x.IsFailure() ? x.FailureOrDefault()! : x.SuccessOrDefault()!.ToResult();
  }
}
