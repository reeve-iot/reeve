using System.Security.Cryptography;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.OpenApi;
using Npgsql;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Serilog;
using Reeve.Api;
using Reeve.Api.Pools;
using Reeve.Api.Workloads;
using Reeve.Api.Hubs;
using Reeve.Api.Realtime;
using Reeve.Api.Services;
using Reeve.Api.Authentication;
using Reeve.Api.ClusterHost;
using Reeve.Cluster;
using Reeve.Cluster.AspNetCore;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Application.Authorization;
using Reeve.Application.Bootstrap;
using Reeve.Application.Devices;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.RateLimiting;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Automations;
using Reeve.PluginAbstractions;
using Reeve.Infrastructure.Bootstrap;
using Reeve.Infrastructure.Cluster.HostWindow;
using Reeve.Infrastructure.OrleansStore;
using Reeve.Infrastructure.Plugins.Pools.ClusterStore;
using Reeve.Infrastructure.Discovery;
using Reeve.Infrastructure.HealthChecks;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Locks;
using Reeve.Workloads.DependencyInjection;
using StackExchange.Redis;

using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Observability;
using Reeve.Infrastructure.Plugins;
using Reeve.Api.Configuration;
using Reeve.Api.Diagnostics;
using Reeve.Api.ExceptionHandling;
using Reeve.Api.Http;
using Reeve.Api.Logging;
using Reeve.Api.Routing;
using Reeve.Api.Telemetry;
using ReeveWorkflow.EntityFrameworkCore;
using Microsoft.Extensions.Options;

var cliSafeMode = args.Contains("--safe-mode", StringComparer.OrdinalIgnoreCase);
var failBootForTesting = args.Contains("--fail-boot", StringComparer.OrdinalIgnoreCase);
var hangStartupForTesting = args.Contains("--hang-startup", StringComparer.OrdinalIgnoreCase);
var rollFromIndex = Array.FindIndex(args, argument => string.Equals(argument, "--roll-from-for-testing", StringComparison.OrdinalIgnoreCase));
if (rollFromIndex >= 0 && (rollFromIndex + 1 >= args.Length || args[rollFromIndex + 1].StartsWith("--", StringComparison.Ordinal)))
{
    throw new ArgumentException("--roll-from-for-testing needs an X.Y.Z value.");
}

var rollFromForTesting = rollFromIndex >= 0 ? args[rollFromIndex + 1] : null;
const string migrateOnlyFlag = "--migrate-only";
const string degradedTag = "degraded";
var joinsCluster = !args.Contains(migrateOnlyFlag) && !args.Contains(CompilationSweepCommand.Flag);
var sweepReport = args.Contains(CompilationSweepCommand.Flag) ? CompilationSweepCommand.ClaimStandardOutput() : null;
var clusterCommandOutput = ClusterSkipCommand.IsRequested(args) || ClusterFloorCommand.IsRequested(args)
    ? CompilationSweepCommand.ClaimStandardOutput()
    : null;

var builder = WebApplication.CreateBuilder(args);
var managedDirectory = ManagedBootRefusal.Guard(
    () => builder.Configuration.AddManagedDirectory(),
    Console.Error,
    ManagedBootRefusal.ExitsProcess(watchdogEnabled: false),
    Environment.Exit)!;
builder.Services.AddSingleton(managedDirectory);
var managedSecrets = builder.Configuration.AddSecretFiles();
builder.Services.AddSingleton(managedSecrets);

builder.Configuration.AddJsonFile("appsettings.override.json", optional: true, reloadOnChange: false);

ThreadPoolFloorOptions.Apply(
    builder.Configuration.GetSection(ThreadPoolFloorOptions.SectionName).Get<ThreadPoolFloorOptions>() ?? new ThreadPoolFloorOptions());

var knownSecrets = new KnownSecretRegistry(
    builder.Configuration.GetSection("Observability:KnownSecrets").Get<KnownSecretRegistryOptions>() ?? new KnownSecretRegistryOptions());
foreach (var bootSecret in managedSecrets.Values) knownSecrets.RegisterPermanent(bootSecret);
using var configuredSecretsRegistration = Reeve.Api.Configuration.ConfiguredSecretRegistration.Track(builder.Configuration, knownSecrets);
builder.Services.AddSingleton(knownSecrets);
builder.Services.AddSingleton<Reeve.Application.Abstractions.IKnownSecretRegistry>(knownSecrets);

builder.Services.AddSingleton<IRecoveryReplicaIdentity>(
    new RecoveryReplicaIdentity(SafeModeBootstrap.ResolveReplicaId(builder.Configuration)));

var bootstrapOptions = builder.Configuration.GetSection(BootstrapOptions.SectionName).Get<BootstrapOptions>()
    ?? new BootstrapOptions();

var startupLogBuffer = new StartupLogBuffer(capacity: 200);
builder.Services.AddSingleton(startupLogBuffer);

var diagnosticsBufferEnabled = !builder.Environment.IsProduction();
var diagMaxLines = builder.Configuration.GetValue<int?>("Diagnostics:LogBuffer:MaxLines")
    ?? DiagnosticsLogBuffer.DefaultMaxLines;
var diagMaxBytes = builder.Configuration.GetValue<long?>("Diagnostics:LogBuffer:MaxBytes")
    ?? DiagnosticsLogBuffer.DefaultMaxBytes;
var diagnosticsLogBuffer = new DiagnosticsLogBuffer(diagMaxLines, diagMaxBytes);
builder.Services.AddSingleton(diagnosticsLogBuffer);
builder.Services.AddHostedService<ReplicaLogsRelayHandler>();

