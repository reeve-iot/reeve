#pragma warning disable CS0618 // ISystemClock is used extensively in test seeding
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Npgsql;
using NSubstitute;
using Reeve.Api;
using Reeve.Application.Authentication;
using Reeve.Application.BabyMonitor;
using Reeve.Application.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Discovery.Mdns;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Flows;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.Infrastructure.Workloads;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginAbstractions.Repairs;
using Reeve.Tests.Shared;
using Reeve.Plugins.ESPHome;
using Reeve.Plugins.HaMqttDiscovery;
using Reeve.Plugins.Notifications;
using Reeve.Plugins.Zigbee2Mqtt;

namespace Reeve.Api.IntegrationTests;

public class ReeveApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private const string PostgresUser = "postgres";
    private const string PostgresPassword = "postgres";

    private readonly string databaseName = $"reeve_tests_{Guid.NewGuid():N}";
    private bool schemaReady;

    private static readonly IReadOnlyList<(string Schema, string Table)> MigrationSeededTables =
    [
        ("bootstrap", "boot_state"),
    ];

    private readonly Dictionary<(string Schema, string Table), string> migrationSeededRows = [];

    private string? truncateStatement;
    private readonly string postgresContainerName = $"reeve-it-postgres-{Guid.NewGuid():N}";
    private readonly string redisContainerName = $"reeve-it-redis-{Guid.NewGuid():N}";
    private readonly int postgresPort = GetFreeTcpPort();
    private readonly int redisPort = GetFreeTcpPort();
    private readonly int mediaPlanePort = GetFreeTcpPort();
    private FakeMediaPlane? mediaPlane;
    private readonly SemaphoreSlim resetLock = new(1, 1);
    private readonly RunningPluginInstances runningPluginInstances = new();
    private readonly string rateLimitKeyRoot = $"it-{Guid.NewGuid():N}";
    private int rateLimitHostCount;

    private static string? CiPostgresHost => Environment.GetEnvironmentVariable("CI_POSTGRES_HOST");
    private static string? CiRedisHost => Environment.GetEnvironmentVariable("CI_REDIS_HOST");
    private static bool UseCiServices => CiPostgresHost is not null;

    private static string EffectivePostgresHost => CiPostgresHost ?? "127.0.0.1";
    private int EffectivePostgresPort => CiPostgresHost is null ? postgresPort : 5432;
    private static string EffectiveRedisHost => CiRedisHost ?? "127.0.0.1";
    private int EffectiveRedisPort => CiRedisHost is null ? redisPort : 6379;

    public FakeMediaPlane MediaPlane => mediaPlane
        ?? throw new InvalidOperationException("The fake media plane has not been started.");

    public ILogicalDeviceRealtimeNotifier Notifier { get; } = Substitute.For<ILogicalDeviceRealtimeNotifier>();
    public RecordingBabyMonitorMessageSender BabyMonitorMessages { get; } = new();
    public TestClock Clock { get; } = new(new DateTimeOffset(2026, 4, 28, 10, 0, 0, TimeSpan.Zero));
    public BlueprintInstallFaultInjector InstallFaultInjector { get; } = new();
    public WorkflowInsertFaultInjector WorkflowInsertFaultInjector { get; } = new();
    public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? BlueprintHttpResponder { get; set; }
    public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? WidgetHttpResponder { get; set; }
    public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? VirtualDevicesHttpResponder { get; set; }
    public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? GitHubHttpResponder { get; set; }
    public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? DiscordWebhookHttpResponder { get; set; }
    public static string MqttHost => "127.0.0.1";
    public static int MqttPort => 1883;

    public string PostgresConnectionString => string.Format(
        CultureInfo.InvariantCulture,
        "Host={0};Port={1};Database={2};Username={3};Password={4};Include Error Detail=true",
        EffectivePostgresHost,
        EffectivePostgresPort,
        databaseName,
        PostgresUser,
        PostgresPassword);

    public string ClusterStoreConnectionString => Reeve.Infrastructure.OrleansStore.OrleansDatabaseOptions.InSchema(PostgresConnectionString);

    private string PostgresAdminConnectionString => string.Format(
        CultureInfo.InvariantCulture,
        "Host={0};Port={1};Database=postgres;Username={2};Password={3};Include Error Detail=true;Command Timeout=120",
        EffectivePostgresHost,
        EffectivePostgresPort,
        PostgresUser,
        PostgresPassword);

    public string RedisConnectionString => $"{EffectiveRedisHost}:{EffectiveRedisPort}";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("Bootstrap:WatchdogEnabled", "false");
        builder.UseSetting("BootstrapAdmin:InitialPassword", "TestPassword123!");
        builder.UseSetting("BabyMonitor:Enabled", "true");
        builder.UseSetting("Authentication:Jwt:SigningKey", "SuperSecretSigningKeyForIntegrationTestsAndItMustBeAtLeast32CharsLong");
        builder.UseSetting("Authentication:Oidc:StateSigningKey", "VerySecretStateSigningKeyForOidcFlowInIntegrationTestsAndItMustBeAtLeast32CharsLong");
        builder.UseSetting("ConnectionStrings:PrimaryDatabase", PostgresConnectionString);
        builder.UseSetting("Redis:ConnectionString", RedisConnectionString);
        builder.UseSetting("Cluster:Redis:AskAuthenticationKey", "IntegrationTestAskAuthenticationKeyAtLeast32BytesLong0123");
        builder.UseSetting("Workflow:Engine:ReplicaId", $"it-{Guid.NewGuid():N}");
        builder.UseSetting("Cluster:RetentionInterval", "1.00:00:00");
        builder.UseSetting(
            "RateLimiting:KeyPrefix",
            $"{rateLimitKeyRoot}-{Interlocked.Increment(ref rateLimitHostCount).ToString(CultureInfo.InvariantCulture)}");
        builder.UseSetting("OpenTelemetry:EnableRedisInstrumentation", "false");
        builder.UseSetting("OpenTelemetry:TracesEndpoint", string.Empty);
        builder.UseSetting("Metrics:PrometheusEnabled", "true");
        builder.UseSetting("OpenTelemetry:MetricsEndpoint", string.Empty);
        builder.UseSetting("OpenTelemetry:MetricCardinalityLimit", "128");
        builder.UseSetting("Cameras:Media:StreamHeadTimeoutSeconds", "3");
        builder.UseSetting("Cameras:MediaPlane:IngestAddress", IngestAddress);
        builder.UseSetting("Cameras:Media:ParameterSetGraceSeconds", "2");
        builder.UseSetting("Authentication:WebAuthn:RpId", "localhost");
        builder.UseSetting("Workloads:ProductImages:Components:plugin-pool:Digest", "sha256:" + new string('0', 64));
        builder.UseSetting("Authentication:WebAuthn:RpName", "Reeve Integration Tests");
        builder.UseSetting("Authentication:WebAuthn:AllowedOrigins:0", "http://localhost");
        builder.UseSetting("Authentication:WebAuthn:AllowedOrigins:1", "https://localhost");
        builder.UseSetting("Authentication:WebAuthn:SignCountStrictness", "Strict");
        builder.UseSetting("Authentication:WebAuthn:ChallengeTtlSeconds", "300");
        builder.UseSetting("BabyMonitor:ProfileRefreshSeconds", "1");
        builder.UseSetting("BabyMonitor:HealthFailingSeconds", "3");
        builder.UseSetting("BabyMonitor:PictureProbeWarmupSeconds", "86400");

        builder.UseSetting("Repositories:AllowedHosts:0", "custom-git.example");
        builder.UseSetting("Repositories:AllowedHosts:1", "blueprints.test");
        builder.UseSetting("Repositories:AllowedHosts:2", "my-selfhosted-git.local");

        builder.ConfigureAppConfiguration((context, config) =>
        {
            foreach (var source in config.Sources.OfType<Microsoft.Extensions.Configuration.FileConfigurationSource>())
            {
                source.ReloadOnChange = false;
            }

            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Serilog:MinimumLevel:Default"] = "Information",
                ["Serilog:MinimumLevel:Override:Microsoft"] = "Warning",
                ["Serilog:MinimumLevel:Override:Microsoft.AspNetCore"] = "Warning",
                ["Serilog:MinimumLevel:Override:Microsoft.EntityFrameworkCore"] = "Warning",
                ["Serilog:MinimumLevel:Override:Microsoft.EntityFrameworkCore.Database.Command"] = "Warning",
            });
        });

        builder.ConfigureServices(services =>
        {
            services.RemoveAll<Reeve.Infrastructure.Cameras.MediaPlane.IMediaPlaneSettings>();
            services.AddSingleton<Reeve.Infrastructure.Cameras.MediaPlane.IMediaPlaneSettings>(
                new DeployedFakeMediaPlane(new Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneSettings
                {
                    ControlAddress = new Uri(MediaPlaneAddress),
                    SignallingAddress = new Uri(MediaPlaneAddress),
                    Username = FakeMediaPlane.Credential.Split(':')[0],
                    Password = FakeMediaPlane.Credential.Split(':')[1],
                    IngestAddress = new Uri(IngestAddress),
                    IngestSecret = IngestSecret,
                    IngestBudget = TimeSpan.FromSeconds(2),
                    IngestCandidateGrace = TimeSpan.FromMilliseconds(200),
                }));
            services.RemoveAll<IBabyMonitorMessageSender>();
            services.AddSingleton<IBabyMonitorMessageSender>(BabyMonitorMessages);
            services.AddControllers().AddApplicationPart(typeof(Reeve.Api.Controllers.LogicalDevicesController).Assembly);

            services.Configure<HostOptions>(hostOptions =>
                hostOptions.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore);
        });

        builder.UseSetting("DetailedErrors", "true");
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IDeviceRealtimeNotifier>();
            services.RemoveAll<ILogicalDeviceRealtimeNotifier>();
            services.RemoveAll<Application.Abstractions.ISystemClock>();

            foreach (var mdnsProvider in services
                .Where(descriptor => descriptor.ServiceType == typeof(IDiscoveryProvider)
                    && descriptor.ImplementationType == typeof(MdnsDiscoveryProvider))
                .ToList())
            {
                services.Remove(mdnsProvider);
            }

            foreach (var siloHost in services
                .Where(descriptor => descriptor.ServiceType == typeof(IHostedService)
                    && descriptor.ImplementationType == typeof(Reeve.Infrastructure.BackendCluster.BackendSiloHost))
                .ToList())
            {
                services.Remove(siloHost);
            }

            services.Configure<Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckServiceOptions>(options =>
            {
                foreach (var siloCheck in options.Registrations.Where(registration => registration.Name == "backend-silo").ToList())
                {
                    options.Registrations.Remove(siloCheck);
                }
            });

            UnitKinds.Remove(services, UnitsThisSuiteMustNotRun.Contains);

            AddTestPlugins(services);

            services.RemoveAll<Reeve.Infrastructure.Security.IEgressAllowlistProvider>();
            services.AddSingleton<Reeve.Infrastructure.Security.IEgressAllowlistProvider>(sp =>
                new LoopbackAllowedEgress(sp.GetRequiredService<Reeve.Infrastructure.Security.EgressAllowlistProvider>()));

            services.RemoveAll<Reeve.Workloads.Abstractions.IWorkloadLeaderElection>();
            services.AddSingleton<Reeve.Workloads.Abstractions.IWorkloadLeaderElection, NeverWinningLeaderElection>();

            services.AddSingleton<IDeviceRealtimeNotifier, NoOpDeviceRealtimeNotifier>();
            services.AddSingleton(Notifier);
            services.AddSingleton<Reeve.Application.Abstractions.ISystemClock>(Clock);

            services.AddSingleton(InstallFaultInjector);
            services.AddSingleton<IInterceptor>(sp => sp.GetRequiredService<BlueprintInstallFaultInjector>());

            services.AddSingleton(WorkflowInsertFaultInjector);
            services.AddSingleton<IInterceptor>(sp => sp.GetRequiredService<WorkflowInsertFaultInjector>());

            services.RemoveAll<Microsoft.Extensions.Options.IConfigureOptions<AuthenticationOptions>>();
            services.RemoveAll<Microsoft.Extensions.Options.IPostConfigureOptions<AuthenticationOptions>>();

            services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
                options.DefaultChallengeScheme = TestAuthHandler.SchemeName;
                options.DefaultScheme = TestAuthHandler.SchemeName;
            })
            .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { })
            .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(Reeve.Contracts.SessionCookieDefaults.SchemeName, _ => { })
            .AddScheme<PatAuthenticationOptions, PatAuthenticationHandler>(Reeve.Contracts.PatAuthenticationDefaults.SchemeName, _ => { })
            .AddPolicyScheme(Reeve.Contracts.PatAuthenticationDefaults.CookieOrPatSchemeName, Reeve.Contracts.PatAuthenticationDefaults.CookieOrPatSchemeName, options =>
            {
                options.ForwardDefaultSelector = context =>
                {
                    var header = context.Request.Headers.Authorization.ToString();
                    if (string.IsNullOrWhiteSpace(header))
                    {
                        return Reeve.Contracts.SessionCookieDefaults.SchemeName;
                    }

                    var trimmed = header.AsSpan().TrimStart();
                    const string bearer = "Bearer ";
                    if (trimmed.Length <= bearer.Length)
                    {
                        return Reeve.Contracts.SessionCookieDefaults.SchemeName;
                    }

                    if (!trimmed[..bearer.Length].Equals(bearer.AsSpan(), StringComparison.OrdinalIgnoreCase))
                    {
                        return Reeve.Contracts.SessionCookieDefaults.SchemeName;
                    }

                    var value = trimmed[bearer.Length..].TrimStart();
                    return value.StartsWith(Reeve.Contracts.PatAuthenticationDefaults.TokenPrefix.AsSpan(), StringComparison.Ordinal)
                        ? Reeve.Contracts.PatAuthenticationDefaults.SchemeName
                        : Reeve.Contracts.SessionCookieDefaults.SchemeName;
                };
            });

            services.AddSingleton<PluginRegistry>(sp =>
            {
                var factories = new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase);

                var zigbeeFactory = new Zigbee2MqttPluginFactory();
                factories[zigbeeFactory.PluginTypeId] = zigbeeFactory;

                var haMqttDiscoveryFactory = new HaMqttDiscoveryPluginFactory();
                factories[haMqttDiscoveryFactory.PluginTypeId] = haMqttDiscoveryFactory;

                var espHomeFactory = new ESPHomePluginFactory();
                factories[espHomeFactory.PluginTypeId] = espHomeFactory;

                var notificationsFactory = new NotificationsPluginFactory();
                factories[notificationsFactory.PluginTypeId] = notificationsFactory;

                var virtualDevicesFactory = new FakeVirtualDevicesPluginFactory(sp.GetRequiredService<IHttpClientFactory>());
                factories[virtualDevicesFactory.PluginTypeId] = virtualDevicesFactory;

                var configFlowStubFactory = new StubConfigFlowPluginFactory();
                factories[configFlowStubFactory.PluginTypeId] = configFlowStubFactory;

                var configFlowAllowBackFactory = new StubConfigFlowAllowBackPluginFactory();
                factories[configFlowAllowBackFactory.PluginTypeId] = configFlowAllowBackFactory;

                var configFlow3StepFactory = new StubConfigFlowThreeStepAllowBackPluginFactory();
                factories[configFlow3StepFactory.PluginTypeId] = configFlow3StepFactory;

                var flatStubFactory = new StubFlatPluginFactory();
                factories[flatStubFactory.PluginTypeId] = flatStubFactory;

                var repairFactory = new StubRepairsPluginFactory();
                factories[repairFactory.PluginTypeId] = repairFactory;

                var discordFactory = new Reeve.Plugins.DiscordWebhook.DiscordWebhookPluginFactory(
                    sp.GetRequiredService<IHttpClientFactory>());
                factories[discordFactory.PluginTypeId] = discordFactory;

                return new PluginRegistry(factories, new DiscoveryMatcherIndex([]));
            });

            services.AddSingleton<NativePluginBoot>(_ => new NativePluginBoot(
                new Dictionary<string, IPluginFactory>(),
                new DiscoveryMatcherIndex([]),
                new HashSet<string>(),
                [],
                []));

            services.AddHttpClient("blueprints")
                .ConfigurePrimaryHttpMessageHandler(() => new BlueprintTestHttpMessageHandler(this));

            services.AddHttpClient("widgets")
                .ConfigurePrimaryHttpMessageHandler(() => new WidgetTestHttpMessageHandler(this));

            services.AddHttpClient("virtual-devices")
                .ConfigurePrimaryHttpMessageHandler(() => new VirtualDevicesTestHttpMessageHandler(this));

            services.AddHttpClient("github")
                .ConfigurePrimaryHttpMessageHandler(() => new GitHubTestHttpMessageHandler(this));

            services.AddHttpClient("DiscordWebhook")
                .ConfigurePrimaryHttpMessageHandler(() => new DiscordWebhookTestHttpMessageHandler(this));
        });
    }

    private static void AddTestPlugins(IServiceCollection services)
    {
        services.AddSingleton(sp => new AddedRemotePlugins(sp.GetRequiredService<PooledProxies>()));
        services.RemoveAll<IRemotePlugins>();
        services.AddSingleton<IRemotePlugins>(sp => sp.GetRequiredService<AddedRemotePlugins>());
        services.RemoveAll<IPooledInstances>();
        services.AddSingleton<IPooledInstances>(sp => new AddedPooledInstances(
            ActivatorUtilities.CreateInstance<PooledInstances>(sp), sp.GetRequiredService<AddedRemotePlugins>()));
        services.RemoveAll<IPluginFlows>();
        services.AddSingleton<IPluginFlows>(sp => new HostedPluginFlows(
            ActivatorUtilities.CreateInstance<PluginFlows>(sp),
            ActivatorUtilities.CreateInstance<DirectPluginFlows>(sp),
            sp.GetRequiredService<AddedRemotePlugins>()));
    }

    private string MediaPlaneAddress =>
        $"http://127.0.0.1:{mediaPlanePort.ToString(CultureInfo.InvariantCulture)}/";

    public const string IngestAddress = "http://replica.invalid:8080/";

    public const string IngestSecret = "an-integration-ingest-secret";

    public async ValueTask InitializeAsync()
    {
        mediaPlane = await FakeMediaPlane.StartAsync(mediaPlanePort);
        if (!UseCiServices)
        {
            await StartPostgresAsync();
            await StartRedisAsync();
        }
        else
        {
            await WaitForAsync(
                async () =>
                {
                    try
                    {
                        await using var connection = new NpgsqlConnection(PostgresAdminConnectionString);
                        await connection.OpenAsync();
                        return true;
                    }
                    catch
                    {
                        return false;
                    }
                },
                isReady => isReady,
                TimeSpan.FromSeconds(120),
                "PostgreSQL CI service did not become ready.");
        }
        await ResetDatabaseAsync();
        await Services.WaitUntilServingAsync();
    }

    public new async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        if (mediaPlane is not null)
        {
            await mediaPlane.DisposeAsync();
        }

        if (!UseCiServices)
        {
            await StopContainerAsync(redisContainerName);
            await StopContainerAsync(postgresContainerName);
        }
        try
        {
            await base.DisposeAsync();
        }
        catch (TaskCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    protected override void Dispose(bool disposing)
    {
    }

    protected virtual bool WaitsUntilServingOnStart => true;

    protected override IHost CreateHost(IHostBuilder builder)
    {
        ReleaseDisposedDerivedFactories();
        ReleaseDisposedHostsFromEfCache();
        var host = base.CreateHost(builder);
        if (!WaitsUntilServingOnStart)
        {
            return host;
        }

        try
        {
            Task.Run(host.Services.WaitUntilServingAsync).GetAwaiter().GetResult();
        }
        catch
        {
            host.StopAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
            host.Dispose();
            throw;
        }

        return host;
    }

    private void ReleaseDisposedDerivedFactories()
    {
        var derived = (List<WebApplicationFactory<Program>>)DerivedFactoriesField.GetValue(this)!;
        foreach (var factory in derived.Where(factory => (bool)DisposedAsyncField.GetValue(factory)!).ToList())
        {
            derived.Remove(factory);
            if (ServerField.GetValue(factory) is { } server)
            {
                DisposeRateLimiters(server);
            }
        }
    }

    private static void DisposeRateLimiters(object server)
    {
        var middleware = FindInPipeline(server, "Microsoft.AspNetCore.RateLimiting.RateLimitingMiddleware")
            ?? throw new InvalidOperationException("The disposed host's pipeline has no RateLimitingMiddleware to release.");
        foreach (var field in middleware.GetType().GetFields(BindingFlags.NonPublic | BindingFlags.Instance))
        {
            if (field.GetValue(middleware) is System.Threading.RateLimiting.PartitionedRateLimiter<Microsoft.AspNetCore.Http.HttpContext> limiter)
            {
                limiter.Dispose();
            }
        }
    }

    private static object? FindInPipeline(object start, string typeName)
    {
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var pending = new Queue<object>([start]);
        while (pending.TryDequeue(out var current))
        {
            if (!seen.Add(current))
            {
                continue;
            }

            if (current.GetType().FullName == typeName)
            {
                return current;
            }

            if (current is Delegate { Target: { } target })
            {
                pending.Enqueue(target);
                continue;
            }

            for (var type = current.GetType(); type is not null; type = type.BaseType)
            {
                foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (!field.FieldType.IsValueType && field.GetValue(current) is { } value && IsPipelineLink(value))
                    {
                        pending.Enqueue(value);
                    }
                }
            }
        }

        return null;
    }

    private static bool IsPipelineLink(object value)
    {
        var type = value.GetType();
        return value is Delegate
            || type.Name.Contains("<>c__DisplayClass", StringComparison.Ordinal)
            || type.Name.Contains("Middleware", StringComparison.Ordinal)
            || type.Name.StartsWith("ApplicationWrapper", StringComparison.Ordinal)
            || type.Name == "HostingApplication"
            || type.Namespace?.StartsWith("Reeve.", StringComparison.Ordinal) == true;
    }

    private static void ReleaseDisposedHostsFromEfCache()
    {
#pragma warning disable EF1001 // The cache has no public eviction, and a disposed host's entry is never hit again.
        var cache = (System.Collections.IDictionary)EfProviderCacheField.GetValue(
            Microsoft.EntityFrameworkCore.Internal.ServiceProviderCache.Instance)!;
#pragma warning restore EF1001
        foreach (var key in cache.Keys.Cast<Microsoft.EntityFrameworkCore.Infrastructure.IDbContextOptions>().ToList())
        {
            var root = key.FindExtension<Microsoft.EntityFrameworkCore.Infrastructure.CoreOptionsExtension>()
                ?.RootApplicationServiceProvider;
            if (root is not null && IsDisposed(root))
            {
                cache.Remove(key);
            }
        }
    }

    private static bool IsDisposed(IServiceProvider provider)
    {
        try
        {
            provider.GetService(typeof(IServiceProvider));
            return false;
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
    }

#pragma warning disable EF1001
    private static readonly FieldInfo EfProviderCacheField =
        typeof(Microsoft.EntityFrameworkCore.Internal.ServiceProviderCache).GetField("_configurations", BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new MissingFieldException(typeof(Microsoft.EntityFrameworkCore.Internal.ServiceProviderCache).FullName, "_configurations");
#pragma warning restore EF1001

    private static readonly FieldInfo DerivedFactoriesField = WebApplicationFactoryField("_derivedFactories");
    private static readonly FieldInfo DisposedAsyncField = WebApplicationFactoryField("_disposedAsync");
    private static readonly FieldInfo ServerField = WebApplicationFactoryField("_server");

    private static FieldInfo WebApplicationFactoryField(string name) =>
        typeof(WebApplicationFactory<Program>).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new MissingFieldException(typeof(WebApplicationFactory<Program>).FullName, name);

    private sealed class BlueprintTestHttpMessageHandler(ReeveApiFactory factory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (factory.BlueprintHttpResponder is not null)
                return factory.BlueprintHttpResponder(request, cancellationToken);

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                RequestMessage = request,
                Content = new StringContent("No blueprint test responder configured.")
            });
        }
    }

    private sealed class WidgetTestHttpMessageHandler(ReeveApiFactory factory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (factory.WidgetHttpResponder is not null)
                return factory.WidgetHttpResponder(request, cancellationToken);

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                RequestMessage = request,
                Content = new StringContent("No widget test responder configured.")
            });
        }
    }

    private sealed class GitHubTestHttpMessageHandler(ReeveApiFactory factory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (factory.GitHubHttpResponder is not null)
                return factory.GitHubHttpResponder(request, cancellationToken);

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                RequestMessage = request,
                Content = new StringContent("No github test responder configured.")
            });
        }
    }

    private sealed class DiscordWebhookTestHttpMessageHandler(ReeveApiFactory factory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (factory.DiscordWebhookHttpResponder is not null)
                return factory.DiscordWebhookHttpResponder(request, cancellationToken);

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent)
            {
                RequestMessage = request,
            });
        }
    }

    private sealed class VirtualDevicesTestHttpMessageHandler(ReeveApiFactory factory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (factory.VirtualDevicesHttpResponder is not null)
                return factory.VirtualDevicesHttpResponder(request, cancellationToken);

            if (request.RequestUri?.AbsolutePath.EndsWith("/api/events", StringComparison.OrdinalIgnoreCase) == true)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = request,
                    Content = new StreamContent(new BlockingEventStream())
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                RequestMessage = request,
                Content = new StringContent("No virtual-devices test responder configured.")
            });
        }
    }

    private sealed class BlockingEventStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Thread.Sleep(Timeout.Infinite);
            return 0;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    public async Task CreateUserWithoutRolesAsync(Guid userId, string userName = "unauthorized")
    {
        using var scope = Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        dbContext.Users.Add(new User(userId, userName, userName, $"{userName}@example.com", UserStatus.Active, false));
        await dbContext.SaveChangesAsync();
        await AwaitAppliedAsync();
    }

    public async Task ResetDatabaseAsync()
    {
        await runningPluginInstances.StopAllAsync();
        BlueprintHttpResponder = null;
        WidgetHttpResponder = null;
        VirtualDevicesHttpResponder = null;
        GitHubHttpResponder = null;
        DiscordWebhookHttpResponder = null;
        InstallFaultInjector.Disarm();
        WorkflowInsertFaultInjector.Disarm();
        await resetLock.WaitAsync();
        var devicesMayBeStale = false;
        try
        {
            await RetryOnTransientErrorAsync(async () =>
            {
                NpgsqlConnection.ClearAllPools();

                var firstTime = !schemaReady;
                devicesMayBeStale = !firstTime;
                if (firstTime)
                {
                    await RecreateEmptyDatabaseAsync(databaseName);
                    schemaReady = true;
                }
                else
                {
                    await TruncateAllApplicationTablesAsync();
                }

                using var scope = Services.CreateScope();
                var initializer = scope.ServiceProvider.GetRequiredService<ReeveDatabaseInitializer>();
                await initializer.InitializeAsync();

                if (!firstTime)
                {
                    await RestoreMigrationSeededRowsAsync();
                }

                var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
                await RemoveBootstrapAdminWithTrackedDeletesTheBulkGuardAllowsAsync(dbContext);

                scope.ServiceProvider
                    .GetRequiredService<Reeve.Workloads.Core.WorkloadOrchestratorSettingsCache>()
                    .Invalidate();
                await scope.ServiceProvider
                    .GetRequiredService<Reeve.Infrastructure.Workloads.HostSettings.IWorkloadSettingsRefresh>().RefreshAsync();
                await scope.ServiceProvider
                    .GetRequiredService<Reeve.Workloads.Abstractions.IWorkloadOrchestratorSettingsChanges>().ChangedAsync();
                ((Reeve.Infrastructure.BabyMonitor.BabyMonitorCameraIndex)scope.ServiceProvider
                    .GetRequiredService<Reeve.Infrastructure.BabyMonitor.IBabyMonitorCameraIndex>()).Invalidate();

                if (firstTime)
                {
                    await CaptureMigrationSeededRowsAsync();
                }

                await PoolSeeding.SeedDefaultPoolAsync(scope.ServiceProvider);
            });

            if (devicesMayBeStale)
            {
                await AppendDeviceResetAndAcknowledgeAsync();
            }

            await DeleteRateLimitCountersAsync();

            Services.GetRequiredService<Reeve.Infrastructure.Helpers.HelperEvaluationQueue>().DrainForTest();
            Services.GetRequiredService<Reeve.Infrastructure.Helpers.HelperEvaluationWorker>().ResetDebounceStateForTest();
        }
        finally
        {
            resetLock.Release();
        }
    }

    protected virtual bool KeepsPoolAuthorityAcrossResets => false;

    private async Task DeleteRateLimitCountersAsync()
    {
        var redis = Services.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>();
        var database = redis.GetDatabase();
        foreach (var endpoint in redis.GetEndPoints())
        {
            var server = redis.GetServer(endpoint);
            if (server.IsReplica)
            {
                continue;
            }

            var batch = new List<StackExchange.Redis.RedisKey>(500);
            await foreach (var key in server.KeysAsync(database.Database, $"{rateLimitKeyRoot}-*", pageSize: 1000))
            {
                batch.Add(key);
                if (batch.Count == 500)
                {
                    await database.KeyDeleteAsync(batch.ToArray());
                    batch.Clear();
                }
            }

            if (batch.Count > 0)
            {
                await database.KeyDeleteAsync(batch.ToArray());
            }
        }
    }

    private static async Task TerminateConnectionsAsync(NpgsqlConnection adminConnection, string database)
    {
        await using var terminate = new NpgsqlCommand(
            "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = @databaseName AND pid <> pg_backend_pid();",
            adminConnection);
        terminate.Parameters.AddWithValue("databaseName", database);
        await terminate.ExecuteNonQueryAsync();
    }

    internal async Task<(string Name, string ConnectionString)> CreateEmptyDatabaseAsync()
    {
        var name = $"reeve_tests_{Guid.NewGuid():N}";
        await RecreateEmptyDatabaseAsync(name);
        var connectionString = string.Format(
            CultureInfo.InvariantCulture,
            "Host={0};Port={1};Database={2};Username={3};Password={4};Include Error Detail=true;Pooling=false",
            EffectivePostgresHost, EffectivePostgresPort, name, PostgresUser, PostgresPassword);
        return (name, connectionString);
    }

    internal async Task DropDatabaseAsync(string database)
    {
        await using var connection = new NpgsqlConnection(PostgresAdminConnectionString);
        await connection.OpenAsync();
        await TerminateConnectionsAsync(connection, database);
        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE);", connection);
        await drop.ExecuteNonQueryAsync();
    }

    private async Task RecreateEmptyDatabaseAsync(string database)
    {
        await using var connection = new NpgsqlConnection(PostgresAdminConnectionString);
        await connection.OpenAsync();
        await TerminateConnectionsAsync(connection, database);

        await using (var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE);", connection))
        {
            await drop.ExecuteNonQueryAsync();
        }

        await using (var create = new NpgsqlCommand($"CREATE DATABASE \"{database}\";", connection))
        {
            await create.ExecuteNonQueryAsync();
        }

    }

    private async Task CaptureMigrationSeededRowsAsync()
    {
        await using var connection = new NpgsqlConnection(PostgresConnectionString);
        await connection.OpenAsync();

        foreach (var (schemaName, table) in MigrationSeededTables)
        {
            await using var read = new NpgsqlCommand(
                $"""SELECT COALESCE(json_agg(seeded), '[]'::json)::text FROM "{schemaName}"."{table}" seeded;""",
                connection);
            migrationSeededRows[(schemaName, table)] = (string)(await read.ExecuteScalarAsync())!;
        }
    }

    private async Task RestoreMigrationSeededRowsAsync()
    {
        await using var connection = new NpgsqlConnection(PostgresConnectionString);
        await connection.OpenAsync();

        foreach (var (schemaName, table) in MigrationSeededTables)
        {
            await using var restore = new NpgsqlCommand(
                $"""
                 INSERT INTO "{schemaName}"."{table}"
                 SELECT * FROM json_populate_recordset(NULL::"{schemaName}"."{table}", CAST(@rows AS json))
                 ON CONFLICT DO NOTHING;
                 """,
                connection);
            restore.Parameters.AddWithValue("rows", migrationSeededRows[(schemaName, table)]);
            await restore.ExecuteNonQueryAsync();
        }
    }

    private async Task TruncateAllApplicationTablesAsync()
    {
        await using var connection = new NpgsqlConnection(PostgresConnectionString);
        await connection.OpenAsync();

        if (truncateStatement is null)
        {
            var tables = new List<string>();
            await using (var list = new NpgsqlCommand(
                $$"""
                SELECT quote_ident(schemaname) || '.' || quote_ident(tablename)
                FROM pg_tables
                WHERE schemaname NOT IN ('pg_catalog', 'information_schema')
                  AND schemaname NOT LIKE 'pg_toast%'
                  AND schemaname NOT LIKE 'pg_temp%'
                  -- TimescaleDB's own catalogs and chunk storage: truncating the parent hypertable
                  -- clears its chunks, and wiping these would break the extension itself.
                  AND schemaname NOT LIKE '\_timescaledb%'
                  AND schemaname NOT LIKE 'timescaledb%'
                  -- EVERY context's history, matched by shape rather than by one spelling in one schema:
                  -- the workloads context keeps its own, and wiping it replays that chain on each reset.
                  AND tablename NOT LIKE '\_\_%MigrationsHistory'
                  -- The host's data-protection ring is cached in memory and never follows a key made later, so wiping
                  -- the keys under it leaves ciphertext written with the old key unreadable after the next reload.
                  AND {{TestResetTablePolicy.ExclusionPredicate}}
                  {{(KeepsPoolAuthorityAcrossResets ? "AND format('%I.%I', schemaname, tablename) <> 'integration.integration_settings'" : "")}};
                """,
                connection))
            await using (var reader = await list.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    tables.Add(reader.GetString(0));
                }
            }

            if (tables.Count == 0)
            {
                throw new InvalidOperationException(
                    "No application tables found to truncate — the schema is not where this expects it, "
                    + "and silently truncating nothing would hand every test the PREVIOUS test's data.");
            }

            truncateStatement =
                $"TRUNCATE TABLE {string.Join(", ", tables)} RESTART IDENTITY CASCADE;"
                + (KeepsPoolAuthorityAcrossResets
                    ? $" DELETE FROM integration.integration_settings WHERE \"IntegrationKey\" <> '{Reeve.Infrastructure.Plugins.Pools.ClusterStore.PoolCaStore.IntegrationKey}';"
                    : "");
        }

        await using (var lockTimeout = new NpgsqlCommand("SET lock_timeout = '15s';", connection))
        {
            await lockTimeout.ExecuteNonQueryAsync();
        }

        await using var truncate = new NpgsqlCommand(truncateStatement, connection);
        await truncate.ExecuteNonQueryAsync();
    }

    private async Task AppendDeviceResetAndAcknowledgeAsync()
    {
        await using var scope = Services.CreateAsyncScope();
        var changeLog = scope.ServiceProvider.GetRequiredService<Reeve.Cluster.IChangeLog>();
        var ack = scope.ServiceProvider.GetRequiredService<Reeve.Cluster.IChangeAck>();
        long seq;
        await using (var connection = new NpgsqlConnection(PostgresConnectionString))
        {
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            seq = await changeLog.AppendAsync(transaction,
            [
                new Reeve.Cluster.ChangeEntry(Reeve.Infrastructure.Devices.Reconciling.DeviceReconciler.Type),
                new Reeve.Cluster.ChangeEntry(Reeve.Infrastructure.Authorization.Reconciling.AccessReconciler.Type),
                new Reeve.Cluster.ChangeEntry(Reeve.Infrastructure.Helpers.Reconciling.HelperReconciler.Type),
                new Reeve.Cluster.ChangeEntry(Reeve.Infrastructure.Automations.Reconciling.AutomationReconciler.Type),
                new Reeve.Cluster.ChangeEntry(Reeve.Infrastructure.Workflows.Reconciling.WorkflowReconciler.Type),
                new Reeve.Cluster.ChangeEntry(Reeve.Infrastructure.Utility.Reconciling.UtilityMeterReconciler.Type),
                new Reeve.Cluster.ChangeEntry(Reeve.Infrastructure.Security.Reconciling.EgressReconciler.Type),
                new Reeve.Cluster.ChangeEntry(Reeve.Infrastructure.Household.Reconciling.HomeReconciler.Type),
                new Reeve.Cluster.ChangeEntry(Reeve.Infrastructure.Authentication.Reconciling.OidcReconciler.Type),
                new Reeve.Cluster.ChangeEntry(Reeve.Infrastructure.Cameras.MediaPlane.Reconciling.MediaPlaneReconciler.Type),
                new Reeve.Cluster.ChangeEntry(Reeve.Infrastructure.Workloads.Reconciling.WorkloadSettingsReconciler.Type),
                new Reeve.Cluster.ChangeEntry(Reeve.Infrastructure.Integrations.MatterBridge.Reconciling.MatterBridgeReconciler.Type),
                new Reeve.Cluster.ChangeEntry(Reeve.Infrastructure.Repositories.Reconciling.IndexesReconciler.Type),
                new Reeve.Cluster.ChangeEntry(Reeve.Infrastructure.Plugins.Cluster.PluginPoolAssignmentState.AggregateType),
            ]);
            await transaction.CommitAsync();
        }

        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var outcome = await ack.WaitAppliedAsync(seq, bound.Token);
        if (outcome is not Reeve.Cluster.AckOutcome.Acknowledged)
        {
            throw new InvalidOperationException($"The device reset was not acknowledged: {outcome}.");
        }
    }

    public async Task PublishPluginInstanceAsync(Guid instanceId)
    {
        await using var scope = Services.CreateAsyncScope();
        var changeLog = scope.ServiceProvider.GetRequiredService<Reeve.Cluster.IChangeLog>();
        var ack = scope.ServiceProvider.GetRequiredService<Reeve.Cluster.IChangeAck>();
        long seq;
        await using (var connection = new NpgsqlConnection(PostgresConnectionString))
        {
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            seq = await changeLog.AppendAsync(transaction, [new Reeve.Cluster.ChangeEntry(
                Reeve.Infrastructure.Plugins.Cluster.PluginInstanceConvergence.AggregateType, instanceId.ToString())]);
            await transaction.CommitAsync();
        }

        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var outcome = await ack.WaitAppliedAsync(seq, bound.Token);
        if (outcome is not Reeve.Cluster.AckOutcome.Acknowledged)
        {
            throw new InvalidOperationException($"The plugin instance entry was not acknowledged: {outcome}.");
        }
    }

    public async Task AwaitAppliedAsync(IServiceProvider? services = null)
    {
        await using var scope = (services ?? Services).CreateAsyncScope();
        var ack = scope.ServiceProvider.GetRequiredService<Reeve.Cluster.IChangeAck>();
        long seq;
        await using (var connection = new NpgsqlConnection(PostgresConnectionString))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("SELECT COALESCE(max(seq), 0) FROM reeve_cluster.change_log", connection);
            seq = Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
        }

        if (seq < 1)
        {
            return;
        }

        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var outcome = await ack.WaitAppliedAsync(seq, bound.Token);
        if (outcome is not Reeve.Cluster.AckOutcome.Acknowledged)
        {
            throw new InvalidOperationException($"The change log up to {seq} was not acknowledged: {outcome}.");
        }
    }

    private static async Task RetryOnTransientErrorAsync(Func<Task> action, int maxAttempts = 3, int delayMs = 2000)
    {
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                await action();
                return;
            }
            catch (Npgsql.NpgsqlException ex) when (attempt < maxAttempts &&
                (ex.SqlState == "57P01" || ex.SqlState == "57P02" || ex.SqlState == "57P03" ||
                 ex.SqlState == "40P01" || ex.SqlState == "40001" || ex.SqlState == "55P03" ||
                 ex.SqlState?.StartsWith("08") == true ||
                 ex.InnerException is TimeoutException))
            {
                await Task.Delay(delayMs * attempt);
            }
        }
    }

    public async Task SeedHouseholdMemberAsync()
    {
        using var scope = Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();

        var initializer = scope.ServiceProvider.GetRequiredService<ReeveDatabaseInitializer>();
        await initializer.InitializeAsync();

        if (await dbContext.Users.AnyAsync(entity => entity.Id == TestAuthHandler.UserId))
        {
            await AwaitAppliedAsync();
            return;
        }

        dbContext.Users.Add(new User(TestAuthHandler.UserId, "integration-user", "Integration User", "integration@example.com", UserStatus.Active, false));
        dbContext.UserRoles.Add(new UserRole(TestAuthHandler.UserId, SeedIds.HouseholdMemberRoleId, clock.UtcNow));
        await dbContext.SaveChangesAsync();
        await AwaitAppliedAsync();
    }

    public async Task GrantWorkflowsScriptingAsync(Guid? roleId = null)
    {
        var role = roleId ?? SeedIds.HouseholdMemberRoleId;
        using var scope = Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var alreadyGranted = await dbContext.RolePermissions.AnyAsync(
            rp => rp.RoleId == role && rp.PermissionId == SeedIds.PermissionWorkflowsScriptingId);
        if (alreadyGranted)
            return;
        dbContext.RolePermissions.Add(new RolePermission(role, SeedIds.PermissionWorkflowsScriptingId));
        await dbContext.SaveChangesAsync();
        await AwaitAppliedAsync();
    }

    public async Task GrantDevicesManageAsync(Guid? roleId = null)
    {
        var role = roleId ?? SeedIds.HouseholdMemberRoleId;
        using var scope = Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var alreadyGranted = await dbContext.RolePermissions.AnyAsync(
            rp => rp.RoleId == role && rp.PermissionId == SeedIds.PermissionDevicesManageId);
        if (alreadyGranted)
            return;
        dbContext.RolePermissions.Add(new RolePermission(role, SeedIds.PermissionDevicesManageId));
        await dbContext.SaveChangesAsync();
        await AwaitAppliedAsync();
    }

    public async Task GrantDevicesOnboardAsync(Guid? roleId = null)
    {
        var role = roleId ?? SeedIds.HouseholdMemberRoleId;
        using var scope = Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var alreadyGranted = await dbContext.RolePermissions.AnyAsync(
            rp => rp.RoleId == role && rp.PermissionId == SeedIds.PermissionDevicesOnboardId);
        if (alreadyGranted)
            return;
        dbContext.RolePermissions.Add(new RolePermission(role, SeedIds.PermissionDevicesOnboardId));
        await dbContext.SaveChangesAsync();
        await AwaitAppliedAsync();
    }

    public async Task SeedPowerUserAsync()
    {
        using var scope = Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();

        var initializer = scope.ServiceProvider.GetRequiredService<ReeveDatabaseInitializer>();
        await initializer.InitializeAsync();

        if (await dbContext.Users.AnyAsync(entity => entity.Id == TestAuthHandler.UserId))
        {
            return;
        }

        dbContext.Users.Add(new User(TestAuthHandler.UserId, "power-user", "Power User", "power@example.com", UserStatus.Active, false));
        dbContext.UserRoles.Add(new UserRole(TestAuthHandler.UserId, SeedIds.PowerUserRoleId, clock.UtcNow));
        await dbContext.SaveChangesAsync();
        await AwaitAppliedAsync();
    }

    public async Task<Guid> CreateUserAsync(string userName, Guid roleId, bool isBuiltInAdministrator = false)
    {
        using var scope = Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();
        var userId = Guid.NewGuid();
        dbContext.Users.Add(new User(userId, userName, userName, $"{userName}@example.com", UserStatus.Active, isBuiltInAdministrator));
        dbContext.UserRoles.Add(new UserRole(userId, roleId, clock.UtcNow));
        await dbContext.SaveChangesAsync();
        await AwaitAppliedAsync();
        return userId;
    }

    public async Task<(Guid UserId, string UserName, string Password)> CreateUserWithPasswordAsync(string userName, Guid roleId, string password)
    {
        using var scope = Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();
        var passwordHasher = scope.ServiceProvider.GetRequiredService<Reeve.Application.Abstractions.IPasswordHasher>();
        var userId = Guid.NewGuid();
        dbContext.Users.Add(new User(userId, userName, userName, $"{userName}@example.com", UserStatus.Active, false));
        dbContext.UserRoles.Add(new UserRole(userId, roleId, clock.UtcNow));
        dbContext.LocalCredentials.Add(new LocalCredential(userId, passwordHasher.HashPassword(password), false, false, clock.UtcNow, null));
        await dbContext.SaveChangesAsync();
        await AwaitAppliedAsync();
        return (userId, userName, password);
    }

    public async Task<Guid> CreateRoomAsync(string name)
    {
        using var scope = Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();
        var room = new Room(Guid.NewGuid(), SeedIds.HomeId, name, 0, null, clock.UtcNow);
        dbContext.Rooms.Add(room);
        await dbContext.SaveChangesAsync();
        return room.Id;
    }

    public async Task<Guid> CreateDeviceAsync(string sourceId, string friendlyName, Guid? roomId, bool controllable)
    {
        using var scope = Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();
        var now = clock.UtcNow;
        var source = new DeviceSource(SeedIds.SystemPluginInstanceId, sourceId, "Light", "1.0.0", now);
        var logicalDevice = new LogicalDevice(Guid.NewGuid(), "Light", friendlyName, roomId, source, now);
        dbContext.LogicalDevices.Add(logicalDevice);
        if (controllable)
        {
            dbContext.DeviceCapabilities.Add(new DeviceCapability(Guid.NewGuid(), logicalDevice.Id, "state", "State", true, null));
        }

        await dbContext.SaveChangesAsync();
        return logicalDevice.Id;
    }

    public async Task RaiseDeviceDependenciesBrokenAsync(Guid deviceId)
    {
        using var scope = Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var now = scope.ServiceProvider.GetRequiredService<ISystemClock>().UtcNow;
        dbContext.DeviceModelFindings.Add(new DeviceModelFinding(Guid.NewGuid(), deviceId, "automation", Guid.NewGuid(), "trigger:state",
            "device.capability.missing", "The device no longer has the state capability.", FindingSeverity.Error, null, now));
        await dbContext.SaveChangesAsync();
        await scope.ServiceProvider.GetRequiredService<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>()
            .SyncDevicesAsync([deviceId], CancellationToken.None);
        await Services.GetRequiredService<Reeve.Infrastructure.Alerts.CoalescingAlertRegistry>().FlushAsync(CancellationToken.None);
    }

    public async Task<Guid> CreateControllableDeviceAsync()
    {
        using var scope = Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();
        var now = clock.UtcNow;
        var source = new DeviceSource(SeedIds.SystemPluginInstanceId, "0x00124b0022aa55bb", "Light", "1.0.0", now);
        var logicalDevice = new LogicalDevice(Guid.NewGuid(), "Light", "Kitchen Light", null, source, now);
        dbContext.LogicalDevices.Add(logicalDevice);
        dbContext.DeviceCapabilities.Add(new DeviceCapability(Guid.NewGuid(), logicalDevice.Id, "state", "State", true, null));
        await dbContext.SaveChangesAsync();
        return logicalDevice.Id;
    }

    public async Task<Guid> CreatePluginInstanceAsync(string pluginTypeId, string displayName, bool isEnabled = true, Guid? id = null)
    {
        using var scope = Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();
        var now = clock.UtcNow;
        var instance = new PluginInstance(id ?? Guid.NewGuid(), pluginTypeId, displayName, isEnabled, now);
        dbContext.PluginInstances.Add(instance);
        dbContext.IntegrationStatuses.Add(new IntegrationStatus(Guid.NewGuid(), instance.Id, IntegrationHealthStatus.Unknown, null, "Created by test."));
        await dbContext.SaveChangesAsync();
        return instance.Id;
    }

    internal async Task<Guid> CreateRunningPluginInstanceAsync(string pluginTypeId, string displayName, IReevePlugin plugin)
    {
        var instanceId = Guid.NewGuid();
        await AwaitAppliedAsync();
        runningPluginInstances.Add(Services, instanceId, pluginTypeId, plugin);
        await CreatePluginInstanceAsync(pluginTypeId, displayName, isEnabled: true, instanceId);
        return instanceId;
    }

    internal async Task RunPluginInstanceAsync(Guid instanceId, params IEnumerable<IServiceProvider> hosts)
    {
        await PublishPluginInstanceAsync(instanceId);
        foreach (var host in hosts.DefaultIfEmpty(Services))
        {
            await runningPluginInstances.RunAsync(host, instanceId);
        }
    }

    internal async Task AddTestPluginAsync(IServiceProvider host, Guid instanceId, IReevePlugin plugin, string pluginTypeId)
    {
        await AwaitAppliedAsync();
        host.GetRequiredService<AddedRemotePlugins>().Add(instanceId, pluginTypeId, plugin);
    }

    public async Task<Guid> CreateStoppedPluginInstanceAsync(string pluginTypeId, string displayName)
    {
        var instanceId = await CreatePluginInstanceAsync(pluginTypeId, displayName, isEnabled: false);
        await AwaitAppliedAsync();
        return instanceId;
    }

    public async Task<Guid> AddPluginInstanceAfterInstallAsync(
        string pluginTypeId, string displayName, bool isEnabled = false)
    {
        var instanceId = await CreatePluginInstanceAsync(pluginTypeId, displayName, isEnabled);

        using var scope = Services.CreateScope();
        var consentEnforcer = scope.ServiceProvider.GetService<Reeve.Infrastructure.Workloads.Consent.IWorkloadConsentEnforcer>();
        if (consentEnforcer is not null)
        {
            await consentEnforcer.MaterializeAsync(
                instanceId, new Dictionary<string, string?>(StringComparer.Ordinal), suppressReconcileNudge: false, CancellationToken.None);
        }

        return instanceId;
    }

    internal async Task<Guid> RegisterFakeOnboardingProviderAsync(
        Fixtures.FakeOnboardingPlugin plugin, string pluginTypeId = "fake-onboarding", string? displayName = null)
    {
        return await CreateRunningPluginInstanceAsync(pluginTypeId, displayName ?? plugin.DisplayName, plugin);
    }

    public void UnregisterOnboardingProviderForTests(Guid instanceId)
        => Services.GetRequiredService<AddedRemotePlugins>().Remove(instanceId);

    public async Task<Guid> CreateDeviceWithPluginInstanceAsync(string sourceId, string friendlyName, Guid pluginInstanceId)
    {
        using var scope = Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();
        var now = clock.UtcNow;
        var source = new DeviceSource(pluginInstanceId, sourceId, "Light", "1.0.0", now);
        var logicalDevice = new LogicalDevice(Guid.NewGuid(), "Light", friendlyName, null, source, now);
        dbContext.LogicalDevices.Add(logicalDevice);
        await dbContext.SaveChangesAsync();
        return logicalDevice.Id;
    }

    public async Task CreateTypedDeviceAsync(
        Guid deviceId,
        string deviceType,
        string metadataJson,
        string stateJson,
        Guid? pluginInstanceId = null,
        CanonicalDevice? canonicalDevice = null,
        CapabilityAvailabilityDescriptor? capabilityDescriptor = null)
    {
        using var scope = Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();
        var now = clock.UtcNow;
        var instanceId = pluginInstanceId ?? SeedIds.SystemPluginInstanceId;
        var source = new DeviceSource(instanceId, "source-" + deviceId, deviceType, "1.0.0", now);
        var logicalDevice = new LogicalDevice(deviceId, deviceType, "Friendly " + deviceId, null, source, now);
        dbContext.LogicalDevices.Add(logicalDevice);

        JsonDocument? typedStateDoc = canonicalDevice is null
            ? null
            : JsonSerializer.SerializeToDocument(canonicalDevice, canonicalDevice.GetType(), CanonicalStateSerializerOptions);

        JsonDocument? descriptorDoc = null;
        if (canonicalDevice is not null)
        {
            var descriptor = capabilityDescriptor ?? BuildCatalogDescriptor(canonicalDevice.Type);
            if (descriptor is not null)
            {
                descriptorDoc = JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options);
            }
        }

        dbContext.DeviceCurrentStates.Add(new DeviceCurrentState(
            source.Id, JsonDocument.Parse(stateJson), now, now, typedStateDoc, descriptorDoc));
        dbContext.DeviceCloudExposures.Add(new DeviceCloudExposure(deviceId, instanceId, JsonDocument.Parse(metadataJson), now));

        await dbContext.SaveChangesAsync();
    }

    private static readonly JsonSerializerOptions CanonicalStateSerializerOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private static CapabilityAvailabilityDescriptor? BuildCatalogDescriptor(Reeve.Contracts.Devices.Canonical.DeviceType deviceType)
    {
        if (!Reeve.Contracts.Devices.Canonical.Generated.CanonicalCapabilityCatalog.All.TryGetValue(deviceType, out var entries))
        {
            return null;
        }

        var capabilities = entries
            .Select(e => new CapabilityAvailability(e.Key, e.Kind, Controllable: true, e.Label, e.AllowedTokens, e.Unit, e.Min, e.Max, e.Step))
            .ToArray();
        return new CapabilityAvailabilityDescriptor(deviceType, capabilities);
    }

    public async Task AddPluginConfigAsync(Guid instanceId, IReadOnlyDictionary<string, string> config)
    {
        using var scope = Services.CreateScope();
        var settingsStore = scope.ServiceProvider.GetRequiredService<IntegrationSettingsStore>();
        var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();
        await settingsStore.SaveInstanceConfigAsync(instanceId, config, [], clock.UtcNow, CancellationToken.None);
    }

    public async Task AddPluginConfigAsync(Guid instanceId, IReadOnlyDictionary<string, string> config, IEnumerable<string> sensitiveFieldNames)
    {
        using var scope = Services.CreateScope();
        var settingsStore = scope.ServiceProvider.GetRequiredService<IntegrationSettingsStore>();
        var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();
        await settingsStore.SaveInstanceConfigAsync(instanceId, config, sensitiveFieldNames, clock.UtcNow, CancellationToken.None);
    }

    public async Task SeedBootstrapAdminAsync()
    {
        using var scope = Services.CreateScope();
        var initializer = scope.ServiceProvider.GetRequiredService<Reeve.Infrastructure.Persistence.ReeveDatabaseInitializer>();
        await initializer.InitializeAsync();
    }

    public async Task<Guid> CreateLogicalDeviceAsync(string deviceType, string friendlyName, Guid? roomId, Guid pluginInstanceId, string externalId, CapabilityAvailabilityDescriptor? descriptor = null)
    {
        using var scope = Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();
        var now = clock.UtcNow;
        var source = new DeviceSource(pluginInstanceId, externalId, deviceType, "1.0.0", now);
        var logicalDevice = new LogicalDevice(Guid.NewGuid(), deviceType, friendlyName, roomId, source, now);
        if (descriptor is not null)
            dbContext.DeviceCurrentStates.Add(new DeviceCurrentState(source.Id, null, now, now,
                capabilityDescriptorJson: JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options)));
        dbContext.LogicalDevices.Add(logicalDevice);
        await dbContext.SaveChangesAsync();
        return logicalDevice.Id;
    }

    public async Task SetSourceHealthAsync(Guid logicalDeviceId, Reeve.Domain.Entities.SourceHealth health)
    {
        using var scope = Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();
        var device = await dbContext.LogicalDevices.Include(d => d.Sources).SingleAsync(d => d.Id == logicalDeviceId);
        var now = clock.UtcNow > device.UpdatedAtUtc ? clock.UtcNow : device.UpdatedAtUtc;
        device.RecordSourceHealth(device.Sources.First().Id, health, now);
        await dbContext.SaveChangesAsync();
    }

    public async Task WaitForDeviceNameAsync(Guid logicalDeviceId, string friendlyName)
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (await ReadDeviceNameAsync(Services, logicalDeviceId) != friendlyName)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(25), bound.Token);
        }
    }

    public static async Task<string?> ReadDeviceNameAsync(IServiceProvider services, Guid logicalDeviceId)
    {
        var runner = services.GetRequiredService<Reeve.Application.Generations.IConfigActionRunner>();
        var view = services.GetRequiredService<Reeve.Application.Generations.IConfigView<Reeve.Infrastructure.Devices.Reconciling.DeviceState>>();
        string? name = null;
        await runner.TryRunAsync(_ =>
        {
            name = view.TryGet()?.NameOf(logicalDeviceId);
            return Task.CompletedTask;
        }, CancellationToken.None);
        return name;
    }

    public async Task<Guid> CreateMergeSuggestionAsync(Guid leftId, Guid rightId, Reeve.Domain.Entities.MergeMatchKind kind, string value)
    {
        using var scope = Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();
        var suggestion = new MergeSuggestion(leftId, rightId, kind, value, clock.UtcNow);
        dbContext.MergeSuggestions.Add(suggestion);
        await dbContext.SaveChangesAsync();
        return suggestion.Id;
    }

    public async Task<Guid> CreateUtilityMeterAsync(Guid sourceDeviceId, string name = "Meter")
    {
        using var scope = Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();
        var meter = new UtilityMeter(
            Guid.NewGuid(), name, UtilityType.Electricity, sourceDeviceId, "power", "W",
            MeasurementKind.CumulativeCounter, null, null, true, null, clock.UtcNow);
        dbContext.UtilityMeters.Add(meter);
        await dbContext.SaveChangesAsync();
        return meter.Id;
    }

    private async Task StartPostgresAsync()
    {
        await RunDockerCommandAsync(
            "run",
            "-d",
            "--rm",
            "--shm-size",
            "1g",
            "--name",
            postgresContainerName,
            "-e",
            $"POSTGRES_USER={PostgresUser}",
            "-e",
            $"POSTGRES_PASSWORD={PostgresPassword}",
            "-p",
            $"{postgresPort}:5432",
            "timescale/timescaledb:2.32.3-pg18",
            "postgres",
            "-c", "fsync=off",
            "-c", "full_page_writes=off",
            "-c", "synchronous_commit=off",
            "-c", "max_connections=500");

        await WaitForAsync(
            async () =>
            {
                try
                {
                    await using var connection = new NpgsqlConnection(PostgresAdminConnectionString);
                    await connection.OpenAsync();
                    return true;
                }
                catch
                {
                    return false;
                }
            },
            isReady => isReady,
            TimeSpan.FromSeconds(180),
            "PostgreSQL test container did not become ready.");
    }

    private async Task StartRedisAsync()
    {
        await RunDockerCommandAsync(
            "run",
            "-d",
            "--rm",
            "--name",
            redisContainerName,
            "-p",
            $"{redisPort}:6379",
            "redis:8.12.2-alpine",
            "redis-server",
            "--bind",
            "0.0.0.0",
            "--protected-mode",
            "no");

        await WaitForTcpPortAsync(redisPort, TimeSpan.FromSeconds(45), "Redis test container did not become ready.");
    }

    private static async Task WaitForTcpPortAsync(int port, TimeSpan timeout, string failureMessage)
    {
        await WaitForAsync(
            async () =>
            {
                try
                {
                    using var client = new TcpClient();
                    await client.ConnectAsync("127.0.0.1", port);
                    return true;
                }
                catch
                {
                    return false;
                }
            },
            isReady => isReady,
            timeout,
            failureMessage);
    }

    private static async Task<T> WaitForAsync<T>(Func<Task<T>> action, Func<T, bool> predicate, TimeSpan timeout, string failureMessage)
    {
        var startedAt = DateTime.UtcNow;
        while (DateTime.UtcNow - startedAt < timeout)
        {
            var result = await action();
            if (predicate(result))
            {
                return result;
            }

            await Task.Delay(500);
        }

        throw new TimeoutException(failureMessage);
    }

    private static async Task RunDockerCommandAsync(params string[] arguments)
    {
        var result = await RunProcessAsync("docker", arguments);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Docker command failed: docker {string.Join(' ', arguments)}{Environment.NewLine}{result.StdErr}");
        }
    }

    private static async Task StopContainerAsync(string containerName)
    {
        await RunProcessAsync("docker", ["rm", "-f", "-v", containerName]);
    }

    private static async Task<ProcessResult> RunProcessAsync(string fileName, params string[] arguments)
    {
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var argument in arguments)
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        process.Start();
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return new ProcessResult(process.ExitCode, await stdoutTask, await stderrTask);
    }

    private static int GetFreeTcpPort()
    {
        var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private sealed record ProcessResult(int ExitCode, string StdOut, string StdErr);

    private static async Task RemoveBootstrapAdminWithTrackedDeletesTheBulkGuardAllowsAsync(ReeveDbContext dbContext)
    {
        var bootstrapAdmin = await dbContext.Users
            .SingleOrDefaultAsync(entity => entity.IsBuiltInAdministrator);

        if (bootstrapAdmin is null)
        {
            return;
        }

        var bootstrapAdminId = bootstrapAdmin.Id;

        dbContext.UserRoles.RemoveRange(await dbContext.UserRoles
            .Where(entity => entity.UserId == bootstrapAdminId)
            .ToListAsync());
        dbContext.LocalCredentials.RemoveRange(await dbContext.LocalCredentials
            .Where(entity => entity.UserId == bootstrapAdminId)
            .ToListAsync());
        dbContext.Users.Remove(bootstrapAdmin);
        await dbContext.SaveChangesAsync();
    }

    internal static readonly IReadOnlySet<string> UnitsThisSuiteMustNotRun = new HashSet<string>(StringComparer.Ordinal)
    {
        Reeve.Infrastructure.Plugins.Workloads.WorkloadOrphanSweepOwnedUnit.Key,
        Reeve.Infrastructure.Cluster.OwnedUnits.PluginArtifactStoreOwnedUnit.Key,
        Reeve.Infrastructure.Cluster.OwnedUnits.PluginPoolFollowerOwnedUnit.Key,
    };

    private sealed class NeverWinningLeaderElection : Reeve.Workloads.Abstractions.IWorkloadLeaderElection
    {
        public Task<Reeve.Workloads.Abstractions.IWorkloadLeadership?> TryAcquireAsync(CancellationToken cancellationToken) =>
            Task.FromResult<Reeve.Workloads.Abstractions.IWorkloadLeadership?>(null);
    }
}

