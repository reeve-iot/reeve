using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Testing;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginCatalogBadgeTests
{
    private const string ProjectKey = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=";
    private const string OtherKey = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB=";

    private readonly IAuthorizationService authorizationService = Substitute.For<IAuthorizationService>();
    private readonly IPluginInstanceManager pluginInstanceManager = Substitute.For<IPluginInstanceManager>();
    private readonly IPluginAssemblyChangeStore assemblyChangeStore = Substitute.For<IPluginAssemblyChangeStore>();
    private readonly IAuditWriter auditWriter = Substitute.For<IAuditWriter>();
    private readonly ISystemClock systemClock = Substitute.For<ISystemClock>();
    private readonly Guid actorUserId = Guid.NewGuid();

    public PluginCatalogBadgeTests()
    {
        systemClock.UtcNow.Returns(new DateTimeOffset(2026, 5, 22, 0, 0, 0, TimeSpan.Zero));
        pluginInstanceManager.GetHealth(Arg.Any<Guid>())
            .Returns(new PluginHealthReport(PluginHealthStatus.Unknown, null, DateTimeOffset.UtcNow));
        pluginInstanceManager.GetHealthSnapshot(Arg.Any<Guid>())
            .Returns(new PluginRuntimeHealthSnapshot(PluginHealthStatus.Unknown, null, null, 0, null, null, null));
    }

    [Fact]
    public async Task GetPluginTypes_verified_true_when_the_recorded_key_is_in_trusted_set()
    {
        var factory = StubFactory("plugin.signed");
        var (service, db) = CreateService(
            nameof(GetPluginTypes_verified_true_when_the_recorded_key_is_in_trusted_set),
            factory,
            verifiedKeys: new[] { ProjectKey });

        AddInstalled(db, "plugin.signed", SignatureStatus.Verified, ProjectKey);
        await db.SaveAllAsync();

        var result = await service.GetPluginTypesAsync(actorUserId, CancellationToken.None);

        result.Should().ContainSingle(t => t.PluginTypeId == "plugin.signed")
            .Which.Verified.Should().BeTrue();
    }

    [Fact]
    public async Task GetPluginTypes_verified_false_when_the_artifact_is_unsigned()
    {
        var factory = StubFactory("plugin.unsigned");
        var (service, db) = CreateService(
            nameof(GetPluginTypes_verified_false_when_the_artifact_is_unsigned),
            factory,
            verifiedKeys: new[] { ProjectKey });

        AddInstalled(db, "plugin.unsigned", SignatureStatus.Unsigned, verifyingKey: null);
        await db.SaveAllAsync();

        var result = await service.GetPluginTypesAsync(actorUserId, CancellationToken.None);

        result.Should().ContainSingle(t => t.PluginTypeId == "plugin.unsigned")
            .Which.Verified.Should().BeFalse();
    }

    [Fact]
    public async Task GetPluginTypes_verified_false_when_signed_by_untrusted_key()
    {
        var factory = StubFactory("plugin.foreign-key");
        var (service, db) = CreateService(
            nameof(GetPluginTypes_verified_false_when_signed_by_untrusted_key),
            factory,
            verifiedKeys: new[] { ProjectKey });

        AddInstalled(db, "plugin.foreign-key", SignatureStatus.Verified, OtherKey);
        await db.SaveAllAsync();

        var result = await service.GetPluginTypesAsync(actorUserId, CancellationToken.None);

        result.Should().ContainSingle(t => t.PluginTypeId == "plugin.foreign-key")
            .Which.Verified.Should().BeFalse();
    }

    [Fact]
    public async Task GetPluginTypes_verified_flips_when_trusted_keys_rotate_at_runtime()
    {
        var factory = StubFactory("plugin.rotated");
        var monitor = new MutableOptionsMonitor<PluginsOptions>(new PluginsOptions
        {
            VerifiedPublicKeys = new[] { ProjectKey },
        });
        var (service, db) = CreateService(
            nameof(GetPluginTypes_verified_flips_when_trusted_keys_rotate_at_runtime),
            factory,
            monitor);

        AddInstalled(db, "plugin.rotated", SignatureStatus.Verified, ProjectKey);
        await db.SaveAllAsync();

        var first = await service.GetPluginTypesAsync(actorUserId, CancellationToken.None);
        first.Single(t => t.PluginTypeId == "plugin.rotated").Verified.Should().BeTrue();

        monitor.Set(new PluginsOptions { VerifiedPublicKeys = Array.Empty<string>() });

        var second = await service.GetPluginTypesAsync(actorUserId, CancellationToken.None);
        second.Single(t => t.PluginTypeId == "plugin.rotated").Verified.Should().BeFalse();
    }

    [Fact]
    public async Task GetPluginTypes_trusted_key_comparison_trims_whitespace()
    {
        var factory = StubFactory("plugin.padded-key");
        var (service, db) = CreateService(
            nameof(GetPluginTypes_trusted_key_comparison_trims_whitespace),
            factory,
            verifiedKeys: new[] { "  " + ProjectKey + "  " });

        AddInstalled(db, "plugin.padded-key", SignatureStatus.Verified, ProjectKey);
        await db.SaveAllAsync();

        var result = await service.GetPluginTypesAsync(actorUserId, CancellationToken.None);

        result.Single(t => t.PluginTypeId == "plugin.padded-key").Verified.Should().BeTrue();
    }

    private (PluginManagementService Service, Infrastructure.Persistence.ReeveDbContext Db) CreateService(
        string testName,
        IPluginFactory factory,
        string[]? verifiedKeys = null)
    {
        var monitor = new MutableOptionsMonitor<PluginsOptions>(new PluginsOptions
        {
            VerifiedPublicKeys = verifiedKeys ?? Array.Empty<string>(),
        });
        return CreateService(testName, factory, monitor);
    }

    private (PluginManagementService Service, Infrastructure.Persistence.ReeveDbContext Db) CreateService(
        string testName,
        IPluginFactory factory,
        IOptionsMonitor<PluginsOptions> pluginsOptions)
    {
        var db = TestDbContextFactory.Create(testName);
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory> { [factory.PluginTypeId] = factory },
            new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
        var settingsStore = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(
            db,
            TestDbContextFactory.DataProtectionProvider,
            NullLogger<IntegrationSettingsStore>.Instance);
        var service = new PluginManagementService(
            db,
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>(),
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelJobSignal>(),
            registry,
            new Reeve.Infrastructure.Secrets.SecretProviderRegistry([]),
            pluginInstanceManager,
            assemblyChangeStore,
            auditWriter,
            settingsStore,
            authorizationService,
            systemClock,
            pluginsOptions,
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db),
            Reeve.Workloads.Testing.HostModuleStore.InstanceRepository(db),
            Reeve.Workloads.Testing.HostModuleStore.Context(db),
            replicaIdentity: NSubstitute.Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>(),
            activeUpdates: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>(),
            consentEnforcer: null,
            historySweep: new Reeve.Infrastructure.Devices.DeviceHistorySweepSignal(TimeProvider.System, new Reeve.Infrastructure.Tests.Cluster.FakeClusterBus()), workloadParameterSecretCodec: new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("plugin-management-tests")), deviceAlerts: NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), changeLog: NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(),
            activationGate: new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            artifactStore: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IPluginArtifactStore>(),
            distributedLockProvider: NSubstitute.Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>(),
            pluginHealthView: TestPluginHealth.Local(pluginInstanceManager),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>(), runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            flows: TestPluginFlows.InProcess(pluginInstanceManager));
        return (service, db);
    }

    private void AddInstalled(
        Infrastructure.Persistence.ReeveDbContext db,
        string pluginTypeId,
        SignatureStatus status,
        string? verifyingKey)
    {
        var installation = new PluginInstallation(
            Guid.NewGuid(), pluginTypeId, "1.0.0", Guid.NewGuid(), systemClock.UtcNow);
        installation.SetSignature(status, verifyingKey);
        db.PluginInstallations.Add(installation);
    }

    private static IPluginFactory StubFactory(string pluginTypeId)
    {
        var factory = Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns(pluginTypeId);
        factory.DisplayName.Returns(pluginTypeId);
        factory.Description.Returns("Stub for badge tests.");
        factory.Category.Returns(PluginCategory.Input);
        factory.ConfigurationSchema.Returns(Array.Empty<PluginConfigField>());
        return factory;
    }

    private sealed class MutableOptionsMonitor<T> : IOptionsMonitor<T> where T : class
    {
        private T current;
        public MutableOptionsMonitor(T value) { current = value; }
        public T CurrentValue => current;
        public T Get(string? name) => current;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
        public void Set(T next) { current = next; }
    }
}
