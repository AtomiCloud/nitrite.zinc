using System.Collections.Concurrent;
using App.StartUp.Options;
using Microsoft.Extensions.Options;

namespace App.StartUp.Smtp;

public class SmtpClientFactory(
  IServiceProvider serviceProvider,
  Dictionary<string, SmtpOption> configurations
  ) : ISmtpClientFactory, IDisposable
{
  // Lazy values + GetOrAdd: concurrent first Gets of one mailbox share ONE wrapper (and so one SDK
  // client), never two
  private readonly ConcurrentDictionary<string, Lazy<ISmtpClient>> _clientCache = [];

  public ISmtpClient Get(string key)
  {
    if (!configurations.TryGetValue(key, out var config)) throw new ApplicationException($"Mailbox not found: {key}");

    // the transport is checked where the client is built too, not only at startup
    var app = serviceProvider.GetRequiredService<IOptions<AppOption>>().Value;
    if (SmtpTransportPolicy.Violation(key, config, app.Landscape, app.SmtpRelayLandscapes) is { } violation)
      throw new ApplicationException(violation);

    var lazy = this._clientCache.GetOrAdd(
      key,
      k => new Lazy<ISmtpClient>(() => this.Build(k, config), LazyThreadSafetyMode.ExecutionAndPublication)
    );
    try
    {
      return lazy.Value;
    }
    catch
    {
      // a failed build must not stick: the next Get retries
      this._clientCache.TryRemove(new KeyValuePair<string, Lazy<ISmtpClient>>(key, lazy));
      throw;
    }
  }

  private ISmtpClient Build(string key, SmtpOption config)
  {
    // the transport only changes how a message leaves; the Notification gate always wraps it
    ISmtpClient transport = config.IsSes
      ? new SesEmailClient(config, key, serviceProvider.GetRequiredService<ILogger<SesEmailClient>>())
      : new NativeSmtpClient(config, key, serviceProvider.GetRequiredService<ILogger<NativeSmtpClient>>());
    return new GatedSmtpClient(
      transport,
      serviceProvider.GetRequiredService<IOptionsMonitor<NotificationOption>>(),
      serviceProvider.GetRequiredService<ILogger<GatedSmtpClient>>()
    );
  }

  // shutdown: release the per-mailbox SDK clients
  public void Dispose()
  {
    foreach (var (_, lazy) in this._clientCache)
      if (lazy.IsValueCreated && lazy.Value is IDisposable d)
        d.Dispose();
    this._clientCache.Clear();
  }
}