var primaryConnectionString = builder.Configuration.GetConnectionString("PrimaryDatabase");
var postgresWait = PostgresStartupWait.ReadWait(builder.Configuration);
if (!string.IsNullOrWhiteSpace(primaryConnectionString) && clusterCommandOutput is null && sweepReport is null)
{
    try
    {
        await PostgresStartupWait.WaitAsync(primaryConnectionString, postgresWait, Console.Error, TimeProvider.System);
    }
    catch (PostgresStartupWaitExpiredException ex)
    {
        Console.Error.WriteLine($"[safe-mode] Boot failed, not counted toward safe mode: {ex.Message}");
        if (!bootstrapOptions.WatchdogEnabled)
        {
            throw;
        }
        Environment.Exit(75);
    }
}

var bootStateAtStartup = await SafeModeBootstrap.ReadBootStateAtStartupAsync(builder.Configuration);
var autoEngageSafeMode = bootStateAtStartup.ConsecutiveFailures >= bootstrapOptions.AutoEngageThreshold;
var safeModeReason = cliSafeMode
    ? "Engaged via --safe-mode CLI flag."
    : autoEngageSafeMode
        ? $"Auto-engaged after {bootStateAtStartup.ConsecutiveFailures} consecutive boot failures."
        : null;
var safeModeState = new SafeModeState(
    cliSafeMode || autoEngageSafeMode, safeModeReason, autoEngaged: !cliSafeMode && autoEngageSafeMode);
builder.Services.AddSingleton<ISafeModeState>(safeModeState);

if (safeModeState.IsActive)
{
    Console.Error.WriteLine($"[safe-mode] Engaged. {safeModeState.Reason}");
}

var errorReporting = builder.AddReeveErrorReporting();

builder.Host.UseSerilog((context, services, configuration) =>
{
    var sinksConfiguration = new LoggerConfiguration()
        .MinimumLevel.Verbose()
        .ReadFrom.Configuration(SerilogConfigurationSplit.ForConfiguredSinks(context.Configuration))
        .ReadFrom.Services(services)
        .WriteTo.Sink(new StartupLogBufferSink(startupLogBuffer, knownSecrets));
    if (diagnosticsBufferEnabled)
        sinksConfiguration.WriteTo.Sink(new DiagnosticsLogBufferSink(diagnosticsLogBuffer, knownSecrets));
    if (errorReporting.Backend.Enabled)
        sinksConfiguration.WriteTo.Sentry(sentry =>
        {
            sentry.MinimumEventLevel = Serilog.Events.LogEventLevel.Error;
            sentry.MinimumBreadcrumbLevel = Serilog.Events.LogEventLevel.Information;
        });
    var configuredSinks = sinksConfiguration.CreateLogger();

    configuration
        .ReadFrom.Configuration(SerilogConfigurationSplit.ForRoot(context.Configuration))
        .Filter.ByExcluding(ExpectedLogNoiseFilter.IsExpected)
        .Enrich.FromLogContext()
        .WriteTo.Sink(new KnownSecretMaskingSink(configuredSinks, knownSecrets));
}, preserveStaticLogger: true);

var otlpMetricsEndpoint = TelemetryConfig.NormalizeOtlpEndpoint(builder.Configuration["OpenTelemetry:MetricsEndpoint"]);
var otlpTracesEndpoint = TelemetryConfig.NormalizeOtlpEndpoint(builder.Configuration["OpenTelemetry:TracesEndpoint"]);
var enableRedisTracing = builder.Configuration.GetValue<bool?>("OpenTelemetry:EnableRedisInstrumentation") ?? false;
var prometheusEnabled = TelemetryConfig.PrometheusEnabled(builder.Configuration);
var metricCardinalityLimit = builder.Configuration.GetValue<int?>("OpenTelemetry:MetricCardinalityLimit");

builder.Services.AddSingleton<DomainMetrics>();
builder.Services.AddSingleton<AnalyticsMetrics>();

builder.Services.AddOpenTelemetry()
    .ConfigureResource(r => r.AddService(
        serviceName: "Reeve.Api",
        serviceVersion: typeof(Program).Assembly.GetName().Version?.ToString() ?? "0.0.0"))
    .WithMetrics(metrics =>
    {
        metrics.AddReeveHostMetrics(metricCardinalityLimit);

        metrics.AddReeveOtlpMetricsExporter(otlpMetricsEndpoint);

        if (prometheusEnabled)
        {
            metrics.AddPrometheusExporter();
        }
    });

builder.Services.AddReeveTracing(otlpTracesEndpoint, enableRedisTracing, knownSecrets);

builder.Services.AddExceptionHandler<DomainExceptionHandler>();
builder.Services.AddReeveControllers();
builder.Services.AddReeveResponseCompression();
builder.Services.AddSingleton<Reeve.Api.Http.LeanDeviceListWriter>();
builder.Services.AddProblemDetails(options =>
{
    options.CustomizeProblemDetails = context =>
    {
        context.ProblemDetails.Instance = context.HttpContext.Request.Path;
        context.ProblemDetails.Extensions["traceId"] = context.HttpContext.TraceIdentifier;
    };
});
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<Reeve.Application.Abstractions.IAcknowledgedWriteFollowUp, Reeve.Api.Http.ResponseCompletedFollowUp>();
builder.Services.AddScoped<ICurrentUserAccessor, HttpContextCurrentUserAccessor>();
var authRateLimitPermit = builder.Configuration.GetValue<int?>("RateLimiting:Auth:PermitLimit") ?? 10;
var authRateLimitWindowSeconds = builder.Configuration.GetValue<int?>("RateLimiting:Auth:WindowSeconds") ?? 60;
var blueprintSyncRateLimitPermit = builder.Configuration.GetValue<int?>("RateLimiting:BlueprintSync:PermitLimit") ?? 1;
var blueprintSyncRateLimitWindowSeconds = builder.Configuration.GetValue<int?>("RateLimiting:BlueprintSync:WindowSeconds") ?? 60;