public sealed class BlueprintInstallFaultInjector : SaveChangesInterceptor
{
    private int armed;
    private Exception? thrown;

    public void Arm(Exception toThrow)
    {
        thrown = toThrow ?? throw new ArgumentNullException(nameof(toThrow));
        Interlocked.Exchange(ref armed, 1);
    }

    public void Disarm()
    {
        Interlocked.Exchange(ref armed, 0);
        thrown = null;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        ThrowIfArmedAndRelevant(eventData);
        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    public override InterceptionResult<int> SavingChanges(
        DbContextEventData eventData,
        InterceptionResult<int> result)
    {
        ThrowIfArmedAndRelevant(eventData);
        return base.SavingChanges(eventData, result);
    }

    private void ThrowIfArmedAndRelevant(DbContextEventData eventData)
    {
        if (Volatile.Read(ref armed) == 0)
            return;
        if (eventData.Context is null)
            return;

        var hasBlueprintInsert = eventData.Context.ChangeTracker
            .Entries<Reeve.Domain.Entities.BlueprintInstallation>()
            .Any(e => e.State == EntityState.Added);

        if (!hasBlueprintInsert)
            return;

        var toThrow = thrown ?? new InvalidOperationException("Blueprint install fault-injection.");
        Disarm();
        throw toThrow;
    }
}

public sealed class WorkflowInsertFaultInjector : SaveChangesInterceptor
{
    private int armed;
    private Exception? thrown;

