using System.Collections.Concurrent;
using App.StartUp.Options;
using Microsoft.Extensions.Options;

namespace App.StartUp.Smtp;

public class SmtpClientFactory(
  IServiceProvider serviceProvider,
  Dictionary<string, SmtpOption> configurations
  ): ISmtpClientFactory
{
  private readonly ConcurrentDictionary<string, ISmtpClient> _clientCache = [];
  
  public ISmtpClient Get(string key)
  {
    // Return the cached client if available
    if (this._clientCache.TryGetValue(key, out var cachedClient))
      return cachedClient;

    // Create a new client with logger if the configuration exists
    if (!configurations.TryGetValue(key, out var config)) throw new ApplicationException($"Mailbox not found: {key}");
    
    // the transport is checked where the client is built too, not only at startup
    var landscape = serviceProvider.GetRequiredService<IOptions<AppOption>>().Value.Landscape;
    if (SmtpTransportPolicy.Violation(key, config, landscape) is { } violation)
      throw new ApplicationException(violation);

    var logger = serviceProvider.GetRequiredService<ILogger<NativeSmtpClient>>();
    var native = new NativeSmtpClient(config, key, logger);
    ISmtpClient client = new GatedSmtpClient(
      native,
      serviceProvider.GetRequiredService<IOptionsMonitor<NotificationOption>>(),
      serviceProvider.GetRequiredService<ILogger<GatedSmtpClient>>()
    );

    // Cache the client for future requests
    this._clientCache[key] = client;
    return client;
  }
}