var concurrencyMaxRequests = builder.Configuration.GetValue<int?>("RateLimiting:Concurrency:MaxConcurrentRequests") ?? 80;
var concurrencyQueueLimit = builder.Configuration.GetValue<int?>("RateLimiting:Concurrency:QueueLimit") ?? 0;

builder.Services.AddRateLimiter(options =>
{
    static RateLimitPartition<string> Shared(HttpContext context, string policy, string partition, int permitLimit, TimeSpan window)
    {
        var storage = context.RequestServices.GetRequiredService<IRateLimitStorage>();
        var storageOptions = context.RequestServices.GetRequiredService<IOptions<RateLimitingStorageOptions>>().Value;
        var clock = context.RequestServices.GetRequiredService<ISystemClock>();
        var timeProvider = context.RequestServices.GetRequiredService<TimeProvider>();
        return RateLimitingExtensions.GetDistributedFixedWindowPartition(
            storage, storageOptions, clock, timeProvider, policy, partition, permitLimit, window);
    }

    static string UserOrAnonymous(HttpContext context) =>
        context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
            ?? context.User.FindFirst("sub")?.Value
            ?? "anonymous";

    static string UserOrClient(HttpContext context) =>
        context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
            ?? context.User.FindFirst("sub")?.Value
            ?? $"anonymous:{ClientAddress(context)}";

    static string ClientAddress(HttpContext context) => ClientAddressKey.From(context.Connection.RemoteIpAddress);

    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
    {
        var path = context.Request.Path.Value ?? string.Empty;
        if ((path.StartsWith("/health", StringComparison.OrdinalIgnoreCase) && !HealthDetailsAccess.CarriesCredential(context))
            || path.StartsWith("/metrics", StringComparison.OrdinalIgnoreCase))
        {
            return RateLimitPartition.GetNoLimiter("health-and-metrics");
        }

        return RateLimitPartition.GetConcurrencyLimiter("global-concurrency", _ => new ConcurrencyLimiterOptions
        {
            PermitLimit = concurrencyMaxRequests,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            QueueLimit = concurrencyQueueLimit,
        });
    });

    options.OnRejected = async (context, cancellationToken) =>
    {
        context.HttpContext.Response.Headers.RetryAfter = "1";
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            context.HttpContext.Response.Headers.RetryAfter =
                ((int)retryAfter.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        await Task.CompletedTask;
    };
    options.AddPolicy("auth", context =>
        Shared(context, "auth", ClientAddress(context), authRateLimitPermit, TimeSpan.FromSeconds(authRateLimitWindowSeconds)));
    options.AddPolicy("webhooks", context =>
        Shared(context, "webhooks", context.GetRouteValue("webhookId")?.ToString() ?? "global", 5, TimeSpan.FromSeconds(10)));
    options.AddPolicy("blueprints-sync", context =>
        Shared(context, "blueprints-sync", context.GetRouteValue("id")?.ToString() ?? "global",
            blueprintSyncRateLimitPermit, TimeSpan.FromSeconds(blueprintSyncRateLimitWindowSeconds)));
    options.AddPolicy("widgets-sync", context =>
        Shared(context, "widgets-sync", context.GetRouteValue("id")?.ToString() ?? "global", 1, TimeSpan.FromSeconds(60)));

    options.AddPolicy("discovery-scan", context =>
        Shared(context, "discovery-scan", UserOrAnonymous(context), 5, TimeSpan.FromHours(1)));

    options.AddPolicy("pat-create", context =>
        Shared(context, "pat-create", UserOrAnonymous(context), 5, TimeSpan.FromHours(1)));

    options.AddPolicy("password-change", context =>
        Shared(context, "password-change", UserOrAnonymous(context), 5, TimeSpan.FromMinutes(15)));

    options.AddPolicy("step-up-password", context =>
        Shared(context, "step-up-password", UserOrAnonymous(context), 5, TimeSpan.FromMinutes(15)));

    options.AddPolicy("blueprints-validate-all", context =>
        Shared(context, "blueprints-validate-all", UserOrClient(context), 1, TimeSpan.FromMinutes(1)));

    options.AddPolicy("plugin-sync", context =>
        Shared(context, "plugin-sync", UserOrClient(context), 10, TimeSpan.FromHours(1)));

    options.AddPolicy("2fa-verify", context =>
        Shared(context, "2fa-verify", ClientAddress(context), 100, TimeSpan.FromMinutes(1)));

    options.AddPolicy("2fa-enroll-verify", context =>
        Shared(context, "2fa-enroll-verify", UserOrClient(context), 10, TimeSpan.FromHours(1)));

    options.AddPolicy("2fa-step-up", context =>
        Shared(context, "2fa-step-up", UserOrAnonymous(context), 30, TimeSpan.FromHours(1)));

    options.AddPolicy("secrets-bind", context =>
        Shared(context, "secrets-bind", UserOrAnonymous(context), 60, TimeSpan.FromHours(1)));

    options.AddPolicy("2fa-webauthn-verify", context =>
        Shared(context, "2fa-webauthn-verify", ClientAddress(context), 100, TimeSpan.FromMinutes(1)));

    options.AddPolicy("2fa-webauthn-enroll-verify", context =>
        Shared(context, "2fa-webauthn-enroll-verify", UserOrClient(context), 10, TimeSpan.FromHours(1)));
});
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("reeve", new OpenApiInfo { Title = "Reeve API", Version = "1.0.0" });

    c.SchemaFilter<Reeve.Api.Swagger.RecordParameterValidationSchemaFilter>();

    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Description = "Enter a personal access token (pat_...) without the 'Bearer ' prefix. Browser sessions use the session cookie.",
        Name = "Authorization",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
    });

    c.AddSecurityRequirement(document => new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecuritySchemeReference("Bearer", hostDocument: document, externalResource: null),
            []
        }
    });

    var apiXmlFile = $"{typeof(Program).Assembly.GetName().Name}.xml";
    var apiXmlPath = Path.Combine(AppContext.BaseDirectory, apiXmlFile);
    c.IncludeXmlComments(apiXmlPath);

    var contractsXmlFile = "Reeve.Contracts.xml";
    var contractsXmlPath = Path.Combine(AppContext.BaseDirectory, contractsXmlFile);
    if (File.Exists(contractsXmlPath))
    {
        c.IncludeXmlComments(contractsXmlPath);
    }

    var apiContractsXmlPath = Path.Combine(AppContext.BaseDirectory, "Reeve.Api.Contracts.xml");
    if (File.Exists(apiContractsXmlPath))
    {
        c.IncludeXmlComments(apiContractsXmlPath);
    }
});
builder.Services.AddSignalR().AddReeveRedisBackplane();
builder.Services.AddHostedService<Reeve.Api.Workloads.WorkloadReauthSweepService>();
builder.Services.AddSingleton<Reeve.Api.Flows.FlowSubmitRouter>();
builder.Services.AddHostedService<Reeve.Api.Flows.FlowSubmitRelayHandlers>();
builder.Services.AddSingleton<IUserIdProvider, NameIdentifierUserIdProvider>();
builder.Services.AddSingleton<IUserConnectionRegistry, UserConnectionRegistry>();
builder.Services.AddSingleton<Reeve.Api.Hubs.CredentialConnectionRegistry>();
builder.Services.AddSingleton<Reeve.Api.Hubs.AdminConnectionRegistry>();
builder.Services.AddAdminPermissionRevalidationOptions(builder.Configuration);
builder.Services.AddScoped<Reeve.Api.Hubs.IAdminPermissionLookup, Reeve.Api.Hubs.DatabaseAdminPermissionLookup>();
builder.Services.AddHostedService<Reeve.Api.Hubs.AdminPermissionRevalidationService>();
builder.Services.AddSingleton<Reeve.Application.Authentication.IHubCredentialRevocationNotifier, Reeve.Api.Hubs.HubCredentialRevocationNotifier>();
builder.Services.AddHostedService<Reeve.Api.Hubs.HubCredentialRevocationListener>();
builder.Services.AddOptions<Reeve.Api.Hubs.HubCredentialRevalidationOptions>()
    .Bind(builder.Configuration.GetSection("SignalR:CredentialRevalidation"))
    .Validate(options => options.Interval >= TimeSpan.FromSeconds(1) && options.Interval <= TimeSpan.FromDays(30), "SignalR credential revalidation interval must be between one second and thirty days.")
    .ValidateOnStart();