    public void Arm(Exception toThrow)
    {
        thrown = toThrow ?? throw new ArgumentNullException(nameof(toThrow));
        Interlocked.Exchange(ref armed, 1);
    }

    public void Disarm()
    {
        Interlocked.Exchange(ref armed, 0);
        thrown = null;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        ThrowIfArmedAndRelevant(eventData);
        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    public override InterceptionResult<int> SavingChanges(
        DbContextEventData eventData,
        InterceptionResult<int> result)
    {
        ThrowIfArmedAndRelevant(eventData);
        return base.SavingChanges(eventData, result);
    }

    private void ThrowIfArmedAndRelevant(DbContextEventData eventData)
    {
        if (Volatile.Read(ref armed) == 0)
            return;
        if (eventData.Context is null)
            return;

        var hasWorkflowInsert = eventData.Context.ChangeTracker
            .Entries<ReeveWorkflow.Core.Model.Workflow>()
            .Any(e => e.State == EntityState.Added);

        if (!hasWorkflowInsert)
            return;

        var toThrow = thrown ?? new InvalidOperationException("Workflow insert fault-injection.");
        Disarm();
        throw toThrow;
    }
}

internal sealed class StubConfigFlowPluginFactory : IPluginFactory, IConfigFlowFactory
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> CallCounts = new();

