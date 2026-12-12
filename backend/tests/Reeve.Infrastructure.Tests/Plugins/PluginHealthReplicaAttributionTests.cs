using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using Xunit;
using Reeve.Workloads.Testing;
using Reeve.Application.Bootstrap;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginHealthReplicaAttributionTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 28, 12, 0, 0, TimeSpan.Zero);

    private readonly IWorkloadInstanceRepository workloads = Substitute.For<IWorkloadInstanceRepository>();
    private readonly IAdapterSessionPresence sessions = Substitute.For<IAdapterSessionPresence>();
    private readonly IWorkloadPresenceStore presence = Substitute.For<IWorkloadPresenceStore>();
    private readonly Dictionary<string, ReplicaStatusReport> published = new(StringComparer.Ordinal);

    [Fact]
    public async Task Two_replicas_return_the_same_status_and_message_and_each_its_own_live_report_beside_it()
    {
        var (instanceId, dbName) = await SeedAsync();
        GivenWorkload(instanceId, WorkloadInstanceState.Healthy, AdapterSessionReading.Present, owner: "reeve-backend-0");
        Publish("reeve-backend-0", instanceId, "Ready; 132 frames.");
        Publish("reeve-backend-1", instanceId, "Session on another replica.");

        await using var db0 = CreateDbContext(dbName);
        var pod0 = CreateService(db0, "reeve-backend-0", new PluginHealthReport(PluginHealthStatus.Healthy, "Ready; 140 frames.", Now));
        await using var db1 = CreateDbContext(dbName);
        var pod1 = CreateService(db1, "reeve-backend-1", new PluginHealthReport(PluginHealthStatus.Healthy, "Session on another replica.", Now));

        var fromPod0 = await pod0.GetInstanceAsync(Guid.NewGuid(), instanceId, CancellationToken.None);
        var fromPod1 = await pod1.GetInstanceAsync(Guid.NewGuid(), instanceId, CancellationToken.None);
        var listedByPod1 = (await pod1.GetInstancesAsync(Guid.NewGuid(), CancellationToken.None)).Single();

        foreach (var response in new[] { fromPod0, fromPod1, listedByPod1 })
        {
            response.HealthStatus.Should().Be("Healthy");
            response.HealthMessage.Should().Be("Ready; 132 frames.", "every replica reads the owner's published report, not its own live one");
            response.HealthReplicaId.Should().Be("reeve-backend-0");
        }

        fromPod0.ReplicaHealthMessage.Should().Be("Ready; 140 frames.");
        fromPod1.ReplicaHealthMessage.Should().Be("Session on another replica.");
        fromPod1.ReplicaId.Should().Be("reeve-backend-1", "the per-replica fields still say who served the request");
    }

    [Fact]
    public async Task A_failed_workload_is_the_fleets_verdict_while_the_serving_replicas_plugin_still_reports_healthy()
    {
        var (instanceId, dbName) = await SeedAsync();
        GivenWorkload(instanceId, WorkloadInstanceState.Failed, AdapterSessionReading.Absent, owner: null);
        Publish("reeve-backend-0", instanceId, "Ready.");

        await using var db = CreateDbContext(dbName);
        var response = await CreateService(db, "reeve-backend-0", new PluginHealthReport(PluginHealthStatus.Healthy, "Ready.", Now))
            .GetInstanceAsync(Guid.NewGuid(), instanceId, CancellationToken.None);

        response.HealthStatus.Should().Be("Unhealthy");
        response.HealthReplicaId.Should().BeNull("the workload decided the verdict, not a replica's plugin report");
        response.ReplicaHealthStatus.Should().Be("Healthy", "a reload on this replica is confirmed by its own report");
    }

    private static async Task<(Guid InstanceId, string DbName)> SeedAsync()
    {
        var dbName = $"plugin-health-replica-{Guid.NewGuid():N}";
        var instanceId = Guid.NewGuid();
        await using var seed = CreateDbContext(dbName);
        seed.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Test", true, Now));
        seed.IntegrationStatuses.Add(BuildStatus(instanceId));
        await seed.SaveChangesAsync();
        return (instanceId, dbName);
    }

    private void GivenWorkload(Guid instanceId, WorkloadInstanceState state, AdapterSessionReading reading, string? owner)
    {
        var row = WorkloadInstance.Create(Guid.NewGuid(), instanceId, "plugin.test", "simulator", Now);
        row.TransitionTo(WorkloadInstanceState.Deploying, WorkloadStateReason.Provisioning, null, Now);
        row.TransitionTo(state, WorkloadStateReason.HealthLost, null, Now);
        workloads.ListByPluginInstanceAsync(instanceId, Arg.Any<CancellationToken>()).Returns([row]);
        workloads.ListAllAsync(Arg.Any<CancellationToken>()).Returns([row]);
        sessions.ReadRowsAsync(Arg.Any<IReadOnlyList<WorkloadInstance>>(), Arg.Any<CancellationToken>()).Returns(new AdapterSessionRead(reading, [row]));
        presence.TryGetAsync(row.Id, Arg.Any<CancellationToken>()).Returns(owner is null ? null
            : new WorkloadPresenceEntry(row.Id, owner, Guid.NewGuid(), "spec", "1.0", null, "1", "1", Now, Now, 15));
    }

    private void Publish(string replicaId, Guid instanceId, string message) =>
        published[replicaId] = new ReplicaStatusReport(replicaId, "8.2.3", Now, false, null, true, [], [], true, [], null, null, Now, [],
            PluginHealth: [new PluginInstanceHealthStatus(instanceId, nameof(PluginHealthStatus.Healthy), message)]);

    private static ReeveDbContext CreateDbContext(string name) =>
        new(new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(name).Options);

    private static IntegrationStatus BuildStatus(Guid instanceId) => new(
        Guid.NewGuid(),
        instanceId,
        IntegrationHealthStatus.Healthy,
        Now,
        null);

    private PluginManagementService CreateService(
        ReeveDbContext db,
        string replicaId,
        PluginHealthReport health)
    {
        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetHealth(Arg.Any<Guid>()).Returns(health);
        instanceManager.GetHealthSnapshot(Arg.Any<Guid>())
            .Returns(new PluginRuntimeHealthSnapshot(health.Status, health.Message, null, 0, null, null, null));

        IReplicaIdentity identity = new ReplicaIdentity(replicaId);
        var clustered = Substitute.For<IOwnershipCoordinationMode>();
        clustered.IsClustered.Returns(true);
        var roster = Substitute.For<IReplicaRosterReader>();
        roster.ReadAsync(Arg.Any<CancellationToken>()).Returns(_ => ReplicaRoster.Compose(replicaId, true, [],
            published.Keys.Append(replicaId).Distinct().Select(id => new ReplicaMember(id, "8.2.3", Now)).ToArray(),
            new Dictionary<string, ReplicaStatusReport>(published, StringComparer.Ordinal), Now, TimeSpan.FromMinutes(15)));
        var view = new PluginHealthView(Substitute.For<IPluginFaultSnapshot>(), identity, clustered, roster, workloads, sessions, presence, TimeProvider.System,
            new Reeve.Infrastructure.Plugins.PoolAbsenceRule(new Reeve.Infrastructure.Plugins.PluginRegistry(new Dictionary<string, Reeve.PluginAbstractions.IPluginFactory>(), new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([])), new Reeve.Tests.Shared.FixedPoolAssignments(), NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Pools.IPoolPresence>(), TimeProvider.System, Reeve.Tests.Shared.StartedHosts.StartedNow(TimeProvider.System), TestPoolLaunches.Child()), TestPoolLaunches.ChildFailures(), new FixedPoolAlertFacts(), NullLogger<PluginHealthView>.Instance);

        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);

        return new PluginManagementService(
            db,
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>(),
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelJobSignal>(),
            new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([])),
            new Reeve.Infrastructure.Secrets.SecretProviderRegistry([]),
            instanceManager,
            Substitute.For<IPluginAssemblyChangeStore>(),
            Substitute.For<IAuditWriter>(),
            Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(
                db,
                DataProtectionProvider.Create(nameof(PluginHealthReplicaAttributionTests)),
                NullLogger<IntegrationSettingsStore>.Instance),
            Substitute.For<IAuthorizationService>(),
            clock,
            new StaticOptionsMonitor<PluginsOptions>(new PluginsOptions()),
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db),
            Reeve.Workloads.Testing.HostModuleStore.InstanceRepository(db),
            Reeve.Workloads.Testing.HostModuleStore.Context(db),
            replicaIdentity: identity,
            activeUpdates: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>(),
            consentEnforcer: null,
            historySweep: new Reeve.Infrastructure.Devices.DeviceHistorySweepSignal(TimeProvider.System, new Reeve.Infrastructure.Tests.Cluster.FakeClusterBus()), workloadParameterSecretCodec: new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("plugin-management-tests")), deviceAlerts: NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), changeLog: NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(),
            activationGate: new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            artifactStore: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IPluginArtifactStore>(),
            distributedLockProvider: NSubstitute.Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>(),
            pluginHealthView: view,
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>(), runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            flows: TestPluginFlows.InProcess(instanceManager),
            poolHostRefusals: FixedPoolHostRefusals.Never());
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
        where T : class
    {
        public T CurrentValue { get; } = value;
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