builder.Services.AddScoped<Reeve.Api.Hubs.IHubCredentialStateSource, Reeve.Api.Hubs.DatabaseHubCredentialStateSource>();
builder.Services.AddScoped<Reeve.Api.Hubs.HubCredentialRevalidationService>();
builder.Services.AddHostedService<Reeve.Api.Hubs.HubCredentialRevalidationHostedService>();
builder.Services.AddSingleton<IDeviceRealtimeNotifier, SignalRDeviceRealtimeNotifier>();
builder.Services.AddScoped<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingDeltaNotifier, Reeve.Api.Realtime.DeviceModelFindingDeltaNotifier>();
builder.Services.AddSingleton<ILogicalDeviceRealtimeNotifier, SignalRLogicalDeviceRealtimeNotifier>();
builder.Services.AddSingleton<Reeve.Application.Alerts.IAlertChangeNotifier, Reeve.Api.Realtime.SignalRAlertChangeNotifier>();
builder.Services.AddSingleton<Reeve.Workloads.Abstractions.IWorkloadStatusRealtimeNotifier, Reeve.Api.Realtime.SignalRWorkloadStatusRealtimeNotifier>();
ManagedBootRefusal.Guard(
    () => builder.Services.AddInfrastructure(builder.Configuration, builder.Environment, args.Contains(migrateOnlyFlag)),
    Console.Error,
    ManagedBootRefusal.ExitsProcess(bootstrapOptions.WatchdogEnabled),
    Environment.Exit);
E2ESurface.AddWhenDeclared(builder.Services, builder.Environment, AppContext.BaseDirectory);
builder.Services.AddOrleansStore();
builder.Services.AddPoolClusterStore();

var startupWatchdog = new StartupWatchdog(TimeProvider.System);
builder.Services.AddSingleton(startupWatchdog);
if (rollFromForTesting is not null)
{
    builder.Services.AddSingleton(sp => new HostWindowIdentity(
        sp.GetRequiredService<Reeve.Application.Versioning.IAppVersionProvider>().InformationalVersion, rollFromForTesting, joinsCluster));
}