    public string PluginTypeId => "stub-config-flow";
    public string DisplayName => "Stub Config Flow";
    public string Description => "Test stub for multi-step config flow.";
    public PluginCategory Category => PluginCategory.Input;
    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        throw new NotSupportedException("Stub plugin does not create instances directly.");

    public ConfigFlowStep? StartStep => ConfigFlowStep.Form("step1", "Step 1 — Enter credentials",
        [
            new PluginConfigField("username", "Username", PluginConfigFieldType.Text, true, false, null, null),
            new PluginConfigField("secret", "Secret", PluginConfigFieldType.Password, true, Sensitive: true, null, null),
        ]);

    public Task<ConfigFlowResult> SubmitAsync(
        string stepId,
        IReadOnlyDictionary<string, object?> answers,
        ConfigFlowContext context,
        CancellationToken ct)
    {
        if (stepId == "step1")
        {
            var step2 = ConfigFlowStep.Form("step2", "Step 2 — Verify",
                [new PluginConfigField("code", "Verification Code", PluginConfigFieldType.Text, true, false, null, null)]);
            return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.NextStep(step2));
        }

        if (stepId == "step2")
        {
            var count = CallCounts.AddOrUpdate(context.FlowId, 1, (_, c) => c + 1);
            if (count == 1)
            {
                return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Retry("Verification code incorrect. Try again."));
            }

