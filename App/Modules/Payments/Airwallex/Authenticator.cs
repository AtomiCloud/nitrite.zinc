using App.Modules.System;
using App.StartUp.Options;
using App.StartUp.Registry;
using App.StartUp.Services;
using App.Utility;
using CSharp_Result;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using StackExchange.Redis.Extensions.Core.Abstractions;

namespace App.Modules.Payments.Airwallex;

public interface IGatewayAuthenticator
{
  Task<Result<string>> GetToken();
}

public class AirwallexAuthenticator(
  IHttpClientFactory httpClientsFactory,
  IEncryptor encryptor,
  IMemoryCache localCache,
  ILogger<AirwallexAuthenticator> logger,
  IOptions<PaymentOption> o,
  IAcceleratorCache accelerator
) : IGatewayAuthenticator
{
  private const string AirWallexKey = "airwallex_auth_token";

  // one provider login at a time per pod, however many callers miss together
  private static readonly SemaphoreSlim SingleFlight = new(1, 1);
  private HttpClient HttpClient => httpClientsFactory.CreateClient(HttpClients.Airwallex);

  private async Task<Result<(string, DateTime)>> getToken()
  {
    try
    {
      var request = new HttpRequestMessage
      {
        Method = HttpMethod.Post,
        RequestUri = new Uri("api/v1/authentication/login", UriKind.Relative),
        Headers =
        {
          { "x-client-id", o.Value.Airwallex.ClientId },
          { "x-api-key", o.Value.Airwallex.ApiKey },
        },
      };
      using var response = await this.HttpClient.SendAsync(request);

      var body = await response.Content.ReadAsStringAsync();

      try
      {
        response.EnsureSuccessStatusCode();
      }
      catch (HttpRequestException e)
      {
        // the provider body is never logged (it can echo credentials or personal data)
        logger.LogError("Failed to authenticate with Airwallex (HTTP {Status})", (int)response.StatusCode);
        return e;
      }
      catch (Exception e)
      {
        logger.LogError("Failed to authenticate with Airwallex ({Type})", e.GetType().Name);
        throw;
      }

      var r = body.ToObj<AirwallexAuthTokenRes>();

      var expiry = DateTime.Parse(r.ExpiresAt);
      return (r.Token, expiry);
    }
    catch (Exception e)
    {
      // only the exception type: a parse error carries the offending provider value (token, expiry)
      logger.LogError("Failed to authenticate with Airwallex ({Type})", e.GetType().Name);
      throw;
    }
  }

  public async Task<Result<(string, DateTime)?>> recall()
  {
    localCache.TryGetValue(AirWallexKey, out AuthenticatorToken? token);
    if (token is null || token.Expiry <= DateTime.Now)
    {
      // bounded, fail-open read: a slow or dead cache is a miss (-> refresh)
      token = await accelerator.Get<AuthenticatorToken>(AirWallexKey);
      if (token is null || token.Expiry <= DateTime.Now)
        return ((string, DateTime)?)null;
      localCache.Set(AirWallexKey, token);
    }

    var d = encryptor.Decrypt(token.Secret);
    return (d, token.Expiry);
  }

  public async Task<Result<Unit>> remember(string token, DateTime expiry)
  {
    var tokenCipher = encryptor.Encrypt(token);

    var model = new AuthenticatorToken(tokenCipher, expiry);
    localCache.Set(AirWallexKey, model);
    // best effort: failing to write the accelerator never fails the login
    var ttl = expiry - DateTime.Now;
    if (ttl > TimeSpan.Zero)
      await accelerator.Fill(AirWallexKey, model, ttl);
    return new Unit();
  }

  public async Task<Result<string>> GetToken()
  {
    var hit = await this.recall();
    if (hit.IsSuccess() && hit.SuccessOrDefault() is { } cached)
      return cached.Item1;

    // single flight: concurrent misses wait for one refresh, then re-read it
    await SingleFlight.WaitAsync();
    try
    {
      return await this.recall()
        .ThenAwait(x =>
          x == null
            ? this.getToken().DoAwait(DoType.MapErrors, r => this.remember(r.Item1, r.Item2))
            : Task.FromResult(new Result<(string, DateTime)>((x!.Value.Item1, x.Value.Item2)))
        )
        .Then(x => x.Item1, Errors.MapNone);
    }
    finally
    {
      SingleFlight.Release();
    }
  }
}