builder.Services.AddReeveClusterHost(builder.Configuration, startupWatchdog, args.Contains(migrateOnlyFlag), joinsCluster);
builder.Services.AddBackendSilo(builder.Configuration);
builder.Services.AddHubCredentialTracking();
builder.Services.AddScoped<Reeve.Api.Controllers.ISystemStatusWorkloadVolumeStatusReader,
    Reeve.Api.Controllers.SystemStatusWorkloadVolumeStatusReader>();
builder.Services.AddSingleton(sp => new Reeve.Api.Controllers.SystemStatusWorkloadVolumes(
    sp.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System,
    sp.GetRequiredService<ILogger<Reeve.Api.Controllers.SystemStatusWorkloadVolumes>>()));

builder.Services.AddSingleton<DiscoveryHealthCheck>();
builder.Services.AddSingleton<IAutomationNotificationService, AutomationNotificationService>();
builder.Services.AddSingleton<Reeve.Api.Realtime.SignalRBabyMonitorMessageSender>();
builder.Services.AddSingleton<Reeve.Application.BabyMonitor.IBabyMonitorMessageSender>(sp => sp.GetRequiredService<Reeve.Api.Realtime.SignalRBabyMonitorMessageSender>());
builder.Services.AddSingleton<IWorkflowExecutionNotifier, Reeve.Api.Services.WorkflowExecutionNotifier>();
builder.Services.AddWorkflowWatcherServices();
builder.Services.AddSingleton<Reeve.Application.Automations.IWorkflowDebugNotifier, Reeve.Api.Services.WorkflowDebugNotifier>();
builder.Services.Configure<SecurityHeadersOptions>(builder.Configuration.GetSection(SecurityHeadersOptions.SectionName));

var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
if (allowedOrigins.Length > 0)
{
    builder.Services.AddCors(options =>
    {
        options.AddPolicy("AllowConfiguredOrigins", policy =>
        {
            policy
                .WithOrigins(allowedOrigins)
                .WithMethods("GET", "POST", "PUT", "DELETE", "PATCH", "OPTIONS")
                .WithHeaders("Authorization", "Content-Type", "Prefer")
                .WithExposedHeaders(Reeve.Api.Controllers.WorkflowExecutionsController.AppliedFiltersHeader)
                .AllowCredentials();
        });
    });
}

builder.Services
    .AddHealthChecks()
    .AddAsyncCheck("postgresql", async () =>
    {
        var connectionString = builder.Configuration.GetConnectionString("PrimaryDatabase");

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return HealthCheckResult.Unhealthy("PrimaryDatabase connection string is not configured.");
        }

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();

        return HealthCheckResult.Healthy("PostgreSQL connection established.");
    }, tags: ["ready"])
    .AddAsyncCheck("postgresql-replica", async () =>
    {
        var replicaConnectionString = builder.Configuration.GetConnectionString("ReplicaDatabase");

        if (string.IsNullOrWhiteSpace(replicaConnectionString))
        {
            return HealthCheckResult.Healthy("No read-replica configured; reads use the primary.");
        }

        await using var connection = new NpgsqlConnection(replicaConnectionString);
        await connection.OpenAsync();

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT pg_is_in_recovery();";
        var inRecovery = await command.ExecuteScalarAsync() as bool? ?? false;

        return inRecovery
            ? HealthCheckResult.Healthy("Read-replica connection established (standby).")
            : HealthCheckResult.Degraded("Configured read-replica endpoint is NOT a standby (pg_is_in_recovery=false).");
    }, tags: [degradedTag])
    .AddCheck("self", () => HealthCheckResult.Healthy(), tags: ["live"])
    .AddCheck<ResilientRedisHealthCheck>("redis", tags: [degradedTag])
    .AddCheck<DiscoveryHealthCheck>("discovery", tags: [degradedTag])
    .AddCheck<ObservationReplicationHealthCheck>("observation-replication", tags: [degradedTag])
    .AddCheck<Reeve.Infrastructure.HealthChecks.CoordinationHealthCheck>("coordination", tags: [degradedTag])
    .AddCheck<Reeve.Infrastructure.Workloads.PluginRoll.PluginRollFleetConfiguration>("plugin-roll-fleet", tags: [degradedTag])
    .AddCheck<Reeve.Infrastructure.BackendCluster.BackendSiloHealthCheck>("backend-silo", tags: [degradedTag])
    .AddSafeModeReadiness()
    .AddReeveClusterReadiness(ReadinessResponse.ClusterCheck, ["ready"]);

builder.Services.AddSingleton<IHostedService>(sp => ActivatorUtilities.CreateInstance<BootStreakReset>(
    sp, bootStateAtStartup.ConsecutiveFailures));
var app = builder.Build();

static async Task InitializeDatabasesAsync(WebApplication host, OrleansStoreMode orleansMode = OrleansStoreMode.Install)
{
    var orleansStore = host.Services.GetRequiredService<OrleansStoreInstaller>();
    await orleansStore.CheckReachableAsync();
    await StartupWindow.RunAsync(
        host.Services.GetRequiredService<IHostWindowCheck>(),
        async () => await host.Services.GetRequiredService<IClusterMigrationRunner>().MigrateAsync(),
        async () =>
        {
            using var scope = host.Services.CreateScope();
            var initializer = scope.ServiceProvider.GetRequiredService<ReeveDatabaseInitializer>();
            await initializer.InitializeAsync();
        });
    Task orleansStep = orleansMode switch
    {
        OrleansStoreMode.Install => orleansStore.EnsureAsync(),
        OrleansStoreMode.Verify => orleansStore.VerifyAsync(),
        OrleansStoreMode.Skip => Task.CompletedTask,
        _ => throw new ArgumentOutOfRangeException(nameof(orleansMode), orleansMode, null),
    };
    await orleansStep;
}

