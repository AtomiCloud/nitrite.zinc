using CSharp_Result;
using Domain.Card;

namespace UnitTest.Cards;

// Records the consent events the webhook hands to the card service
public sealed class SpyCardService : ICardService
{
  public readonly List<string> ConsentEvents = [];
  public Func<string, Result<Unit>>? OnConsent;

  public Task<Result<Unit>> HandleConsentEvent(string consentId)
  {
    this.ConsentEvents.Add(consentId);
    return Task.FromResult(this.OnConsent?.Invoke(consentId) ?? new Unit().ToResult());
  }

  public Task<Result<SavedCard?>> GetCurrent(string userId) => throw new NotImplementedException();

  public Task<Result<CardSetup>> Setup(string userId) => throw new NotImplementedException();

  public Task<Result<SavedCard>> Complete(string userId, Guid setupId, string? consentId) =>
    throw new NotImplementedException();

  public Task<Result<Unit>> Remove(string userId) => throw new NotImplementedException();

  public Task<Result<SavedCard>> Reactivate(string? userId, string? token) =>
    throw new NotImplementedException();

  public Task<Result<SavedCard>> PeekToken(string token) => throw new NotImplementedException();

  public string CreateReactivationToken(SavedCard card) => throw new NotImplementedException();

  public bool CanReactivate(SavedCard card) => throw new NotImplementedException();

  public Task<int> DrainConsentDisables(int limit) => Task.FromResult(0);
}
