using App.StartUp.Options.Auth;
using App.StartUp.Options.Logging;
using App.StartUp.Options.Metrics;
using App.StartUp.Options.Swagger;
using App.StartUp.Options.Traces;
using App.StartUp.Registry;
using App.StartUp.Services;
using App.Utility;
using Microsoft.Extensions.Options;

namespace App.StartUp.Options;

public static class OptionsExtensions
{
  private static readonly string[] CorsPolicies = typeof(CorsPolicies)
    .GetFields()
    .Select(x => x.GetValue(null)?.ToString())
    .Where(x => x is { Length: > 0 })
    .Select(x => x!)
    .ToArray();

  private static readonly string[] Caches = typeof(Caches)
    .GetFields()
    .Select(x => x.GetValue(null)?.ToString())
    .Where(x => x is { Length: > 0 })
    .Select(x => x!)
    .ToArray();

  private static readonly string[] BlockStorages = typeof(BlockStorages)
    .GetFields()
    .Select(x => x.GetValue(null)?.ToString())
    .Where(x => x is { Length: > 0 })
    .Select(x => x!)
    .ToArray();

  private static readonly string[] HttpClients = typeof(HttpClients)
    .GetFields()
    .Select(x => x.GetValue(null)?.ToString())
    .Where(x => x is { Length: > 0 })
    .Select(x => x!)
    .ToArray();

  private static readonly string[] SmtpProviders = typeof(SmtpProviders)
    .GetFields()
    .Select(x => x.GetValue(null)?.ToString())
    .Where(x => x is { Length: > 0 })
    .Select(x => x!)
    .ToArray();

  private static readonly string[] AuthPolicies = typeof(AuthPolicies)
    .GetFields()
    .Select(x => x.GetValue(null)?.ToString())
    .Where(x => x is { Length: > 0 })
    .Select(x => x!)
    .ToArray();

