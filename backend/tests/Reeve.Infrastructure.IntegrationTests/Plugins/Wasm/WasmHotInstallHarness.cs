using Reeve.Tests.Shared;
using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Plugins.Validation;
using Reeve.Application.Telemetry;
using Reeve.Application.Versioning;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.Infrastructure.Repositories;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Wasm;

internal sealed record WasmHotInstallHarnessOptions(
    bool EnsureFreshDatabase = true,
    IClusterMutexProvider? LockProvider = null,
    Func<IInstanceConfigWriteCoordinator, IInstanceConfigWriteCoordinator>? DecorateConfigWrite = null,
    int InstallLockWaitSeconds = 120,
    Microsoft.AspNetCore.DataProtection.IDataProtectionProvider? MigrationDataProtectionProvider = null);

internal sealed class WasmHotInstallHarness : IDisposable
{
    public Guid AdminUserId { get; } = Guid.NewGuid();
    public PluginRepositoryService RepositoryService { get; private init; } = null!;
    public PluginInstanceManager Manager { get; private init; } = null!;
    public TriggerPluginRegistry TriggerRegistry { get; private init; } = null!;
    public WorkflowBlockRegistry BlockRegistry { get; private init; } = null!;
    public AutomationTriggerReloader Reloader { get; private init; } = null!;
    public WasmBootRegistrationActivator BootActivator { get; private init; } = null!;
    public ReeveDbContext Db { get; private init; } = null!;

    public IServiceScopeFactory ScopeFactory { get; private init; } = null!;

    public string CustomDir => _customDir;

    private string _customDir = null!;
    private ServiceProvider _provider = null!;
    private ExtismWasmRuntime? _ownedRuntime;

    public static Task<WasmHotInstallHarness> CreateAsync(string testName, byte[] fixtureBytes) =>
        CreateAsync(testName, fixtureBytes, runtimeOverride: null);

