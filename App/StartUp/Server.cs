using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using App.Modules;
using App.Modules.Common;
using App.StartUp.BlockStorage;
using App.StartUp.Database;
using App.StartUp.Email;
using App.StartUp.Lifecycle;
using App.StartUp.Migrator;
using App.StartUp.Options;
using App.StartUp.Options.Auth;
using App.StartUp.Options.Logging;
using App.StartUp.Options.Metrics;
using App.StartUp.Options.Traces;
using App.StartUp.Registry;
using App.StartUp.Services;
using App.StartUp.Services.Swagger;
using App.Utility;
using CSharp_Result;
using FluentValidation;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;
using Npgsql;
using OpenTelemetry.Resources;
using StackExchange.Redis.Extensions.Core.Abstractions;
using Utils = App.Utility.Utils;

namespace App.StartUp;

public class Server(
  IOptionsMonitor<List<CorsOption>> cors,
  IOptionsMonitor<AppOption> app,
  IOptionsMonitor<MetricOption> metrics,
  IOptionsMonitor<LogsOption> logs,
  IOptionsMonitor<TraceOption> trace,
  IOptionsMonitor<ErrorPortalOption> errorPortal,
  IOptionsMonitor<Dictionary<string, BlockStorageOption>> store,
  IOptionsMonitor<Dictionary<string, HttpClientOption>> http,
  IOptionsMonitor<AuthOption> auth,
  IOptionsMonitor<Dictionary<string, CacheOption>> cache,
  IOptionsMonitor<Dictionary<string, SmtpOption>> smtp,
  IOptionsMonitor<BrandOptions> brand
)
{
  // observability.md §2: the app sets NONE of the where-from keys and does not
  // set service.name. Alloy stamps landscape/platform/service/module and the
  // service.* keys from the pod labels; the pod identity (k8s.pod.uid, ...)
  // arrives through the standard OTEL_RESOURCE_ATTRIBUTES env, which the
  // default resource detectors already read.
  private void ConfigureResourceBuilder(ResourceBuilder r)
  {
    var a = app.CurrentValue;
    r.AddEnvironmentVariableDetector()
      .AddAttributes(
        [
          new("atomicloud.version", a.Version),
          new("atomicloud.template", "dotnet"),
          new("atomicloud.execution_mode", a.Mode),
        ]
      );
  }

  public void Start(string landscape, string[] args)
  {
    // domain-layer text (transactions, ledger accounts) reads the brand name from here
    global::Domain.Brand.Name = brand.CurrentValue.Name;

    var meter = $"{app.CurrentValue.Platform}.{app.CurrentValue.Service}.{app.CurrentValue.Module}";

    var builder = WebApplication.CreateBuilder(args);

    builder
      .Configuration.AddYamlFile("Config/settings.yaml", optional: false, reloadOnChange: true)
      .AddYamlFile($"Config/settings.{landscape}.yaml", optional: true, reloadOnChange: true)
      .AddEnvironmentVariables(prefix: "Atomi_")
      .AddEnvironmentVariables(prefix: "NITRITE_");

    var pii = builder.Configuration.GetSection(PiiOption.Key).Get<PiiOption>() ?? new PiiOption();
    if (!string.IsNullOrWhiteSpace(pii.ReferenceKey))
      global::Domain.Pii.PiiSubject.UseKey(pii.ReferenceKey);
    // the connection address in the audit table is only taken from X-Forwarded-For
    // when the direct peer is a configured proxy; the default trusts nobody
    builder.Services.Configure<ForwardedHeadersOptions>(o =>
    {
      o.ForwardedHeaders = ForwardedHeaders.XForwardedFor;
      foreach (var p in pii.KnownProxies)
        o.KnownProxies.Add(IPAddress.Parse(p));
      foreach (var n in pii.KnownNetworks)
      {
        var parts = n.Split('/', 2);
        o.KnownNetworks.Add(new Microsoft.AspNetCore.HttpOverrides.IPNetwork(IPAddress.Parse(parts[0]), int.Parse(parts[1])));
      }
    });

    // builder.Logging.ClearProviders();
    builder.Logging.AddOpenTelemetry(o =>
    {
      var b = ResourceBuilder.CreateDefault();
      this.ConfigureResourceBuilder(b);
      o.SetResourceBuilder(b);
      o.AddLogsService(logs);
    });

    var services = builder.Services;

    services.AddStartupOptions();
    services.AddHttpContextAccessor();

    // The app owns SIGTERM (ZINC-04): no ConsoleLifetime, bounded host shutdown
    services.AddSingleton<DrainState>();
    services.AddSingleton<IHostLifetime, NoopHostLifetime>();
    services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(10));

    // Allow for ContentInspector to be available.
    services
      .AddMimeDetectionService()
      .AddScoped<IFileValidator, FileValidator>()
      .AutoTrace<IFileValidator>();

    services.AddSingleton(new Instrumentation(app, meter));

    services
      .AddProblemDetailsService(errorPortal.CurrentValue, app.CurrentValue)
      .AddValidatorsFromAssembly(Assembly.GetExecutingAssembly());
    // PiiMaskingFilter: staff see customers' personal data masked on every endpoint
    services.AddControllers(o => o.Filters.Add<App.Modules.Pii.PiiMaskingFilter>());

    services.AddEndpointsApiExplorer();
    services
      .AddApiVersioning(options =>
      {
        options.ReportApiVersions = true;
      })
      .AddApiExplorer(options =>
      {
        options.GroupNameFormat = "'v'VVV";
      });

    services.AddSwaggerService(auth.CurrentValue);

    // Http Client
    services.AddHttpClientService(http.CurrentValue);

    // Cors Services
    services.AddCorsService(cors.CurrentValue);

    // OTEL configuration
    services
      .AddOpenTelemetry()
      .ConfigureResource(this.ConfigureResourceBuilder)
      .AddMetricService(metrics, meter)
      .AddTraceService(trace);

    // Database Configurations
    services
      .AddSingleton<DatabaseMigrator>()
      .AddDbContext<MainDbContext>()
      .AddHostedService<DbMigratorHostedService>();

    // Cache Configurations
    services.AddCache(cache.CurrentValue).AddMemoryCache();
    // bounded fail-open breaker for accelerator reads (MAIN cache only; the STREAM
    // cache is durable signalling and stays on its own dependency)
    services.AddSingleton<CacheBreaker>();
    services.AddSingleton<IAcceleratorStore>(sp =>
      new RedisAcceleratorStore(
        sp.GetRequiredService<IOptionsMonitor<Dictionary<string, CacheOption>>>().CurrentValue[
          Caches.Main
        ]
      )
    );
    services.AddSingleton(sp => new AcceleratorCache(
      sp.GetRequiredService<IAcceleratorStore>(),
      sp.GetRequiredService<CacheBreaker>(),
      shared: new RedisPendingStore(
        () => sp.GetRequiredService<IRedisClientFactory>().GetRedisClient(Caches.Stream).Db0.Database
      )
    ));
    services.AddSingleton<IAcceleratorCache>(sp => sp.GetRequiredService<AcceleratorCache>());
    services.AddHostedService<AcceleratorPendingRefresher>();

    // Block Storage Configuration
    services
      .AddBlockStorage(store.CurrentValue)
      .AddSingleton<BlockStorageMigrator>()
      .AddHostedService<BlockStorageHostedService>()
      .AddTransient<IFileRepository, FileRepository>()
      .AutoTrace<IFileRepository>();

    // SMTP Configuration
    services.AddSmtp(smtp.CurrentValue);
    services.AddSingleton<IEmailRenderer, EmailRenderer>()
      .AutoTrace<IEmailRenderer>();

    // Auth Service Configuration
    if (auth.CurrentValue.Enabled)
      services.AddAuthService(auth.CurrentValue);


    services.AddScoped<ITokenDataExtractor, TokenDataExtractor>().AutoTrace<ITokenDataExtractor>();
    services.AddDomainServices(app.CurrentValue.EnablePaymentWorkers);
    /*----------------------------------------*/
    // Pipeline
    var webapp = builder.Build();
    // one closing buffer for every multi-slot reader and the buying guard (multi-slot plan §4.2)
    Domain.Booking.BookingSlotRules.ClosingBuffer = TimeSpan.FromMinutes(
      webapp.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<BookingOption>>().Value.SlotClosingBufferMinutes
    );

    if (app.CurrentValue.GenerateConfig)
      lock (Utils.OptionSchemaGate)
        File.WriteAllText("Config/schema.json", Utils.OptionSchema.ActualSchema.ToJson());

    switch (app.CurrentValue.Mode)
    {
      case "Migration":
        webapp.Logger.LogInformation("Starting in Migration Mode...");
        this.StartMigration(webapp).Wait();
        break;
      case "Server":
        webapp.Logger.LogInformation("Starting in Server Mode...");
        this.StartServer(webapp);
        break;
      default:
        throw new ApplicationException($"Unknown mode: {app.CurrentValue.Mode}");
    }
  }

  private async Task StartMigration(WebApplication app)
  {
    // Job shutdown contract (diene-corpus cache-and-drain.md §2): SIGTERM cancels the
    // running migration (Npgsql cancels the command, Postgres rolls the migration back),
    // the DB pool is closed (Postgres Terminate) and the Job pod exits with 143. The Job's
    // readiness signal is a file (MigrationReadiness): present while the run can take
    // SIGTERM, removed first thing on SIGTERM (report not-ready), then the cancel.
    var readiness = MigrationReadiness.FromEnvironment();
    using var cancel = new CancellationTokenSource();
    void Stop()
    {
      readiness.MarkNotReady();
      cancel.Cancel();
    }

    using var sigterm = PosixSignalRegistration.Create(
      PosixSignal.SIGTERM,
      ctx =>
      {
        ctx.Cancel = true;
        Stop();
      }
    );
    using var sigint = PosixSignalRegistration.Create(
      PosixSignal.SIGINT,
      ctx =>
      {
        ctx.Cancel = true;
        Stop();
      }
    );
    readiness.MarkReady();

    var m1 = app.Services.GetService<DatabaseMigrator>();
    var m2 = app.Services.GetService<BlockStorageMigrator>();

    var t1 = m1?.Migrate(cancel.Token);
    var t2 = m2?.Migrate(cancel.Token);
    if (t1 is null || t2 is null)
    {
      var ex = new ApplicationException("Migrators not found");
      app.Logger.LogCritical(
        ex,
        "Migrators not resolved: {M1}, {M2}",
        t1 is not null,
        t2 is not null
      );
      throw ex;
    }

    Result<IEnumerable<Unit>>[] all;
    try
    {
      all = await Task.WhenAll(t1, t2);
    }
    catch (OperationCanceledException) when (cancel.IsCancellationRequested)
    {
      all = [];
    }
    finally
    {
      readiness.MarkNotReady();
      NpgsqlConnection.ClearAllPools(); // sends Postgres Terminate
    }

    if (cancel.IsCancellationRequested)
    {
      app.Logger.LogWarning("Migration cancelled by SIGTERM");
      Environment.ExitCode = MigrationExitCodes.Sigterm;
      return;
    }

    var a = all.ToResultOfSeq().Then(x => x.SelectMany(m => m), Errors.MapAll);
    if (a.IsSuccess())
    {
      app.Logger.LogInformation("Migrations completed successfully!");
    }
    else
    {
      var ex = a.FailureOrDefault();
      app.Logger.LogCritical(ex, "Failed to migrate");
      throw ex;
    }
  }

  private void StartServer(WebApplication webapp)
  {
    using (
      webapp.Logger.BeginScope(
        new List<KeyValuePair<string, object>>
        {
          new("app", app.CurrentValue.ToJson()),
          new("metrics", metrics.CurrentValue.ToJson()),
          new("logs", logs.CurrentValue.ToJson()),
          new("traces", trace.CurrentValue.ToJson()),
          new("cors", cors.CurrentValue.ToJson()),
        }
      )
    )
    {
      webapp.Logger.LogInformation("Configurations");
    }

    webapp.UseForwardedHeaders();
    webapp.UseExceptionHandler();

    if (errorPortal.CurrentValue.EnableExceptionResponse)
      webapp.UseDeveloperExceptionPage();

    if (app.CurrentValue.EnableSwagger)
      webapp.UseSwaggerService();
    webapp.UseDrain();
    webapp.UseCors(app.CurrentValue.DefaultCors);
    webapp.Use(
      (c, n) =>
      {
        c.Request.EnableBuffering();
        return n();
      }
    );

    if (auth.CurrentValue.Enabled)
      webapp.UseAuthService();
    webapp.MapControllers();
    webapp.MapHealth();

    Environment.ExitCode = this.RunUntilSigterm(webapp).GetAwaiter().GetResult();
  }

  // Own SIGTERM/SIGINT: not-ready + Connection: close for 5 s -> stop (5 s) ->
  // close DB pool -> close cache -> exit 0 (diene-corpus cache-and-drain.md §2)
  private async Task<int> RunUntilSigterm(WebApplication webapp)
  {
    var term = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var sigterm = PosixSignalRegistration.Create(
      PosixSignal.SIGTERM,
      ctx =>
      {
        ctx.Cancel = true;
        term.TrySetResult();
      }
    );
    using var sigint = PosixSignalRegistration.Create(
      PosixSignal.SIGINT,
      ctx =>
      {
        ctx.Cancel = true;
        term.TrySetResult();
      }
    );

    await webapp.StartAsync();
    await term.Task;
    webapp.Logger.LogInformation("SIGTERM received: draining");

    var sequence = new ShutdownSequence(
      webapp.Services.GetRequiredService<DrainState>(),
      DrainTimings.Default,
      webapp.StopAsync,
      () =>
      {
        // clear exactly the pools this process owns (its configured databases),
        // not every Npgsql pool; sends Postgres Terminate
        foreach (var db in webapp.Services.GetRequiredService<IOptionsMonitor<Dictionary<string, DatabaseOption>>>().CurrentValue.Values)
        {
          using var owned = new NpgsqlConnection(DatabaseService.ConnectionString(db));
          NpgsqlConnection.ClearPool(owned);
        }
        return Task.CompletedTask;
      },
      () =>
        // independent closers: a failure in one never skips the rest; all are reported
        Closers.RunAll(
          async () =>
          {
            if (webapp.Services.GetService<IAcceleratorStore>() is IAsyncDisposable accelerator)
              await accelerator.DisposeAsync();
          },
          async () =>
          {
            if (webapp.Services.GetService<IRedisConnectionPoolManager>() is { } signalling)
              await Task.Run(signalling.Dispose); // offloaded close of the signalling pool
          },
          async () => await webapp.DisposeAsync()
        )
    );
    return await sequence.RunAsync();
  }
}