            var step3 = ConfigFlowStep.InfoMessage("step3", "Setup complete!", "Your integration is ready.");
            return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.NextStep(step3));
        }

        if (stepId == "step3")
        {
            var username = context.PriorStepAnswers.TryGetValue("step1", out var s1)
                ? s1["username"]?.ToString() ?? "unknown"
                : "unknown";
            var finalConfig = new Dictionary<string, object?>
            {
                ["username"] = username,
                ["secret"] = context.PriorStepAnswers.TryGetValue("step1", out var s1b) ? s1b["secret"] : null,
            };
            return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Finish(finalConfig));
        }

        return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Error("Unknown step."));
    }
}

internal sealed class StubConfigFlowAllowBackPluginFactory : IPluginFactory, IConfigFlowFactory
{
    public string PluginTypeId => "stub-config-flow-allow-back";
    public string DisplayName => "Stub Config Flow (AllowBack)";
    public string Description => "Test stub for back-navigation enforcement (positive path).";
    public PluginCategory Category => PluginCategory.Input;
    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        throw new NotSupportedException("Stub plugin does not create instances directly.");

    public ConfigFlowStep? StartStep => ConfigFlowStep.Form("step1", "Step 1 — Username",
        [new PluginConfigField("username", "Username", PluginConfigFieldType.Text, true, false, null, null)]);