if (args.Contains(migrateOnlyFlag))
{
    try
    {
        await InitializeDatabasesAsync(app);
    }
    catch (HostWindowRefusedException ex)
    {
        await RefuseBootAsync(ex, app.Configuration, ReadBootstrapOptions(), record: false);
        throw;
    }

    Environment.Exit(0);
}

if (ClusterSkipCommand.IsRequested(args))
{
    var skipScope = app.Services.CreateScope();
    using var skipTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    Environment.Exit(await ClusterSkipCommand.RunAsync(
        args,
        () => skipScope.ServiceProvider.GetRequiredService<IChangeSkip>(),
        () => skipScope.ServiceProvider.GetRequiredService<IClusterStatus>(),
        clusterCommandOutput!,
        Console.Error,
        skipTimeout.Token));
}

if (ClusterFloorCommand.IsRequested(args))
{
    var floorScope = app.Services.CreateScope();
    using var floorTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    Environment.Exit(await ClusterFloorCommand.RunAsync(
        args,
        () => floorScope.ServiceProvider.GetRequiredService<IClusterFloorCommand>(),
        () => floorScope.ServiceProvider.GetRequiredService<IClusterStatus>(),
        clusterCommandOutput!,
        Console.Error,
        floorTimeout.Token));
}

if (sweepReport is not null)
{
    try
    {
        Environment.Exit(await CompilationSweepCommand.RunAsync(app, host => InitializeDatabasesAsync(host, OrleansStoreMode.Skip), sweepReport));
    }
    catch (HostWindowRefusedException ex)
    {
        await RefuseBootAsync(ex, app.Configuration, ReadBootstrapOptions(), record: false);
        throw;
    }
}

static async Task FailBootAsync(Exception ex, IConfiguration config, BootstrapOptions options)
{
    if (ManagedBootRefusal.Find(ex) is { } managedRefusal)
    {
        ManagedBootRefusal.Refuse(managedRefusal, Console.Error, ManagedBootRefusal.ExitsProcess(options.WatchdogEnabled), Environment.Exit);
    }

    Console.Error.WriteLine($"[safe-mode] Top-level boot failure: {ex.GetType().Name}: {ex.Message}");
    try
    {
        var failures = await SafeModeBootstrap.RecordBootFailureAsync(config, $"{ex.GetType().Name}: {ex.Message}");
        Console.Error.WriteLine(failures is { } recorded
            ? $"[safe-mode] Boot failure {recorded} recorded for this replica."
            : "[safe-mode] Boot failure not counted toward safe mode.");
    }
    catch (Exception persistEx)
    {
        Console.Error.WriteLine($"[safe-mode] Failed to persist boot-failure state: {persistEx.Message}");
    }
    if (!options.WatchdogEnabled)
    {
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(ex);
    }
    Environment.Exit(75);
}

BootstrapOptions ReadBootstrapOptions() => app.Configuration.GetSection(BootstrapOptions.SectionName).Get<BootstrapOptions>() ?? bootstrapOptions;

static async Task RefuseBootAsync(HostWindowRefusedException refusal, IConfiguration config, BootstrapOptions options, bool record)
{
    Console.Error.WriteLine($"[window] Refusing to start: {refusal.Message}");
    if (record)
    {
        try
        {
            Console.Error.WriteLine(await SafeModeBootstrap.RecordRefusalAsync(config, refusal.Message)
                ? "[window] Refusal recorded for this replica."
                : "[window] Refusal not recorded.");
        }
        catch (Exception persistEx)
        {
            Console.Error.WriteLine($"[window] Failed to persist the refusal: {persistEx.Message}");
        }
    }

    if (!options.WatchdogEnabled && System.Reflection.Assembly.GetEntryAssembly() != typeof(Program).Assembly)
    {
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(refusal);
    }

    Environment.Exit(HostWindowRefusedException.ExitCode);
}

try
{
    await StartupOptionsValidation.ValidateThenAsync(app.Services, async () =>
    {
        var databaseStartupOptions = app.Services.GetRequiredService<IOptions<DatabaseStartupOptions>>().Value;
        if (databaseStartupOptions.RunMigrationsOnStartup)
        {
            await BootLockGate.RunAsync(
                app.Services.GetRequiredService<IBootLockProvider>(),
                "ReeveDbInitializer_Leader",
                () => InitializeDatabasesAsync(app),
                app.Services.GetRequiredService<ILogger<Program>>(),
                TimeProvider.System);
        }
        else
        {
            await StartupWindow.RunAsync(app.Services.GetRequiredService<IHostWindowCheck>(), null, null);

            await app.Services.EnsureWorkflowsDatabaseAsync(WorkflowDatabaseMode.VerifyOnly);
            await app.Services.GetRequiredService<OrleansStoreInstaller>().VerifyAsync();
        }
    });
}
catch (HostWindowRefusedException ex)
{
    await RefuseBootAsync(ex, app.Configuration, ReadBootstrapOptions(), record: true);
}
catch (Exception ex)
{
    await FailBootAsync(
        ex,
        app.Configuration,
        app.Configuration.GetSection(BootstrapOptions.SectionName).Get<BootstrapOptions>() ?? bootstrapOptions);
}