  public static IServiceCollection AddStartupOptions(this IServiceCollection services)
  {
    // Register App Options
    services
      .RegisterOption<AppOption>(AppOption.Key)
      .Validate(
        app => ProblemTypeUri.IdentityMatches(app),
        $"Option App:Platform/App:Service must be '{ProblemTypeUri.Platform}'/'{ProblemTypeUri.Service}' (the Problem identity)"
      )
      .Validate(
        app => CorsPolicies.Any(x => x == app.DefaultCors),
        "Option App:DefaultCors (Config) must be in CorsPolicies (Class)"
      )
      .Validate(
        app => SmtpTransportPolicy.RelayLandscapesShape(app.SmtpRelayLandscapes) is null,
        "Option App:SmtpRelayLandscapes entries must be lowercase landscape names (see SmtpTransportPolicy)"
      )
      // the binder silently drops null/empty entries (they would fall back to the default), so also check
      // the RAW configuration entries: a blank list item is a config error, never a quiet default
      .Validate<IConfiguration>(
        (_, cfg) =>
          SmtpTransportPolicy.RelayLandscapesRawShape(
            cfg.GetSection($"{AppOption.Key}:{nameof(AppOption.SmtpRelayLandscapes)}")
          ) is null,
        "Option App:SmtpRelayLandscapes must be a list of lowercase landscape names (no scalar, no blank or non-indexed entries)"
      );

    // Register Brand Options (name, domain, contact details, sender, logo, legal entity)
    services.RegisterOption<BrandOptions>(BrandOptions.Key);
    services
      .RegisterOption<BookingOption>(BookingOption.Key)
      // multi-slot plan §4.6: a flag without SlotAwareBuyerConfirmed (or Confirmed without the passport-key secret)
      // stops the deploy instead of running half on
      .Validate(b => b.MultiSlotConfigProblem() is null,
        "Booking:MultiSlotEnabled / PartyTogetherEnabled need SlotAwareBuyerConfirmed, which needs PassportKeySecret (>= 32 chars)");

    // Register Swagger Options
    services.RegisterOption<OpenApiOption>(OpenApiOption.Key);

    // Register CountSyncer Options
    services.RegisterOption<CountSyncerOption>(CountSyncerOption.Key);

    // Register CorsOptions
    services
      .RegisterOption<List<CorsOption>>(CorsOption.Key)
      .Validate(
        config => config.All(x => CorsPolicies.Any(f => f == x.Name)),
        "CorsOption.Name (Config File) must be in CorsPolicies (Class)"
      );

    // Register Metrics Options
    services.RegisterOption<MetricOption>(MetricOption.Key);

    // Register Logs Options
    services.RegisterOption<LogsOption>(LogsOption.Key);

    // Register Trace Options
    services.RegisterOption<TraceOption>(TraceOption.Key);

    // Register Database Configurations
    services
      .RegisterOption<Dictionary<string, DatabaseOption>>(DatabaseOption.Key)
      .Validate(
        c => c.All(x => Databases.AcceptedDatabase().Any(d => d == x.Key)),
        "DatabaseOption.Key (Config File) must be in Databases.List (Class)"
      );

    // Register Database Configurations
    services
      .RegisterOption<Dictionary<string, BlockStorageOption>>(BlockStorageOption.Key)
      .Validate(
        c => c.All(x => BlockStorages.Any(d => d == x.Key)),
        "BlockStorage.Key (Config File) must be in BlockStorages (Class)"
      )
      .Validate(
        c => c.Values.All(x => x.CredentialsConsistent),
        "BlockStorage AccessKey and SecretKey must be set together, or both empty to use the default AWS credential chain"
      );

    // Register Cache Configurations
    services
      .RegisterOption<Dictionary<string, CacheOption>>(CacheOption.Key)
      .Validate(
        c => c.All(x => Caches.Any(d => d == x.Key)),
        "Cache.Key (Config file) must be in Caches (Class)"
      )
      .Validate(
        c => c.All(x => x.Value.Endpoints.Length > 0),
        "Make sure all Cache Endpoints, 'Cache.<name>.Endpoints' (Config File), has more than 1 element"
      );

    // Register HttpClients
    services
      .RegisterOption<Dictionary<string, HttpClientOption>>(HttpClientOption.Key)
      .Validate(
        c => c.All(x => HttpClients.Any(d => d == x.Key)),
        "HttpClient.Key (Config File) must be in HttpClients (Class)"
      );

    // Register Error Portal Configurations
    services
      .RegisterOption<ErrorPortalOption>(ErrorPortalOption.Key)
      .Validate<IOptions<AppOption>>(
        (o, app) => ErrorPortalOption.IsValidOrigin(o.Url, app.Value.Landscape),
        "ErrorPortal:Url must be an https origin (http only in the local landscape) with no path, query or fragment"
      );

    // Register Auth Configurations
    services
      .RegisterOption<AuthOption>(AuthOption.Key)
      .Validate(
        c => c.Settings?.Policies?.All(x => AuthPolicies.Any(d => d == x.Key)) ?? true,
        "Auth.Settings.Policies.Key (Config File) must be in AuthPolicies (Class)"
      );

    // Encryption Configurations
    services
      .RegisterOption<EncryptionOption>(EncryptionOption.Key)
      .Validate(e => e.IsSet, EncryptionOption.MissingMessage)
      .Validate(
        e => !e.IsSet || e.IsValidKeyLength,
        "Encryption:Secret must be exactly 16, 24 or 32 bytes long (an AES key); fix Atomi_Encryption__Secret"
      );

    // Payment Configuration
    services
      .RegisterOption<PaymentOption>(PaymentOption.Key)
      .Validate<IOptions<Dictionary<string, HttpClientOption>>, IOptions<AppOption>>(
        (p, http, app) => AirwallexEndpointPolicy.Violation(p, http.Value, app.Value.Landscape) is null,
        "Payment:Airwallex endpoint must match HttpClient:Airwallex and be sandbox/local (see AirwallexEndpointPolicy)"
      )
      .Validate(PaymentOption.CardTokenKeyIsSet, PaymentOption.CardTokenKeyMessage)
      .Validate(PaymentOption.CardHasProvider, PaymentOption.CardNeedsAirwallexMessage)
      .Validate(PaymentOption.PayNowHasProvider, PaymentOption.PayNowNeedsAirwallexMessage)
      .Validate(PaymentOption.PayNowTtlInRange, PaymentOption.PayNowTtlMessage);

    // Register Terminator Options
    services.RegisterOption<TerminatorOption>(TerminatorOption.Key);
    services.RegisterOption<KtmbCheckOption>(KtmbCheckOption.Key);

    // Logto account deletion on erasure: validated only when Enabled (fails fast at startup)
    services.RegisterLogtoUserDeletionOption();

    // Register Recovery Options
    services.RegisterOption<RecoveryOption>(RecoveryOption.Key);

    // Register Withdrawal Options
    services.RegisterOption<WithdrawalOption>(WithdrawalOption.Key);

    // Notification effects are default-deny (ZINC-N03)
    services
      .RegisterOption<NotificationOption>(NotificationOption.Key)
      .Validate<IOptions<AppOption>>(
        (n, app) => NotificationPolicy.Violation(n, app.Value.Landscape) is null,
        "Notification binding is not allowed for this landscape (see NotificationPolicy)"
      );

    // Register SMTP Options
    services.AddSingleton<IValidateOptions<Dictionary<string, SmtpOption>>, SmtpOptionsValidator>();
    // register + conditional-schema rewrite are ONE step on the shared process-wide schema (see Utils.OptionSchemaGate)
    OptionsBuilder<Dictionary<string, SmtpOption>> smtp;
    lock (Utils.OptionSchemaGate)
    {
      smtp = services.RegisterOption<Dictionary<string, SmtpOption>>(SmtpOption.Key);
      SmtpOptionSchema.Apply(Utils.OptionSchema.Definitions[SmtpOption.Key]);
    }

    smtp
      .Validate(
        c => c.All(x => SmtpProviders.Any(d => d == x.Key)),
        "Smtp.Key (Config File) must be in SmtpProviders (Class)"
      )
      .Validate<IOptions<AppOption>>(
        (c, app) => SmtpTransportPolicy.Violation(c, app.Value.Landscape, app.Value.SmtpRelayLandscapes) is null,
        "Smtp hosts must be loopback catchers and Ses is not allowed outside a relay landscape (App:SmtpRelayLandscapes, see SmtpTransportPolicy)"
      );

    return services;
  }
}