    public static async Task<WasmHotInstallHarness> CreateAsync(
        string testName, byte[] fixtureBytes, IWasmRuntime? runtimeOverride,
        WasmHotInstallHarnessOptions? options = null)
    {
        options ??= new WasmHotInstallHarnessOptions();
        var db = TestDbContextFactory.Create(testName, ensureFresh: options.EnsureFreshDatabase);
        var dbName = GetTestDbName(testName);
        var connString = ConnectionStringFor(dbName);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ReeveDbContext>(o => o.UseNpgsql(connString), ServiceLifetime.Scoped);
        services.AddSingleton<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(
            options.MigrationDataProtectionProvider ?? TestDbContextFactory.DataProtectionProvider);
        services.AddSingleton(new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        services.AddSingleton<Reeve.Application.Abstractions.IKnownSecretRegistry>(sp => sp.GetRequiredService<Reeve.Infrastructure.Observability.KnownSecretRegistry>());
        services.AddScoped<IntegrationSettingsStore>();
        services.AddConfigChangeWriter();
        services.AddScoped<IInstanceConfigWriteCoordinator, EfInstanceConfigWriteCoordinator>();
        services.AddScoped<PluginSensitiveConfigMigrator>();
        services.AddScoped(_ => Substitute.For<IAuditWriter>());
        services.AddSingleton(IngestViewCaching.Standalone(new TestClock(DateTimeOffset.UtcNow)));
        TelemetryRedisTestSupport.RegisterStore(services, new TestClock(DateTimeOffset.UtcNow));
        var provider = services.BuildServiceProvider();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();

        var customDir = Path.Combine(Path.GetTempPath(), "reeve-hotinstall", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(customDir);
        var pluginsOptions = Options.Create(new PluginsOptions
        {
            CustomPluginsDirectory = customDir,
            InstallLockWaitSeconds = options.InstallLockWaitSeconds,
        });

        var blockRegistry = new WorkflowBlockRegistry(
            Array.Empty<IWorkflowBlockFactory>(), Array.Empty<IWorkflowBlockRegistration>(),
            NullLogger<WorkflowBlockRegistry>.Instance);
        var triggerRegistry = new TriggerPluginRegistry(
            Array.Empty<ITriggerPluginFactory>(), Array.Empty<ITriggerPluginRegistration>());
        var pluginRegistry = new PluginRegistry(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase),
            new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex(
                new List<Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcher>()), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
        var reloader = TestTriggerSync.Reloader();
        var runtimeRecords = Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(pluginRegistry);

        ExtismWasmRuntime? ownedRuntime = null;
        IWasmRuntime runtime;
        if (runtimeOverride is not null)
        {
            runtime = runtimeOverride;
        }
        else
        {
            ownedRuntime = new ExtismWasmRuntime(NullLoggerFactory.Instance, new Reeve.Tests.Shared.Fakes.TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
            runtime = ownedRuntime;
        }

        var systemClock = Substitute.For<ISystemClock>();
        systemClock.UtcNow.Returns(_ => DateTimeOffset.UtcNow);

        var egress = Substitute.For<IHttpEgress>();
        egress.CreateHttpClient(Arg.Any<PluginHttpClientOptions>())
            .Returns(_ => new HttpClient(new RecordingHandler()));
        var hostFactory = Substitute.For<IPluginHostServicesFactory>();
        hostFactory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var ctx = ci.Arg<PluginHostServicesContext>();
                var granted = ctx.Requested?.Codes is { Count: > 0 } c
                    ? c.ToArray()
                    : new[] { PluginPermissions.HttpOutbound };
                return Task.FromResult<IPluginHostServices>(new RecordingEgressHost(egress, ctx.Logger, granted));
            });
        var systemUserResolver = Substitute.For<IPluginSystemUserResolver>();
        systemUserResolver.GetSystemUserIdAsync(Arg.Any<CancellationToken>()).Returns(Guid.NewGuid());

        var manager = new PluginInstanceManager(
            pluginRegistry,
            pluginsOptions,
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance),
            Substitute.For<IPluginDeviceOwnershipIndex>(),
            scopeFactory,
            NullLoggerFactory.Instance,
            hostFactory,
            systemUserResolver,
            systemClock,
            NullLogger<PluginInstanceManager>.Instance,
            new DomainMetrics(new DummyMeterFactory()),
            Substitute.For<IPluginPreflightValidator>(),
            Substitute.For<ICompatibilityEnforcer>(),
            instanceRows: new TablePluginInstanceRowStore(scopeFactory),
            TimeProvider.System, new Reeve.Infrastructure.Cluster.ReplicaEligibility(), generationGuard: PermissivePluginGenerationGuard.Instance, runtimeRecords: runtimeRecords,
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current, instanceRoutes: TestPluginInstanceRoutes.Create());


        var registrar = new WasmRegistrar(
            runtime,
            pluginRegistry,
            blockRegistry,
            triggerRegistry,
            scopeFactory,
            NullLoggerFactory.Instance,
            pluginsOptions,
            NullLogger<WasmRegistrar>.Instance,
            new Reeve.Tests.Shared.Fakes.FakeTargetableTypes(), TestTypeRegistry.Create(), runtimeRecords);
        var bootActivator = new WasmBootRegistrationActivator(
            registrar, pluginRegistry, pluginsOptions,
            NullLogger<WasmBootRegistrationActivator>.Instance, scopeFactory, runtimeRecords);
        var hotInstaller = new WasmHotInstaller(
            registrar, manager, reloader, new EfEnabledPluginInstanceIds(scopeFactory),
            Substitute.For<IPluginArtifactRePull>(), Substitute.For<INativePluginTypeRegistrar>(),
            pluginRegistry, scopeFactory,
            Substitute.For<Reeve.Infrastructure.Workloads.PluginRoll.IPluginRollFenceCheck>(),
            NullLogger<WasmHotInstaller>.Instance, runtimeRecords);

        var httpFactory = new FixtureHttpClientFactory(fixtureBytes);
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions()));
        var gitHub = new GitHubPluginProvider(httpFactory, pluginsOptions, NullLogger<GitHubPluginProvider>.Instance);
        var gitLab = new GitLabPluginProvider(httpFactory, hostPolicy, pluginsOptions, NullLogger<GitLabPluginProvider>.Instance);

        var settingsStore = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(
            db, TestDbContextFactory.DataProtectionProvider, NullLogger<IntegrationSettingsStore>.Instance);
        var repoService = new PluginRepositoryService(
            db, new DbTrustedKeysSource(db), new TrustedKeysFeature(),
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db),
            AlwaysAllow(),
            Substitute.For<IAuditWriter>(),
            manager,
            settingsStore,
            settingsStore,
            settingsStore,
            Substitute.For<Reeve.Application.Secrets.ISecretProviderRegistry>(),
            options.LockProvider ?? Substitute.For<IClusterMutexProvider>(),
            pluginsOptions,
            systemClock,
            gitHub,
            gitLab,
            Substitute.For<Reeve.Application.Repositories.IOciArtifactClient>(),
            Substitute.For<Reeve.Application.Repositories.IRepositoryCredentialStore>(),
            hostPolicy,
            hotInstaller,
            Substitute.For<INativePluginTypeRegistrar>(),
            new PluginLoader(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<PluginLoader>.Instance,
                Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
                Microsoft.Extensions.Options.Options.Create(new PluginsOptions()),
                Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Plugins.OAuth.PluginOAuthOptions()), TestTypeRegistry.Create(),
                hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>())),
            Substitute.For<IClusterBus>(),
            Substitute.For<Reeve.Workloads.Abstractions.Update.IWorkloadUpdateInitiator>(),
            Substitute.For<Reeve.Workloads.Abstractions.IWorkloadInstanceRepository>(),
            new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("test")),

            NullLogger<PluginRepositoryService>.Instance,
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator>(),
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService>(),
            Substitute.For<Reeve.Infrastructure.Workloads.Consent.IAttachmentPinBuilder>(),
            Substitute.For<Reeve.Application.Versioning.ICompatibilityEnforcer>(),
            new Reeve.Plugins.Testing.TestPluginArtifactStore(),
            new Reeve.Infrastructure.Workloads.NoWorkloadProviderRegistry(),
            hostBuilds: Substitute.For<Reeve.Application.Abstractions.IHostBuildConsensus>(),
            rollFleet: Substitute.For<Reeve.Application.Abstractions.IPluginRollFleetGate>(),
            activeUpdates: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>(),
            typeActivationGate: new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            consentEnforcer: null,
            workloadRequirements: null,
            updateReview: null,
            autoUpdatePark: null,
            configWriteCoordinator: options.DecorateConfigWrite is null
                ? new EfInstanceConfigWriteCoordinator(db)
                : options.DecorateConfigWrite(new EfInstanceConfigWriteCoordinator(db)),
            rejectedOciTags: new Reeve.Infrastructure.Plugins.RejectedOciTagMemo(),
            runtimeRecords: runtimeRecords,
            safeModeState: new Reeve.Application.Bootstrap.SafeModeState(false, null),
            pluginInstallGate: new Reeve.Infrastructure.Plugins.PluginInstallInFlight(),
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
            trustedKeysRevalidation: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.ITrustedKeysRevalidationSignal>(),
            indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            replicaPhase: NSubstitute.Substitute.For<Reeve.Cluster.IReplicaPhase>(),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>());

        return new WasmHotInstallHarness
        {
            RepositoryService = repoService,
            Manager = manager,
            TriggerRegistry = triggerRegistry,
            BlockRegistry = blockRegistry,
            Reloader = reloader,
            BootActivator = bootActivator,
            Db = db,
            ScopeFactory = scopeFactory,
            _customDir = customDir,
            _provider = provider,
            _ownedRuntime = ownedRuntime,
        };
    }

    public async Task<Guid> SeedInstanceAsync(
        string pluginTypeId, string displayName, bool isEnabled = true,
        IReadOnlyDictionary<string, string>? config = null)
    {
        var instance = new PluginInstance(Guid.NewGuid(), pluginTypeId, displayName, isEnabled, DateTimeOffset.UtcNow);
        Db.PluginInstances.Add(instance);
        await Db.SaveChangesAsync();
        if (config is not null)
        {
            await Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(
                    Db, TestDbContextFactory.DataProtectionProvider, NullLogger<IntegrationSettingsStore>.Instance)
                .SaveInstanceConfigAsync(instance.Id, config, null, DateTimeOffset.UtcNow);
        }

        return instance.Id;
    }

    public async Task<(Guid RepoId, string Version)> SeedWasmReleaseAsync(
        string pluginTypeId, string moduleAssetName, string sha256, string version = "1.0.0",
        Guid? repoId = null, string[]? requestedCodes = null, string[]? requestedHosts = null)
    {
        var id = repoId ?? Guid.NewGuid();
        if (repoId is null)
        {
            Db.PluginRepositories.Add(new PluginRepository(
                id, "test-org/wasm-plugin", "Wasm Repo", null, true,
                PluginRepositoryProvider.GitHub, AdminUserId, DateTimeOffset.UtcNow));
        }

        var manifestObject = new Dictionary<string, object?>
        {
            ["pluginTypeId"] = pluginTypeId,
            ["version"] = version,
            ["displayName"] = "Wasm Plugin",
            ["loader"] = "wasm",
            ["moduleAssetName"] = moduleAssetName,
            ["abiVersion"] = "1.0.0",
            ["sha256"] = sha256,
        };
        if (requestedCodes is { Length: > 0 })
            manifestObject["permissions"] = requestedCodes;
        if (requestedHosts is { Length: > 0 })
            manifestObject["hosts"] = requestedHosts;

        var manifestJson = JsonSerializer.Serialize(manifestObject);
        Db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), id, version, DateTimeOffset.UtcNow, manifestJson,
            $"https://github.com/test-org/wasm-plugin/releases/download/v{version}/{moduleAssetName}",
            sha256, isYanked: false, DateTimeOffset.UtcNow));
        await Db.SaveChangesAsync();
        return (id, version);
    }

    public static byte[] MinimalValidWasmModuleBytes() =>
        new byte[] { 0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00 };

    private static IAuthorizationService AlwaysAllow()
    {
        var auth = Substitute.For<IAuthorizationService>();
        auth.EnsurePermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        return auth;
    }

    private static string ConnectionStringFor(string dbName)
    {
        string Field(string n) => typeof(TestDbContextFactory)
            .GetProperty(n, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .GetValue(null)!.ToString()!;
        return $"Host={Field("PostgresHost")};Port={Field("PostgresPort")};Database={dbName};Username=reeve;Password=reeve;Include Error Detail=true;Pooling=false;Command Timeout=120";
    }

    private static string GetTestDbName(string testName) => (string)typeof(TestDbContextFactory)
        .GetMethod("GetDbName", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
        .Invoke(null, new object[] { testName })!;

    public void Dispose()
    {
        _ownedRuntime?.Dispose();
        Db.Dispose();
        _provider.Dispose();
        try { Directory.Delete(_customDir, recursive: true); } catch { }
    }

    private sealed class FixtureHttpClientFactory(byte[] bytes) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new FixtureHandler(bytes));

        private sealed class FixtureHandler(byte[] bytes) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = request,
                    Content = new ByteArrayContent(bytes),
                });
        }
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
    }

    private sealed class RecordingEgressHost(
        IHttpEgress egress, Microsoft.Extensions.Logging.ILogger logger, IReadOnlyCollection<string> granted) : IPluginHostServices
    {
        public IPluginAuditSink AuditSink => throw new NotSupportedException();
        public IDeviceEventSink DeviceEvents => throw new NotSupportedException();
        public Microsoft.Extensions.Caching.Memory.IMemoryCache Cache => throw new NotSupportedException();
        public Microsoft.Extensions.Logging.ILogger Logger { get; } = logger;
        public PluginAbstractions.Repairs.IPluginIssueRegistry IssueRegistry => throw new NotSupportedException();
        public IPluginDataProtector DataProtector => throw new NotSupportedException();
        public string ReplicaId => "test-replica";
        public IReadOnlyCollection<string> GrantedPermissions { get; } = granted;
        public PluginDeviceTypeScope GrantedDeviceTypes => PluginDeviceTypeScope.FromNames(Array.Empty<string>());

        public T? TryGet<T>() where T : class
        {
            if (typeof(T) == typeof(IHttpEgress))
                return (T)egress;
            if (typeof(T) == typeof(IMqttEgress) && granted.Contains(PluginPermissions.MqttOutbound))
                return (T)(object)new NoopMqttEgress();
            return null;
        }
    }

    private sealed class NoopMqttEgress : IMqttEgress
    {
        public PluginAbstractions.Mqtt.IMqttConnection CreateMqttConnection(
            PluginAbstractions.Mqtt.MqttConnectionOptions options) => new NoopMqttConnection();
    }

    private sealed class NoopMqttConnection : PluginAbstractions.Mqtt.IMqttConnection
    {
        public bool IsConnected => true;
        public Task ConnectAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task PublishAsync(PluginAbstractions.Mqtt.MqttOutboundMessage message, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SubscribeAsync(PluginAbstractions.Mqtt.MqttSubscription subscription, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task UnsubscribeAsync(string topicFilter, CancellationToken cancellationToken) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DummyMeterFactory : System.Diagnostics.Metrics.IMeterFactory
    {
        public System.Diagnostics.Metrics.Meter Create(System.Diagnostics.Metrics.MeterOptions options) => new(options);
        public void Dispose() { }
    }
}