app.UseSerilogRequestLogging(options => options.GetLevel = ApiRequestLogLevel.GetLevel);

var securityHeadersOptions = app.Services.GetRequiredService<IOptions<SecurityHeadersOptions>>().Value;
app.Use(async (context, next) =>
{
    void Apply(IHeaderDictionary headers)
    {
        headers.Append("X-Content-Type-Options", "nosniff");
        headers.Append("X-Frame-Options", "DENY");
        headers.Append("Referrer-Policy", "strict-origin-when-cross-origin");
        headers.Append("Permissions-Policy", "geolocation=(self), microphone=(), camera=()");
        headers.Append("Content-Security-Policy", securityHeadersOptions.Csp);

        if (app.Environment.IsProduction())
        {
            headers.Append("Strict-Transport-Security", "max-age=31536000; includeSubDomains");
        }
    }

    Apply(context.Response.Headers);

    context.Response.OnStarting(() =>
    {
        if (!context.Response.Headers.ContainsKey("X-Content-Type-Options"))
        {
            Apply(context.Response.Headers);
        }

        return Task.CompletedTask;
    });

    await next();
});

if (allowedOrigins.Length > 0)
{
    app.UseCors("AllowConfiguredOrigins");
}

app.UseReeveCluster();
app.UseMiddleware<SafeModeFenceMiddleware>();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI(c =>
    {
        c.SwaggerEndpoint("/swagger/reeve/swagger.json", "Reeve API");
        c.RoutePrefix = "swagger";
    });
}

app.UseClientAddress(app.Configuration, app.Logger);
app.UseExceptionHandler();
app.Use(async (context, next) =>
{
    await next();

    var response = context.Response;
    if (HttpMethods.IsHead(context.Request.Method) || response.HasStarted
        || !string.IsNullOrWhiteSpace(response.ContentType) || response.ContentLength is > 0
        || response.StatusCode < StatusCodes.Status400BadRequest)
    {
        return;
    }

    var detail = response.StatusCode == StatusCodes.Status404NotFound
        ? "The requested endpoint was not found."
        : null;
    var title = ReasonPhrases.GetReasonPhrase(response.StatusCode);
    var problem = CreateProblemDetails(context, response.StatusCode,
        string.IsNullOrWhiteSpace(title) ? "An error occurred." : title, detail);
    await response.WriteAsJsonAsync(problem, options: null, contentType: "application/problem+json");
});
app.UseHttpsRedirection();
app.UseResponseCompression();

app.UseWebSockets(new Microsoft.AspNetCore.Builder.WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(25)
});

app.UseMiddleware<Reeve.Api.Authentication.CrossSiteSessionRequestMiddleware>((object)allowedOrigins);
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.MapControllers();

app.MapReeveWorkflowApi();
app.MapReeveWorkflowBlockApi();
app.MapReeveWorkflowExpressionApi();
app.MapReeveWorkflowPortTypesApi();

app.MapGet("/version", (Reeve.Application.Versioning.IAppVersionProvider appVersion) =>
        Results.Ok(new { version = appVersion.InformationalVersion }))
    .AllowAnonymous()
    .AllowWhenFenced()
    .SkipReadIndex();

try
{
    _ = app.Services.GetRequiredService<PluginRegistry>();
    await app.Services.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledPartsBoot>()
        .RegisterBootAsync(CancellationToken.None);
}
catch (Exception ex)
{
    await FailBootAsync(
        ex,
        app.Configuration,
        app.Configuration.GetSection(BootstrapOptions.SectionName).Get<BootstrapOptions>() ?? bootstrapOptions);
    throw;
}

app.MapEndpointPlugins();

app.MapHub<DeviceUpdatesHub>(DeviceUpdatesHub.Route, options => options.Transports = HttpTransportType.WebSockets)
    .DisableRateLimiting();
app.MapHub<WorkflowExecutionHub>(WorkflowExecutionHub.Route, options => options.Transports = HttpTransportType.WebSockets)
    .DisableRateLimiting();
app.MapHub<AdminUpdatesHub>(AdminUpdatesHub.Route, options => options.Transports = HttpTransportType.WebSockets)
    .DisableRateLimiting();
app.MapWorkloadGateway();
app.MapPoolCluster();
app.MapMatterBridgeMedia();
app.MapHub<WorkflowDebugHub>(WorkflowDebugHub.Route, options => options.Transports = HttpTransportType.WebSockets)
    .DisableRateLimiting();
app.MapHub<WorkloadLogStreamHub>(WorkloadLogStreamHub.Route, options => options.Transports = HttpTransportType.WebSockets)
    .DisableRateLimiting();
app.MapHealthChecks("/health/live", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("live")
}).AllowWhenFenced().SkipReadIndex();
app.MapHealthChecks("/health/ready", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready"),
    ResponseWriter = ReadinessResponse.WriteAsync
}).AllowWhenFenced().SkipReadIndex();

app.MapHealthChecks("/health/details", new HealthCheckOptions
{
    ResponseWriter = async (context, report) =>
    {
        ReadinessResponse.MarkDetails(context, report);
        var safeModeStateForHealth = context.RequestServices.GetRequiredService<ISafeModeState>();
        var secretDiagnostics = context.RequestServices.GetRequiredService<Reeve.Infrastructure.Secrets.SecretDiagnosticsSnapshot>();
        context.Response.ContentType = "application/json";
        var response = HealthDetailsResponse.ForCaller(
            report,
            await HealthDetailsAccess.MayViewDetailAsync(context),
            safeModeStateForHealth.IsActive,
            safeModeStateForHealth.Reason,
            secretDiagnostics.UnresolvedReferenceCount,
            secretDiagnostics.UnresolvedReferencesAsOf);
        await context.Response.WriteAsJsonAsync(response, response.GetType());
    }
}).AllowWhenFenced().SkipReadIndex();
app.MapReeveClusterSkips("/api/admin/cluster/skips")
    .RequireAuthorization(Reeve.Domain.Permissions.PermissionCodes.HomeManage);