    public Task<ConfigFlowResult> SubmitAsync(
        string stepId,
        IReadOnlyDictionary<string, object?> answers,
        ConfigFlowContext context,
        CancellationToken ct)
    {
        if (stepId == "step1")
        {
            var step2 = ConfigFlowStep.Form("step2", "Step 2 — Code",
                [new PluginConfigField("code", "Code", PluginConfigFieldType.Text, true, false, null, null)],
                allowBack: true);
            return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.NextStep(step2));
        }
        if (stepId == "step2")
        {
            return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Finish(
                new Dictionary<string, object?>
                {
                    ["username"] = context.PriorStepAnswers.TryGetValue("step1", out var s1) ? s1["username"] : null,
                    ["code"] = answers.TryGetValue("code", out var c) ? c : null,
                }));
        }
        return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Error("Unknown step."));
    }
}

internal sealed class FakeVirtualDevicesPluginFactory(IHttpClientFactory httpClientFactory) : IPluginFactory
{
    public string PluginTypeId => "virtual-devices";
    public string DisplayName => "Virtual Devices";
    public string Description => "Test double for the external virtual-devices input plugin.";
    public PluginCategory Category => PluginCategory.Input;

    public IReadOnlyList<string> RequestedPermissions => [PluginPermissions.HttpOutbound];
    public IReadOnlyList<string> RequestedHosts { get; } = ["*"];

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
    [
        new PluginConfigField("BaseUrl", "Base URL", PluginConfigFieldType.Text, false, false, null, null),
        new PluginConfigField("ApiKey", "API Key", PluginConfigFieldType.Password, false, true, null, null),
    ];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        new FakeVirtualDevicesPlugin(config, host, httpClientFactory);

