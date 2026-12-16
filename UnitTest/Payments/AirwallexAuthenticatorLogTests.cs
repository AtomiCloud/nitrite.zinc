using System.Net;
using System.Text;
using App.Modules.Payments.Airwallex;
using App.Modules.System;
using App.StartUp.Options;
using App.StartUp.Services;
using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace UnitTest.Payments;

// the login answer is provider-derived: a value it carries (token, expiry) must never reach a log line
public class AirwallexAuthenticatorLogTests
{
  private sealed class Handler(string body) : HttpMessageHandler
  {
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
      Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
  }

  private sealed class Factory(HttpMessageHandler h) : IHttpClientFactory
  {
    public HttpClient CreateClient(string name) => new(h, false) { BaseAddress = new Uri("https://fake.test/") };
  }

  private sealed class Plain : IEncryptor
  {
    public string Encrypt(string plainText) => plainText;

    public string Decrypt(string cipherText) => cipherText;
  }

  private sealed class NoCache : IAcceleratorCache
  {
    public Task<T?> Get<T>(string key) => Task.FromResult(default(T));

    public Task Fill<T>(string key, T value, TimeSpan ttl) => Task.CompletedTask;

    public Task Invalidate(string key) => Task.CompletedTask;

    public Task<T?> GetOrLoad<T>(string key, Func<Task<T?>> load, TimeSpan ttl) => load();
  }

  private sealed class Lines : ILogger<AirwallexAuthenticator>
  {
    public readonly List<string> All = [];

    public IDisposable? BeginScope<TState>(TState state)
      where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      this.All.Add(formatter(state, exception) + " " + exception);
  }

  [Fact]
  public async Task A_login_answer_with_an_unparsable_expiry_logs_only_the_failure_type()
  {
    // Arrange
    var logs = new Lines();
    var auth = new AirwallexAuthenticator(
      new Factory(new Handler("""{"token":"tok-SECRET-1","expires_at":"EXPIRY-SECRET-2"}""")),
      new Plain(),
      new MemoryCache(new MemoryCacheOptions()),
      logs,
      Options.Create(new PaymentOption { Airwallex = new AirwallexOption { ClientId = "c", ApiKey = "k" } }),
      new NoCache()
    );

    // Act
    var act = async () => await auth.GetToken();

    // Assert
    await act.Should().ThrowAsync<FormatException>();
    logs.All.Should().NotBeEmpty();
    logs.All.Should().NotContain(x => x.Contains("SECRET"));
  }
}
