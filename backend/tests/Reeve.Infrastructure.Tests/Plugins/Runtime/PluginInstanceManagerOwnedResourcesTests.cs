using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Tests.Automations;
using Reeve.PluginAbstractions;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class PluginInstanceManagerOwnedResourcesTests : PluginInstanceManagerExitTestCore
{
    private const string FeedPermission = PluginPermissions.DevicesRead;
    private readonly string databaseName = "pim_owned_" + Guid.NewGuid().ToString("N");

    protected override IServiceScopeFactory ScopeFactory(IServiceCollection services)
    {
        services.AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(databaseName));
        services.AddScoped(_ => _audit);
        services.AddSingleton<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddScoped<PluginSensitiveConfigMigrator, Reeve.Infrastructure.Tests.Plugins.ConfigMigratorWithoutDatabaseLocks>();
        services.AddScoped(provider => Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(
            provider.GetRequiredService<ReeveDbContext>(), new EphemeralDataProtectionProvider(),
            NullLogger<IntegrationSettingsStore>.Instance));
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    protected override DomainMetrics CreateMetrics() => TestDomainMetrics.Create();

    [Fact]
    public async Task Stop_releases_feed_relays_created_by_running_plugin()
    {
        var pluginFactory = new ResourcePluginFactory();
        var harness = CreateHarness(pluginFactory);
        await using var hostProvider = harness.Provider;
        var manager = harness.Manager;

        var sourceId = "source-owned";
        var logicalId = Guid.NewGuid();
        harness.Ownership.Upsert(sourceId, new OwnedDevice(_instanceId, logicalId, "Climate"));
        AddInstanceRow(installed: false);
        await manager.StartInstanceAsync(_instanceId, default);
        pluginFactory.Target.Should().NotBeNull();

        await manager.StopInstanceAsync(_instanceId, default);
        await PublishPastSentinelsAsync(harness, logicalId, sourceId);

        pluginFactory.TargetCalls.Should().Be(0);
        CollectUntilDead(pluginFactory.Target!).Should().BeTrue("the removed relay must not retain its handler target");
        GC.KeepAlive(manager);
    }

    [Fact]
    public async Task Failed_start_after_subscribing_releases_owned_resources()
    {
        var pluginFactory = new ResourcePluginFactory { ThrowAfterResourceCreation = true };
        var harness = CreateHarness(pluginFactory);
        await using var hostProvider = harness.Provider;
        var logicalId = Guid.NewGuid();
        harness.Ownership.Upsert("source-failed", new OwnedDevice(_instanceId, logicalId, "Climate"));
        AddInstanceRow(installed: false);

        var result = await harness.Manager.StartInstanceWithResultAsync(_instanceId, default);
        await PublishPastSentinelsAsync(harness, logicalId, "source-failed");

        result.Should().BeOfType<CallResult.Failed>();
        pluginFactory.TargetCalls.Should().Be(0);
        CollectUntilDead(pluginFactory.Target!).Should().BeTrue("failed-start cleanup must remove both feed relays");
    }

    [Fact]
    public async Task Host_shutdown_releases_resources_of_each_running_plugin()
    {
        var pluginFactory = new ResourcePluginFactory();
        var harness = CreateHarness(pluginFactory);
        await using var hostProvider = harness.Provider;
        var logicalId = Guid.NewGuid();
        harness.Ownership.Upsert("source-shutdown", new OwnedDevice(_instanceId, logicalId, "Climate"));
        AddInstanceRow(installed: false);
        await harness.Manager.StartInstanceAsync(_instanceId, default);
        var target = pluginFactory.Target!;

        await harness.Manager.StopAllAsync(default);
        await PublishPastSentinelsAsync(harness, logicalId, "source-shutdown");

        pluginFactory.TargetCalls.Should().Be(0);
        CollectUntilDead(target).Should().BeTrue();
    }

    [Fact]
    public async Task Reload_releases_replaced_resources_before_starting_the_replacement()
    {
        var pluginFactory = new ResourcePluginFactory();
        var harness = CreateHarness(pluginFactory);
        await using var hostProvider = harness.Provider;
        harness.Ownership.Upsert("source-reload", new OwnedDevice(_instanceId, Guid.NewGuid(), "Climate"));
        AddInstanceRow(installed: false);
        await harness.Manager.StartInstanceAsync(_instanceId, default);
        var previousTarget = pluginFactory.Target!;

        await harness.Manager.ReloadPluginInstanceAsync(_instanceId, default);

        CollectUntilDead(previousTarget).Should().BeTrue("replacement must release the prior handler graph");
        await harness.Manager.StopInstanceAsync(_instanceId, default);
    }

    private (PluginInstanceManager Manager, InfrastructureDeviceStateFeed StateFeed,
        InfrastructureTypedDeviceStateFeed TypedFeed, PluginDeviceOwnershipIndex Ownership,
        ServiceProvider Provider) CreateHarness(
        ResourcePluginFactory pluginFactory)
    {
        var manager = NewManager(pluginFactory);
        var stateFeed = StateFeed;
        var typedFeed = TypedStateFeed;
        var index = OwnershipIndex;
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IPluginInstanceManager>());
        var provider = services.BuildServiceProvider();
        var ssrfOptions = Options.Create(new SsrfGuardOptions());
        var wiring = new DefaultSubFacadeWiring(
            provider.GetRequiredService<IServiceScopeFactory>(), Substitute.For<IConnectionMultiplexer>(), stateFeed, typedFeed,
            index, new SsrfGuard(ssrfOptions, NullLogger<SsrfGuard>.Instance, HostTlsTrust.None, CertificateRejectionAlertReporter.None), ssrfOptions, HostTlsTrust.None,
            NullLoggerFactory.Instance, Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>(), Reeve.Infrastructure.Tests.Plugins.Cluster.HolderCalls.PluginHolderCallDoubles.Unused(),
            Substitute.For<Reeve.Infrastructure.Workloads.Gateway.IWorkloadSessionRegistry>(),
            Reeve.Infrastructure.Workloads.Gateway.Observation.NoWorkloadObservationViews.Instance,
            new Reeve.Infrastructure.Security.OpenEgressAlerts(),
            Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Plugins.PluginEgressOptions()),
            Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds.NoForeignFeeds.Receiver(),
            Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds.NoForeignFeeds.Rule(),
            Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds.NoForeignFeeds.Registry());
        var realFactory = new PluginHostServicesFactory(
            new OwnedGrantStore(), provider.GetRequiredService<IServiceScopeFactory>(),
            new EphemeralDataProtectionProvider(), () => new MemoryCache(new MemoryCacheOptions()), wiring,
            new ReplicaIdentity(envReplicaId: "owned-resource-test", configuredReplicaId: null),
            new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        _hostServices.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(call => realFactory.CreateAsync(call.Arg<PluginHostServicesContext>(), call.Arg<CancellationToken>()));
        return (manager, stateFeed, typedFeed, index, provider);
    }

    private static async Task PublishPastSentinelsAsync(
        (PluginInstanceManager Manager, InfrastructureDeviceStateFeed StateFeed, InfrastructureTypedDeviceStateFeed TypedFeed,
            PluginDeviceOwnershipIndex Ownership, ServiceProvider Provider) harness,
        Guid logicalId,
        string sourceId)
    {
        var sentinelInstance = Guid.NewGuid();
        using var stateSentinel = new PluginScopedDeviceStateFeed(
            sentinelInstance, PluginDeviceTypeScope.AllTypes, harness.Ownership, harness.StateFeed, NullLogger.Instance);
        using var typedSentinel = new PluginScopedTypedDeviceStateFeed(
            sentinelInstance, PluginDeviceTypeScope.AllTypes, harness.Ownership, harness.TypedFeed, NullLogger.Instance);
        var stateSeen = new Reeve.Infrastructure.Tests.Plugins.FeedRecorder<DeviceStateSnapshot>();
        var typedSeen = new Reeve.Infrastructure.Tests.Plugins.FeedRecorder<TypedDeviceSnapshot>();
        stateSentinel.Subscribe(stateSeen.Handler);
        typedSentinel.Subscribe(typedSeen.Handler);

        await harness.StateFeed.PublishAsync(new DeviceStateSnapshot(logicalId, sourceId, "{}", DateTimeOffset.UtcNow), default);
        await harness.TypedFeed.PublishAsync(new TypedDeviceSnapshot(logicalId, sourceId, "Climate", true,
            new Dictionary<string, System.Text.Json.JsonElement>(), DateTimeOffset.UtcNow), default);
        await stateSeen.WaitForAsync(1);
        await typedSeen.WaitForAsync(1);
    }

    private void AddInstanceRow(bool installed)
    {
        using var db = new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(databaseName).Options);
        db.PluginInstances.Add(new Reeve.Domain.Entities.PluginInstance(_instanceId, TypeId, "Instance", true, DateTimeOffset.UtcNow));
        if (installed)
            db.PluginInstallations.Add(new Reeve.Domain.Entities.PluginInstallation(
                Guid.NewGuid(), TypeId, "1.0.0", Guid.NewGuid(), DateTimeOffset.UtcNow));
        db.SaveChanges();
    }


    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool CollectUntilDead(WeakReference target)
    {
        for (var attempt = 0; attempt < 20 && target.IsAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        return !target.IsAlive;
    }

    private sealed class OwnedGrantStore : IPluginGrantStore
    {
        public Task<(IReadOnlyCollection<string> Codes, IReadOnlyCollection<string> DeviceTypes, IReadOnlyCollection<string> Hosts)?> LoadAsync(
            Guid repositoryId, string pluginTypeId, CancellationToken ct) =>
            Task.FromResult<(IReadOnlyCollection<string>, IReadOnlyCollection<string>, IReadOnlyCollection<string>)?>(
                ([FeedPermission], Array.Empty<string>(), Array.Empty<string>()));
    }

    private sealed class ResourcePluginFactory : IPluginFactory
    {
        public bool ThrowAfterResourceCreation { get; init; }
        public WeakReference? Target { get; private set; }
        private int _targetCalls;
        public int TargetCalls => Volatile.Read(ref _targetCalls);
        public void CountTargetCall() => Interlocked.Increment(ref _targetCalls);
        public IPluginHostServices? Host { get; private set; }
        public string PluginTypeId => TypeId;
        public string DisplayName => "Resource test";
        public string Description => "Exercises host-owned plugin resources.";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];
        public IReadOnlyList<string> RequestedPermissions => [FeedPermission];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
        {
            Host = host;
            return new ResourcePlugin(host, this);
        }

        private sealed class ResourcePlugin(IPluginHostServices host, ResourcePluginFactory owner) : IReevePlugin
        {
            public Task StartAsync(CancellationToken cancellationToken)
            {
                var target = new HandlerTarget(owner);
                owner.Target = new WeakReference(target);
                var deviceRead = host.TryGet<IDeviceReadAccess>()!;
                deviceRead.StateFeed.Subscribe(target.OnStateAsync);
                deviceRead.TypedStateFeed.Subscribe(target.OnTypedStateAsync);
                if (owner.ThrowAfterResourceCreation)
                    throw new InvalidOperationException("plugin start failed after creating host resources");
                return Task.CompletedTask;
            }

            public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
            public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        private sealed class HandlerTarget(ResourcePluginFactory owner)
        {
            public Task OnStateAsync(DeviceStateSnapshot snapshot, CancellationToken cancellationToken)
            {
                owner.CountTargetCall();
                return Task.CompletedTask;
            }

            public Task OnTypedStateAsync(TypedDeviceSnapshot snapshot, CancellationToken cancellationToken)
            {
                owner.CountTargetCall();
                return Task.CompletedTask;
            }
        }
    }
}