    private sealed class FakeVirtualDevicesPlugin(
        IReadOnlyDictionary<string, string> config,
        IPluginHostServices host,
        IHttpClientFactory httpClientFactory) : IInputPlugin
    {
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public async Task TriggerResyncAsync(CancellationToken cancellationToken)
        {
            var baseUrl = ResolveBaseUrl();
            using var client = httpClientFactory.CreateClient("virtual-devices");
            if (config.TryGetValue("ApiKey", out var apiKey) && !string.IsNullOrWhiteSpace(apiKey))
            {
                client.DefaultRequestHeaders.Add("X-Api-Key", apiKey);
            }

            using var response = await client.GetAsync(Endpoint(baseUrl, "api/devices"), cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return;
            }

            var devices = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<SimulatorDevice>>(JsonOptions, cancellationToken) ?? [];
            foreach (var device in devices)
            {
                await host.DeviceEvents.DeviceDiscoveredAsync(MapDiscovered(device), cancellationToken);
                if (device.State.ValueKind != JsonValueKind.Undefined)
                {
                    await host.DeviceEvents.DeviceStateChangedAsync(device.SourceId, device.State.GetRawText(), cancellationToken);
                }
                await host.DeviceEvents.DeviceAvailabilityChangedAsync(device.SourceId, device.Online, cancellationToken);
            }
        }

        public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, "ok", DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private string ResolveBaseUrl() =>
            config.TryGetValue("BaseUrl", out var configured) && !string.IsNullOrWhiteSpace(configured)
                ? configured.Trim().TrimEnd('/')
                : "http://localhost:5179";

        private static Uri Endpoint(string baseUrl, string relativePath) => new(new Uri(baseUrl + "/", UriKind.Absolute), relativePath);

        private static TypedDiscoveredDevice MapDiscovered(SimulatorDevice device)
        {
            var sourceTopic = $"virtual-devices/{device.SourceId}";
            return NormalizeType(device.DeviceType) switch
            {
                "light" => new DiscoveredLightDevice(device.SourceId, device.FriendlyName, sourceTopic,
                    new DiscoveredToggleFeature("state", "State", true)),
                "switch" => new DiscoveredSwitchDevice(device.SourceId, device.FriendlyName, sourceTopic,
                    [new DiscoveredSwitchChannel(0, "State", "state", true)]),
                "outlet" => new DiscoveredOutletDevice(device.SourceId, device.FriendlyName, sourceTopic,
                    [new DiscoveredSwitchChannel(0, "State", "state", true)]),
                "sensor" => new DiscoveredSensorDevice(device.SourceId, device.FriendlyName, sourceTopic),
                "climate" => new DiscoveredClimateDevice(device.SourceId, device.FriendlyName, sourceTopic),
                "cover" => new DiscoveredCoverDevice(device.SourceId, device.FriendlyName, sourceTopic,
                    new DiscoveredNumericFeature("position", "Position", true, 0, 100, 1, "%")),
                "lock" => new DiscoveredLockDevice(device.SourceId, device.FriendlyName, sourceTopic,
                    new DiscoveredEnumFeature("lock_state", "Lock State", true, ["LOCKED", "UNLOCKED", "JAMMED"])),
                "fan" => new DiscoveredFanDevice(device.SourceId, device.FriendlyName, sourceTopic,
                    new DiscoveredToggleFeature("state", "State", true)),
                "valve" => new DiscoveredValveDevice(device.SourceId, device.FriendlyName, sourceTopic,
                    new DiscoveredToggleFeature("open", "Open", true)),
                "siren" => new DiscoveredSirenDevice(device.SourceId, device.FriendlyName, sourceTopic,
                    new DiscoveredToggleFeature("state", "State", true)),
                _ => new DiscoveredUnknownDevice(device.SourceId, device.FriendlyName, sourceTopic),
            };
        }

        private static string NormalizeType(string value) =>
            value.Replace(" ", "", StringComparison.Ordinal)
                .Replace("_", "", StringComparison.Ordinal)
                .Replace("-", "", StringComparison.Ordinal)
                .ToLowerInvariant();
    }