app.MapReeveClusterStatus("/api/admin/cluster/status")
    .RequireAuthorization(Reeve.Domain.Permissions.PermissionCodes.HomeManage);

var metricsEndpoint = TelemetryConfig.MapPrometheusScrapingEndpoint(app, prometheusEnabled);
if (metricsEndpoint is not null)
{
    metricsEndpoint.AllowWhenFenced().SkipReadIndex();
    var metricsBearerToken = app.Configuration["Metrics:BearerToken"];

    if (!string.IsNullOrWhiteSpace(metricsBearerToken))
    {
        metricsEndpoint.AddEndpointFilter(async (ctx, next) =>
        {
            var authHeader = ctx.HttpContext.Request.Headers.Authorization.ToString();
            if (!authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                ctx.HttpContext.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Results.Unauthorized();
            }

            var providedToken = authHeader["Bearer ".Length..];
            if (!CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.UTF8.GetBytes(providedToken),
                System.Text.Encoding.UTF8.GetBytes(metricsBearerToken)))
            {
                ctx.HttpContext.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Results.Unauthorized();
            }

            return await next(ctx);
        });
    }

    metricsEndpoint.AddEndpointFilter(async (ctx, next) =>
    {
        var result = await next(ctx);

        if (Reeve.Api.Telemetry.PrometheusScrapeGuard.IsEmptyScrape(ctx.HttpContext.Response))
        {
            ctx.HttpContext.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return Results.Text(
                Reeve.Api.Telemetry.PrometheusScrapeGuard.EmptyScrapeBody,
                "text/plain; charset=utf-8",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        return result;
    });
}

var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();

var capturedConfig = app.Configuration;
var capturedBootstrapOptions =
    app.Configuration.GetSection(BootstrapOptions.SectionName).Get<BootstrapOptions>()
    ?? bootstrapOptions;

if (capturedBootstrapOptions.WatchdogEnabled)
{
    startupWatchdog.Start(TimeSpan.FromSeconds(capturedBootstrapOptions.MaxStartupSeconds), async () =>
    {
        if (lifetime.ApplicationStarted.IsCancellationRequested)
        {
            return;
        }

        Console.Error.WriteLine(
            $"[safe-mode] Watchdog: ApplicationStarted not reached within {capturedBootstrapOptions.MaxStartupSeconds}s; exiting 75.");
        try
        {
            var failures = await SafeModeBootstrap.RecordBootFailureAsync(
                capturedConfig, $"Watchdog timeout after {capturedBootstrapOptions.MaxStartupSeconds}s.");
            Console.Error.WriteLine(failures is { } recorded
                ? $"[safe-mode] Boot failure {recorded} recorded for this replica."
                : "[safe-mode] Boot failure not counted toward safe mode.");
        }
        catch (Exception persistEx)
        {
            Console.Error.WriteLine($"[safe-mode] Failed to persist boot-failure state: {persistEx.Message}");
        }
        Environment.Exit(75);
    });
}

Exception? postStartFault;
try
{
    if (failBootForTesting)
    {
        throw new InvalidOperationException("--fail-boot was specified on the command line.");
    }
    if (hangStartupForTesting)
    {
        await Task.Delay(TimeSpan.FromSeconds(120));
    }

    if (!app.Services.GetRequiredService<IOptions<DatabaseStartupOptions>>().Value.RunMigrationsOnStartup)
    {
        using var keyScope = app.Services.CreateScope();
        await keyScope.ServiceProvider.GetRequiredService<DataProtectionKeyBootstrapper>().EnsureActiveKeyAsync();
    }

    await Reeve.Infrastructure.Workloads.DockerSingleInstanceBootCheck.EnforceAsync(app.Services);

    await Reeve.Infrastructure.Plugins.Pools.UnplacedNativeTypesReport.LogAtBootAsync(app.Services);

    await Reeve.Infrastructure.ObjectStorage.Providers.ObjectStorageProviderBootCheck.EnforceAsync(app.Services);

    await app.Services.RunReeveWorkloadsAsync(runMigrations: false);

    postStartFault = await HostRun.RunAsync(app);
}
catch (Exception ex)
{
    await FailBootAsync(ex, capturedConfig, capturedBootstrapOptions);
    throw;
}

if (postStartFault is not null)
{
    Console.Error.WriteLine(
        $"[safe-mode] Post-ApplicationStarted exception (treated as shutdown error, not boot failure): {postStartFault.GetType().Name}: {postStartFault.Message}");
    if (capturedBootstrapOptions.WatchdogEnabled)
    {
        Environment.Exit(0);
    }
}

static Microsoft.AspNetCore.Mvc.ProblemDetails CreateProblemDetails(HttpContext context, int statusCode, string title, string? detail)
{
    var problem = new Microsoft.AspNetCore.Mvc.ProblemDetails
    {
        Status = statusCode,
        Title = title,
        Detail = detail,
        Instance = context.Request.Path
    };
    problem.Extensions["traceId"] = context.TraceIdentifier;
    return problem;
}

public partial class Program
{
    protected Program()
    {
    }
}
