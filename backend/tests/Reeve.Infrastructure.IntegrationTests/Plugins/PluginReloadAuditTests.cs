using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Cluster;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginPackaging.Declarations;
using Reeve.Tests.Shared;
using ApplicationAuditEntry = Reeve.Application.Auditing.AuditEntry;
using Reeve.Workloads.Testing;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginReloadAuditTests
{
    private readonly IAuthorizationService authorizationService = Substitute.For<IAuthorizationService>();
    private readonly IPluginInstanceManager pluginInstanceManager = Substitute.For<IPluginInstanceManager>();
    private readonly IAuditWriter auditWriter = Substitute.For<IAuditWriter>();
    private readonly ISystemClock systemClock = Substitute.For<ISystemClock>();
    private readonly IReplicaIdentity replicaIdentity = new ReplicaIdentity(envReplicaId: "test-replica", configuredReplicaId: null);
    private readonly Guid actorUserId = Guid.NewGuid();

    public PluginReloadAuditTests()
    {
        systemClock.UtcNow.Returns(new DateTimeOffset(2026, 5, 22, 0, 0, 0, TimeSpan.Zero));
        pluginInstanceManager.GetHealth(Arg.Any<Guid>())
            .Returns(new PluginHealthReport(PluginHealthStatus.Unknown, null, DateTimeOffset.UtcNow));
        pluginInstanceManager.GetHealthSnapshot(Arg.Any<Guid>())
            .Returns(new PluginRuntimeHealthSnapshot(PluginHealthStatus.Unknown, null, null, 0, null, null, null));
        pluginInstanceManager.IsInstanceRunning(Arg.Any<Guid>()).Returns(true);
    }

    private (PluginManagementService Service, ReeveDbContext DbContext) CreateService(
        string testName,
        IReadOnlyDictionary<string, IPluginFactory>? factories = null)
    {
        var dbContext = TestDbContextFactory.Create(testName);
        var registry = new PluginRegistry(
            factories ?? new Dictionary<string, IPluginFactory>(),
            new DiscoveryMatcherIndex([]));
        var settingsStore = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(
            dbContext,
            TestDbContextFactory.DataProtectionProvider,
            NullLogger<IntegrationSettingsStore>.Instance);
        var pluginsOptions = new TestOptionsMonitor<PluginsOptions>(new PluginsOptions());
        var service = new PluginManagementService(
            dbContext,
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>(),
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelJobSignal>(),
            registry,
            new Reeve.Infrastructure.Secrets.SecretProviderRegistry([]),
            pluginInstanceManager,
            auditWriter,
            settingsStore,
            authorizationService,
            systemClock,
            pluginsOptions,
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(dbContext),
            Reeve.Workloads.Testing.HostModuleStore.InstanceRepository(dbContext),
            Reeve.Workloads.Testing.HostModuleStore.Context(dbContext),
            replicaIdentity: replicaIdentity,
            activeUpdates: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>(),
            consentEnforcer: null,
            historySweep: new Reeve.Infrastructure.Devices.DeviceHistorySweepSignal(TimeProvider.System, new Reeve.Infrastructure.Tests.Cluster.FakeClusterBus()), workloadParameterSecretCodec: new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("plugin-management-tests")), deviceAlerts: NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), changeLog: NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(),
            activationGate: new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            artifactStore: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IPluginArtifactStore>(),
            distributedLockProvider: NSubstitute.Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>(),
            pluginHealthView: TestPluginHealth.Local(pluginInstanceManager),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>(), runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            flows: TestPluginFlows.InProcess(pluginInstanceManager));
        return (service, dbContext);
    }

    private PluginManagementService CreateSecondService(
        string testName,
        IReadOnlyDictionary<string, IPluginFactory>? factories = null)
    {
        var dbContext = TestDbContextFactory.Create(testName, ensureFresh: false, ensureCreated: false);
        var registry = new PluginRegistry(
            factories ?? new Dictionary<string, IPluginFactory>(),
            new DiscoveryMatcherIndex([]));
        var settingsStore = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(
            dbContext,
            TestDbContextFactory.DataProtectionProvider,
            NullLogger<IntegrationSettingsStore>.Instance);
        var pluginsOptions = new TestOptionsMonitor<PluginsOptions>(new PluginsOptions());
        return new PluginManagementService(
            dbContext,
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>(),
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelJobSignal>(),
            registry,
            new Reeve.Infrastructure.Secrets.SecretProviderRegistry([]),
            pluginInstanceManager,
            auditWriter,
            settingsStore,
            authorizationService,
            systemClock,
            pluginsOptions,
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(dbContext),
            Reeve.Workloads.Testing.HostModuleStore.InstanceRepository(dbContext),
            Reeve.Workloads.Testing.HostModuleStore.Context(dbContext),
            replicaIdentity: replicaIdentity,
            activeUpdates: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>(),
            consentEnforcer: null,
            historySweep: new Reeve.Infrastructure.Devices.DeviceHistorySweepSignal(TimeProvider.System, new Reeve.Infrastructure.Tests.Cluster.FakeClusterBus()), workloadParameterSecretCodec: new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("plugin-management-tests")), deviceAlerts: NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), changeLog: NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(),
            activationGate: new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            artifactStore: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IPluginArtifactStore>(),
            distributedLockProvider: NSubstitute.Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>(),
            pluginHealthView: TestPluginHealth.Local(pluginInstanceManager),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>(), runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            flows: TestPluginFlows.InProcess(pluginInstanceManager));
    }

    private sealed class TestOptionsMonitor<T> : IOptionsMonitor<T>
        where T : class
    {
        public TestOptionsMonitor(T value) { CurrentValue = value; }
        public T CurrentValue { get; }
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    [Fact]
    public async Task Reload_and_instance_responses_use_the_same_unconfigured_process_identity()
    {
        var (service, dbContext) = CreateService(nameof(Reload_and_instance_responses_use_the_same_unconfigured_process_identity));
        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Identity Test", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        var reload = await service.ReloadInstanceAsync(actorUserId, instanceId, CancellationToken.None);
        var instance = await service.GetInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        reload.ReplicaId.Should().Be(replicaIdentity.ReplicaId);
        instance.ReplicaId.Should().Be(replicaIdentity.ReplicaId);
        reload.ReplicaId.Should().Be(instance.ReplicaId);
    }

    private System.Collections.Concurrent.ConcurrentBag<ApplicationAuditEntry> ConfigureAuditCapture()
    {
        var captured = new System.Collections.Concurrent.ConcurrentBag<ApplicationAuditEntry>();
        auditWriter
            .WriteAsync(Arg.Do<ApplicationAuditEntry>(captured.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        return captured;
    }

    private static async Task<(string Path, string Sha)> WriteTempDllAsync(byte[] content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"probe-{Guid.NewGuid():N}.dll");
        await File.WriteAllBytesAsync(path, content);
        var sha = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
        return (path, sha);
    }

    private static JsonElement SerializeMetadata(object? metadata)
        => JsonSerializer.SerializeToDocument(metadata).RootElement;

    private static IPluginFactory Installed(string typeId, string assemblyPath) =>
        InertPooledFactories.Create().Create(
            typeId, "1.0.0", assemblyPath,
            new PluginDeclaration(
                PluginDeclarationSchema.Current,
                new PluginFactoryDescriptor("Test Plugin", "A test plugin.", PluginCategory.Input, [], [], [], [], [], true),
                new PluginPartsDescriptor([], [], [])));

    private async Task<string?> RequestedShaAsync(PluginManagementService service, Guid instanceId)
    {
        var captured = ConfigureAuditCapture();
        await service.ReloadInstanceAsync(actorUserId, instanceId, CancellationToken.None);
        var requested = captured.Should().ContainSingle(entry => entry.Action == "plugin.reload.requested").Subject;
        return SerializeMetadata(requested.Metadata).GetProperty("toSha").GetString();
    }

    [Fact]
    public async Task A_reload_is_audited_with_the_hash_the_installed_build_has_when_it_is_requested()
    {
        var (assemblyPath, installedSha) = await WriteTempDllAsync("fixture:OLD-bytes-fixture"u8.ToArray());
        try
        {
            var (service, dbContext) = CreateService(
                nameof(A_reload_is_audited_with_the_hash_the_installed_build_has_when_it_is_requested),
                new Dictionary<string, IPluginFactory> { ["plugin.test"] = Installed("plugin.test", assemblyPath) });
            var instanceId = Guid.NewGuid();
            dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Replace Test", true, systemClock.UtcNow));
            await dbContext.SaveAllAsync();
            var replacement = "fixture:NEW-bytes-fixture-after-operator-swap"u8.ToArray();

            var before = await RequestedShaAsync(service, instanceId);
            await File.WriteAllBytesAsync(assemblyPath, replacement);
            var after = await RequestedShaAsync(service, instanceId);

            before.Should().Be(installedSha);
            after.Should().Be(Convert.ToHexString(SHA256.HashData(replacement)).ToLowerInvariant());
        }
        finally
        {
            File.Delete(assemblyPath);
        }
    }

    [Fact]
    public async Task A_reload_whose_installed_build_is_missing_is_audited_without_a_hash()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.dll");
        var (service, dbContext) = CreateService(
            nameof(A_reload_whose_installed_build_is_missing_is_audited_without_a_hash),
            new Dictionary<string, IPluginFactory> { ["plugin.test"] = Installed("plugin.test", missing) });
        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Missing Test", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        (await RequestedShaAsync(service, instanceId)).Should().BeNull();
    }

    [Fact]
    public async Task Concurrent_reloads_of_two_types_each_record_the_hash_of_their_own_build()
    {
        var (pathA, shaA) = await WriteTempDllAsync(Encoding.UTF8.GetBytes("fixture:concurrent-A:" + Guid.NewGuid()));
        var (pathB, shaB) = await WriteTempDllAsync(Encoding.UTF8.GetBytes("fixture:concurrent-B:" + Guid.NewGuid()));
        try
        {
            var factories = new Dictionary<string, IPluginFactory>
            {
                ["plugin.a"] = Installed("plugin.a", pathA),
                ["plugin.b"] = Installed("plugin.b", pathB),
            };
            var testName = nameof(Concurrent_reloads_of_two_types_each_record_the_hash_of_their_own_build);
            var (serviceA, dbContext) = CreateService(testName, factories);
            var serviceB = CreateSecondService(testName, factories);
            var instanceA = Guid.NewGuid();
            var instanceB = Guid.NewGuid();
            dbContext.PluginInstances.Add(new PluginInstance(instanceA, "plugin.a", "Concurrent A", true, systemClock.UtcNow));
            dbContext.PluginInstances.Add(new PluginInstance(instanceB, "plugin.b", "Concurrent B", true, systemClock.UtcNow));
            await dbContext.SaveAllAsync();
            var captured = ConfigureAuditCapture();

            await Task.WhenAll(
                serviceA.ReloadInstanceAsync(actorUserId, instanceA, CancellationToken.None),
                serviceB.ReloadInstanceAsync(actorUserId, instanceB, CancellationToken.None));

            captured.Where(entry => entry.Action == "plugin.reload.requested")
                .ToDictionary(entry => entry.EntityId!.Value, entry => SerializeMetadata(entry.Metadata).GetProperty("toSha").GetString())
                .Should().Equal(new Dictionary<Guid, string?> { [instanceA] = shaA, [instanceB] = shaB });
        }
        finally
        {
            File.Delete(pathA);
            File.Delete(pathB);
        }
    }
}