    private sealed record SimulatorDevice(string SourceId, string FriendlyName, string DeviceType, bool Online, JsonElement State);
}

internal sealed class StubFlatPluginFactory : IPluginFactory
{
    public string PluginTypeId => "stub-flat-plugin";
    public string DisplayName => "Stub Flat Plugin";
    public string Description => "Test stub for the flat-form path.";
    public PluginCategory Category => PluginCategory.Input;

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
    [
        new PluginConfigField("host", "Host", PluginConfigFieldType.Text, true, false, null, null),
    ];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        throw new NotSupportedException("Stub plugin does not run.");
}

internal sealed class StubBothInterfacesNullStartPlugin : IPluginFactory, IConfigFlowFactory
{
    public string PluginTypeId => "stub-both-null-start";
    public string DisplayName => "Stub Both Interfaces (null start)";
    public string Description => "Test stub for the resolution rule.";
    public PluginCategory Category => PluginCategory.Input;
    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
    [
        new PluginConfigField("host", "Host", PluginConfigFieldType.Text, true, false, null, null),
    ];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        throw new NotSupportedException();

    public ConfigFlowStep? StartStep => null;

    public Task<ConfigFlowResult> SubmitAsync(string stepId, IReadOnlyDictionary<string, object?> answers, ConfigFlowContext context, CancellationToken ct) =>
        throw new NotSupportedException();
}

internal sealed class StubConfigFlowThreeStepAllowBackPluginFactory : IPluginFactory, IConfigFlowFactory
{
    public string PluginTypeId => "stub-config-flow-3step-allowback";
    public string DisplayName => "Stub Config Flow 3-Step AllowBack";
    public string Description => "Stub: three steps, mixed AllowBack flags.";
    public PluginCategory Category => PluginCategory.Input;
    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        throw new NotSupportedException("Stub does not create instances directly.");

    public ConfigFlowStep? StartStep =>
        ConfigFlowStep.Form("step1", "Step 1 — Username",
            [new PluginConfigField("username", "Username", PluginConfigFieldType.Text, true, false, null, null)],
            allowBack: false);

    public Task<ConfigFlowResult> SubmitAsync(
        string stepId,
        IReadOnlyDictionary<string, object?> answers,
        ConfigFlowContext context,
        CancellationToken ct)
    {
        if (stepId == "step1")
        {
            var step2 = ConfigFlowStep.Form("step2", "Step 2 — Code",
                [new PluginConfigField("code", "Code", PluginConfigFieldType.Text, true, false, null, null)],
                allowBack: false);
            return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.NextStep(step2));
        }
        if (stepId == "step2")
        {
            var step3 = ConfigFlowStep.Form("step3", "Step 3 — Confirm",
                [new PluginConfigField("confirm", "Confirm", PluginConfigFieldType.Text, true, false, null, null)],
                allowBack: true);
            return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.NextStep(step3));
        }
        if (stepId == "step3")
        {
            var username = context.PriorStepAnswers.TryGetValue("step1", out var s1)
                ? s1["username"]?.ToString() ?? "unknown"
                : "unknown";
            return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Finish(
                new Dictionary<string, object?> { ["username"] = username }));
        }
        return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Error("Unknown step."));
    }
}

internal sealed class StubRepairsPluginFactory : IPluginFactory, IRepairFlowFactory
{
    public const string PluginTypeIdValue = "stub-repairs";
    public const string FlowIdValue = "stub-repair-flow";
    public const string CodeValue = "stub-issue";

    public string PluginTypeId => PluginTypeIdValue;
    public string DisplayName => "Stub Repairs Plugin";
    public string Description => "Test stub for the repair-flow path.";
    public PluginCategory Category => PluginCategory.Input;
    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        throw new NotSupportedException("Stub plugin does not run as an instance.");

    public IReadOnlyCollection<IRepairFlow> RepairFlows { get; } = new IRepairFlow[] { new StubRepairFlow() };

    private sealed class StubRepairFlow : IRepairFlow
    {
        public string RepairFlowId => FlowIdValue;

        public ConfigFlowStep StartStep => ConfigFlowStep.InfoMessage(
            "confirm",
            "Confirm repair",
            "Click Continue to clear the stub issue.");

        public async Task<ConfigFlowResult> SubmitAsync(
            string stepId,
            IReadOnlyDictionary<string, object?> answers,
            RepairFlowContext context,
            CancellationToken cancellationToken)
        {
            if (stepId == "confirm")
            {
                await context.HostServices.IssueRegistry.ClearIssueAsync(CodeValue, cancellationToken);
                return new ConfigFlowResult.Finish(new Dictionary<string, object?>());
            }
            return new ConfigFlowResult.Error("Unknown step.");
        }
    }
}

internal sealed class LoopbackAllowedEgress(Reeve.Infrastructure.Security.EgressAllowlistProvider inner)
    : Reeve.Infrastructure.Security.IEgressAllowlistProvider
{
    public Reeve.Infrastructure.Security.EgressAllowlistSnapshot Current
    {
        get
        {
            var snapshot = inner.Current;
            return snapshot with { AllowedAddresses = new HashSet<IPAddress>(snapshot.AllowedAddresses) { IPAddress.Loopback, IPAddress.IPv6Loopback } };
        }
    }
}

internal sealed class DeployedFakeMediaPlane(Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneSettings current)
    : Reeve.Infrastructure.Cameras.MediaPlane.IMediaPlaneSettings
{
    public Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneSettings Current { get; } = current;
}
