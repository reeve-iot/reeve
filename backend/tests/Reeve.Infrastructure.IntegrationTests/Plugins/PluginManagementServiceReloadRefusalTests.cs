using AwesomeAssertions;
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
using Reeve.Workloads.Testing;
using ApplicationAuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginManagementServiceReloadRefusalTests
{
    private const string PluginTypeId = "plugin.test";

    private readonly Guid _instanceId = Guid.NewGuid();
    private readonly IPluginInstanceManager _instances = Substitute.For<IPluginInstanceManager>();
    private readonly IPluginAssemblyChangeStore _assemblyChanges = Substitute.For<IPluginAssemblyChangeStore>();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();
    private readonly IAuthorizationService _authorization = Substitute.For<IAuthorizationService>();
    private readonly DateTimeOffset _now = new(2026, 9, 29, 12, 0, 0, TimeSpan.Zero);
    private readonly string _assemblyPath = Path.Combine(Path.GetTempPath(), $"reload-refusal-{Guid.NewGuid():N}.dll");

    [Fact]
    public async Task A_reload_whose_start_its_row_refused_fails_and_keeps_the_pending_sha()
    {
        await using var db = await StageEnabledInstanceAsync();

        _instances.IsInstanceRunning(_instanceId).Returns(false);

        try
        {
            await CreateService(db).Invoking(s => s.ReloadInstanceAsync(Guid.NewGuid(), _instanceId, CancellationToken.None))
                .Should().ThrowAsync<InvalidOperationException>()
                .WithMessage($"*'{_instanceId}' was disabled or removed*");

            await _audit.Received(1).WriteAsync(
                Arg.Is<ApplicationAuditEntry>(e => e.Action == "plugin.reload.failed" && e.EntityId == _instanceId),
                Arg.Any<CancellationToken>());
            await _audit.DidNotReceive().WriteAsync(
                Arg.Is<ApplicationAuditEntry>(e => e.Action == "plugin.reload.completed"), Arg.Any<CancellationToken>());
            _assemblyChanges.DidNotReceiveWithAnyArgs().ClearPendingSha(default!);
        }
        finally
        {
            File.Delete(_assemblyPath);
        }
    }

    [Fact]
    public async Task A_reload_whose_instance_is_running_completes_and_clears_the_pending_sha()
    {
        await using var db = await StageEnabledInstanceAsync();
        _instances.IsInstanceRunning(_instanceId).Returns(true);

        try
        {
            var response = await CreateService(db).ReloadInstanceAsync(Guid.NewGuid(), _instanceId, CancellationToken.None);

            response.InstanceId.Should().Be(_instanceId);
            await _audit.Received(1).WriteAsync(
                Arg.Is<ApplicationAuditEntry>(e => e.Action == "plugin.reload.completed" && e.EntityId == _instanceId),
                Arg.Any<CancellationToken>());
            _assemblyChanges.Received(1).ClearPendingSha(_assemblyPath);
        }
        finally
        {
            File.Delete(_assemblyPath);
        }
    }

    private async Task<ReeveDbContext> StageEnabledInstanceAsync()
    {
        var db = await TestDbContextFactory.CreateAsync();
        db.PluginInstances.Add(new PluginInstance(_instanceId, PluginTypeId, "Reload Test", true, _now));
        await db.SaveChangesAsync();
        await File.WriteAllBytesAsync(_assemblyPath, "bytes that hash like a replaced DLL"u8.ToArray());
        _instances.GetHealthSnapshot(_instanceId).Returns(
            new PluginRuntimeHealthSnapshot(PluginHealthStatus.Healthy, null, null, 0, null, _assemblyPath, PluginTypeId));
        return db;
    }

    private PluginManagementService CreateService(ReeveDbContext db)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(_now);

        return new PluginManagementService(
            db,
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>(),
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelJobSignal>(),
            new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>()),
            new Reeve.Infrastructure.Secrets.SecretProviderRegistry([]),
            _instances,
            _assemblyChanges,
            _audit,
            Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(
                db, TestDbContextFactory.DataProtectionProvider, NullLogger<IntegrationSettingsStore>.Instance),
            _authorization,
            clock,
            new StaticOptionsMonitor<PluginsOptions>(new PluginsOptions()),
            HostModuleStore.ConsentStore(db),
            HostModuleStore.InstanceRepository(db),
            HostModuleStore.Context(db),
            replicaIdentity: NSubstitute.Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>(),
            activeUpdates: Substitute.For<IActivePluginUpdates>(),
            consentEnforcer: null,
            historySweep: new Reeve.Infrastructure.Devices.DeviceHistorySweepSignal(TimeProvider.System, new Reeve.Infrastructure.Tests.Cluster.FakeClusterBus()), workloadParameterSecretCodec: new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("plugin-management-tests")), deviceAlerts: NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), changeLog: NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(),
            activationGate: new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            artifactStore: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IPluginArtifactStore>(),
            distributedLockProvider: NSubstitute.Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>(),
            pluginHealthView: TestPluginHealth.Local(_instances),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>(), runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            flows: TestPluginFlows.InProcess(_instances));
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
        where T : class
    {
        public T CurrentValue { get; } = value;
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
