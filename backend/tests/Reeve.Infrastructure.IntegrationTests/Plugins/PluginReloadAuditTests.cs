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
using ApplicationAuditEntry = Reeve.Application.Auditing.AuditEntry;
using Reeve.Workloads.Testing;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginReloadAuditTests
{
    private readonly IAuthorizationService authorizationService = Substitute.For<IAuthorizationService>();
    private readonly IPluginInstanceManager pluginInstanceManager = Substitute.For<IPluginInstanceManager>();
    private readonly IPluginAssemblyChangeStore assemblyChangeStore = Substitute.For<IPluginAssemblyChangeStore>();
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
            new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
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
            assemblyChangeStore,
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
            new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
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
            assemblyChangeStore,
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

    private static IPluginFactory CreateFactory(string typeId, string displayName = "Test Plugin")
    {
        var factory = Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns(typeId);
        factory.DisplayName.Returns(displayName);
        factory.Description.Returns("A test plugin.");
        factory.Category.Returns(PluginCategory.Input);
        factory.ConfigurationSchema.Returns([
            new PluginConfigField("host", "Host", PluginConfigFieldType.Text, true, false, null, null)
        ]);
        return factory;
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

    [Fact]
    public async Task ReloadInstanceAsync_audit_toSha_is_on_disk_SHA_when_change_store_returns_null()
    {
        var factory = CreateFactory("plugin.test");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = factory };
        var (service, dbContext) = CreateService(
            nameof(ReloadInstanceAsync_audit_toSha_is_on_disk_SHA_when_change_store_returns_null),
            factories);

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Race Test", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        var fixtureBytes = Encoding.UTF8.GetBytes("fixture:race-fixture-2026-05-22:" + Guid.NewGuid());
        var (assemblyPath, onDiskSha) = await WriteTempDllAsync(fixtureBytes);

        try
        {
            const string staleLoadedSha = "abababababababababababababababababababababababababababababababab";
            pluginInstanceManager.GetHealthSnapshot(instanceId)
                .Returns(new PluginRuntimeHealthSnapshot(PluginHealthStatus.Healthy, null, null, 0, null, assemblyPath, "plugin.test"));
            pluginInstanceManager.GetLoadedAssemblySha(assemblyPath).Returns(staleLoadedSha);

            assemblyChangeStore.GetPendingSha(assemblyPath).Returns((string?)null);

            var captured = ConfigureAuditCapture();

            await service.ReloadInstanceAsync(actorUserId, instanceId, CancellationToken.None);

            var requested = captured.Should().ContainSingle(e => e.Action == "plugin.reload.requested").Subject;
            var metadata = SerializeMetadata(requested.Metadata);

            metadata.GetProperty("toSha").ValueKind.Should().NotBe(JsonValueKind.Null,
                "toSha must NOT be null just because the change-store is empty");
            metadata.GetProperty("toSha").GetString().Should().Be(onDiskSha,
                "toSha must equal the SHA-256 of the bytes we just wrote to the DLL on disk");
            metadata.GetProperty("toSha").GetString().Should().NotBe(staleLoadedSha,
                "toSha must reflect disk, not the (pretend-stale) in-memory loaded SHA");

            metadata.GetProperty("toSha").GetString().Should().MatchRegex("^[0-9a-f]{64}$",
                "toSha must be 64 lower-case hex chars (no separators / prefix)");
        }
        finally
        {
            File.Delete(assemblyPath);
        }
    }

    [Fact]
    public async Task ReloadInstanceAsync_audit_toSha_reflects_current_disk_bytes_when_file_was_replaced()
    {
        var factory = CreateFactory("plugin.test");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = factory };
        var (service, dbContext) = CreateService(
            nameof(ReloadInstanceAsync_audit_toSha_reflects_current_disk_bytes_when_file_was_replaced),
            factories);

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Replace Test", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        var oldBytes = Encoding.UTF8.GetBytes("fixture:OLD-bytes-fixture");
        var oldSha = Convert.ToHexString(SHA256.HashData(oldBytes)).ToLowerInvariant();

        var newBytes = Encoding.UTF8.GetBytes("fixture:NEW-bytes-fixture-after-operator-swap");
        var newSha = Convert.ToHexString(SHA256.HashData(newBytes)).ToLowerInvariant();
        newSha.Should().NotBe(oldSha, "fixture sanity: old/new bytes must hash differently");

        var assemblyPath = Path.Combine(Path.GetTempPath(), $"probe-replace-{Guid.NewGuid():N}.dll");
        await File.WriteAllBytesAsync(assemblyPath, newBytes);

        try
        {
            pluginInstanceManager.GetHealthSnapshot(instanceId)
                .Returns(new PluginRuntimeHealthSnapshot(PluginHealthStatus.Healthy, null, null, 0, null, assemblyPath, "plugin.test"));
            pluginInstanceManager.GetLoadedAssemblySha(assemblyPath).Returns(oldSha);
            assemblyChangeStore.GetPendingSha(assemblyPath).Returns((string?)null);

            var captured = ConfigureAuditCapture();

            await service.ReloadInstanceAsync(actorUserId, instanceId, CancellationToken.None);

            var requested = captured.Should().ContainSingle(e => e.Action == "plugin.reload.requested").Subject;
            var metadata = SerializeMetadata(requested.Metadata);

            metadata.GetProperty("fromSha").GetString().Should().Be(oldSha,
                "fromSha is the in-memory loaded SHA — the cached pre-swap value (unchanged)");
            metadata.GetProperty("toSha").GetString().Should().Be(newSha,
                "toSha must reflect the NEW bytes currently on disk (the content the reload is about to install)");
            metadata.GetProperty("toSha").GetString().Should().NotBe(oldSha,
                "toSha must NOT echo the stale loaded SHA when the file has been replaced");
        }
        finally
        {
            File.Delete(assemblyPath);
        }
    }

    [Fact]
    public async Task Concurrent_reloads_of_distinct_instances_each_record_their_own_on_disk_toSha()
    {
        var factory = CreateFactory("plugin.test");
        var factories = new Dictionary<string, IPluginFactory> { ["plugin.test"] = factory };
        var testName = nameof(Concurrent_reloads_of_distinct_instances_each_record_their_own_on_disk_toSha);
        var (serviceA, dbContext) = CreateService(testName, factories);
        var serviceB = CreateSecondService(testName, factories);

        var instanceA = Guid.NewGuid();
        var instanceB = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceA, "plugin.test", "Concurrent A", true, systemClock.UtcNow));
        dbContext.PluginInstances.Add(new PluginInstance(instanceB, "plugin.test", "Concurrent B", true, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        var (pathA, shaA) = await WriteTempDllAsync(Encoding.UTF8.GetBytes("fixture:concurrent-A:" + Guid.NewGuid()));
        var (pathB, shaB) = await WriteTempDllAsync(Encoding.UTF8.GetBytes("fixture:concurrent-B:" + Guid.NewGuid()));
        shaA.Should().NotBe(shaB, "fixture sanity: distinct content must hash differently");

        try
        {
            pluginInstanceManager.GetHealthSnapshot(instanceA)
                .Returns(new PluginRuntimeHealthSnapshot(PluginHealthStatus.Healthy, null, null, 0, null, pathA, "plugin.test"));
            pluginInstanceManager.GetHealthSnapshot(instanceB)
                .Returns(new PluginRuntimeHealthSnapshot(PluginHealthStatus.Healthy, null, null, 0, null, pathB, "plugin.test"));
            pluginInstanceManager.GetLoadedAssemblySha(pathA).Returns("aaaa" + new string('0', 60));
            pluginInstanceManager.GetLoadedAssemblySha(pathB).Returns("bbbb" + new string('0', 60));
            assemblyChangeStore.GetPendingSha(pathA).Returns((string?)null);
            assemblyChangeStore.GetPendingSha(pathB).Returns((string?)null);

            var captured = ConfigureAuditCapture();

            var reloadA = serviceA.ReloadInstanceAsync(actorUserId, instanceA, CancellationToken.None);
            var reloadB = serviceB.ReloadInstanceAsync(actorUserId, instanceB, CancellationToken.None);
            await Task.WhenAll(reloadA, reloadB);

            var requestedEntries = captured.Where(e => e.Action == "plugin.reload.requested").ToList();
            requestedEntries.Should().HaveCount(2, "exactly two requested entries — one per concurrent reload");

            var byInstance = requestedEntries.ToDictionary(
                e =>
                {
                    var md = SerializeMetadata(e.Metadata);
                    return md.GetProperty("instanceId").GetGuid();
                },
                e => SerializeMetadata(e.Metadata));

            byInstance.Should().ContainKey(instanceA);
            byInstance.Should().ContainKey(instanceB);

            byInstance[instanceA].GetProperty("toSha").GetString().Should().Be(shaA,
                "instance A's audit row must carry instance A's on-disk SHA");
            byInstance[instanceB].GetProperty("toSha").GetString().Should().Be(shaB,
                "instance B's audit row must carry instance B's on-disk SHA");

            byInstance[instanceA].GetProperty("toSha").GetString().Should().NotBe(shaB,
                "no cross-contamination — A's toSha must not be B's");
            byInstance[instanceB].GetProperty("toSha").GetString().Should().NotBe(shaA,
                "no cross-contamination — B's toSha must not be A's");
        }
        finally
        {
            File.Delete(pathA);
            File.Delete(pathB);
        }
    }
}
