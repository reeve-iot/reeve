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
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.EntityFrameworkCore.Persistence;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginUninstallTypeTests
{
    private const string ModelOnly = "Host=model-only;Database=model-only";

    [Theory]
    [InlineData("system")]
    [InlineData("System")]
    public async Task It_refuses_a_platform_owned_type_without_removing_anything(string requestedTypeId)
    {
        await using var db = ModelOnlyContext();
        var artifactDeleter = Substitute.For<IPluginInstalledArtifactDeleter>();
        var service = CreateService(db, artifactDeleter);

        var act = () => service.UninstallTypeAsync(Guid.NewGuid(), requestedTypeId, CancellationToken.None);

        await act.Should().ThrowAsync<PluginTypeNotFoundException>(
            "its seeded instance only makes the refusal a dead end: the operator is told to delete an instance "
            + "that the instance endpoint then reports as absent");
        artifactDeleter.DidNotReceive().TryDeleteInstalledArtifact(Arg.Any<string>());

        db.ChangeTracker.Entries().Should().BeEmpty(
            "the platform owns this instance, so nothing about a refused uninstall may touch it");
    }

    [Fact]
    public async Task A_delete_cut_by_the_reclaim_deadline_is_audited_as_deadline_passed_with_every_artifact_after_it()
    {
        using var deadline = new CancellationTokenSource();
        var artifactStore = ArtifactsWrittenAnHourAgo();
        artifactStore.DeleteAsync("sha256:cut", Arg.Any<CancellationToken>()).Returns(async call =>
        {
            await deadline.CancelAsync();
            await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
            return true;
        });
        var (auditWriter, written) = RecordingAuditWriter();
        await using var db = EmptyInMemoryContext();
        var service = CreateService(db, Substitute.For<IPluginInstalledArtifactDeleter>(), auditWriter, artifactStore, GrantingLocks());

        await service.DeleteFreedArtifactObjectsAsync(
            Guid.NewGuid(),
            [("sha256:cut", Guid.NewGuid(), "acme.cut"), ("sha256:after", Guid.NewGuid(), "acme.after")],
            deadline.Token);

        written.Should().Equal(
            [("sha256:cut", "reclaim_deadline_passed", false), ("sha256:after", "reclaim_deadline_passed", false)],
            "the deadline, not a storage fault, stopped the delete, and its audit must not ride on the expired token");
    }

    [Fact]
    public async Task A_delete_that_faults_before_the_deadline_is_audited_as_a_failed_delete()
    {
        using var deadline = new CancellationTokenSource();
        var artifactStore = ArtifactsWrittenAnHourAgo();
        artifactStore.DeleteAsync("sha256:faulted", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<bool>(new OperationCanceledException("a storage client timeout")));
        var (auditWriter, written) = RecordingAuditWriter();
        await using var db = EmptyInMemoryContext();
        var service = CreateService(db, Substitute.For<IPluginInstalledArtifactDeleter>(), auditWriter, artifactStore, GrantingLocks());

        await service.DeleteFreedArtifactObjectsAsync(
            Guid.NewGuid(), [("sha256:faulted", Guid.NewGuid(), "acme.faulted")], deadline.Token);

        written.Should().Equal([("sha256:faulted", "artifact_delete_failed", false)]);
    }

    private static ReeveDbContext EmptyInMemoryContext() =>
        new(new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static IPluginArtifactStore ArtifactsWrittenAnHourAgo()
    {
        var store = Substitute.For<IPluginArtifactStore>();
        store.GetLastWrittenUtcAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(DateTimeOffset.UnixEpoch.AddHours(-1));
        return store;
    }

    private static Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider GrantingLocks()
    {
        var mutex = Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutex>();
        mutex.Lost.Returns(CancellationToken.None);
        var locks = Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>();
        locks.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(mutex);
        return locks;
    }

    private static (IAuditWriter Writer, List<(string Digest, string Reason, bool TokenCancelled)> Written) RecordingAuditWriter()
    {
        var written = new List<(string, string, bool)>();
        var writer = Substitute.For<IAuditWriter>();
        writer.When(w => w.WriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>()))
            .Do(call =>
            {
                var metadata = System.Text.Json.JsonSerializer.SerializeToElement(call.Arg<AuditEntry>().Metadata);
                written.Add((
                    metadata.GetProperty("artifactSha256").GetString()!,
                    metadata.GetProperty("reason").GetString()!,
                    call.Arg<CancellationToken>().IsCancellationRequested));
            });
        return (writer, written);
    }

    private static ReeveDbContext ModelOnlyContext() =>
        new(new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(ModelOnly).Options);

    private static PluginManagementService CreateService(
        ReeveDbContext db,
        IPluginInstalledArtifactDeleter artifactDeleter,
        IAuditWriter? auditWriter = null,
        IPluginArtifactStore? artifactStore = null,
        Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider? locks = null)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(DateTimeOffset.UnixEpoch);

        return new PluginManagementService(
            db,
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>(),
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelJobSignal>(),
            new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>()),
            new Reeve.Infrastructure.Secrets.SecretProviderRegistry([]),
            Substitute.For<IPluginInstanceManager>(),
            Substitute.For<IPluginAssemblyChangeStore>(),
            auditWriter ?? Substitute.For<IAuditWriter>(),
            Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(
                db,
                DataProtectionProvider.Create(nameof(PluginUninstallTypeTests)),
                NullLogger<IntegrationSettingsStore>.Instance),
            Substitute.For<IAuthorizationService>(),
            clock,
            new StaticOptionsMonitor<PluginsOptions>(new PluginsOptions()),
            Substitute.For<IDeploymentConsentStore>(),
            Substitute.For<IWorkloadInstanceRepository>(),
            new WorkloadsDbContext(
                new DbContextOptionsBuilder<WorkloadsDbContext>().UseNpgsql(ModelOnly).Options, new WorkloadsStoreOptions()),
            artifactDeleter: artifactDeleter,
            replicaIdentity: NSubstitute.Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>(),
            activeUpdates: Substitute.For<IActivePluginUpdates>(),
            consentEnforcer: null,
            historySweep: new Reeve.Infrastructure.Devices.DeviceHistorySweepSignal(TimeProvider.System, new Reeve.Infrastructure.Tests.Cluster.FakeClusterBus()), workloadParameterSecretCodec: new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("plugin-management-tests")), deviceAlerts: NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), changeLog: NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(),
            activationGate: new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            artifactStore: artifactStore ?? Substitute.For<IPluginArtifactStore>(),
            distributedLockProvider: locks ?? Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>(),
            pluginHealthView: TestPluginHealth.Local(Substitute.For<IPluginInstanceManager>()),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>(), runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            flows: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Flows.IPluginFlows>());
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
        where T : class
    {
        public T CurrentValue { get; } = value;
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
