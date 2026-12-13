using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Bootstrap;
using Reeve.Cluster;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.Infrastructure.Tests.Cluster.Mutex;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledBootPassTests : PooledManagerTestBase, IAsyncLifetime
{
    private const string AbsentPoolType = "pool-fixture";
    private const string BareType = "pool-fixture-bare";
    private const string AbsentPool = "ghost";
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private PooledRig rig = null!;
    private PluginInstanceManager? manager;
    private PluginHostedService? service;

    public async ValueTask InitializeAsync()
    {
        rig = await PooledRig.StartAsync();
        HostServicesAre(PoolHostFakes.Create().Host);
    }

    public async ValueTask DisposeAsync()
    {
        if (service is not null)
        {
            await service.StopAsync(CancellationToken.None).WaitAsync(HangGuard);
        }

        if (manager is not null)
        {
            await manager.StopAllAsync(CancellationToken.None).WaitAsync(HangGuard);
        }

        await rig.DisposeAsync();
    }

    [Fact]
    public async Task With_a_pool_that_connects_from_outside_away_the_other_instances_start_and_boot_settles_without_a_wait()
    {
        InstallPoolFixture();
        var absent = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).Prepend(_instanceId).ToArray();
        var running = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();
        InstallBareTypeWith(running);
        AddInstances(AbsentPoolType, absent.Skip(1));
        rig.Assignments.Assign(AbsentPoolType, AbsentPool);
        manager = NewManager(pooledTypes: PooledFactories.TypesOver(
            rig.Replicas, new PoolCalls(() => rig.Replicas, TestPoolLaunches.Child()), rig.Bindings, rig.Time,
            options: new PluginsOptions { PluginsDirectory = _root }, assignments: rig.Assignments, verification: rig.Verifications));
        var startup = new PluginStartupState();
        service = BootService(startup);

        await service.StartAsync(CancellationToken.None).WaitAsync(HangGuard);
        await startup.WaitSettledAsync(CancellationToken.None).WaitAsync(HangGuard);

        foreach (var id in running)
        {
            await manager.SettledAsync(id).WaitAsync(HangGuard);
            manager.IsInstanceRunning(id).Should().BeTrue();
        }

        foreach (var id in absent)
        {
            manager.IsInstanceRunning(id).Should().BeFalse();
            manager.GetHealthSnapshot(id).FaultedReason.Should().Contain(PluginCallCodes.PoolNotRunning).And.Contain($"the pool '{AbsentPool}'");
        }

        startup.OverdueStarts().Should().BeEmpty();
    }

    [Fact]
    public async Task The_boot_pass_leaves_an_instance_of_a_pool_another_replica_hosts_without_fault_wait_or_warning()
    {
        InstallPoolFixture();
        rig.Assignments.Assign(AbsentPoolType, AbsentPool);
        manager = NewManager(
            registryFactory: rig.Factory, registryTypeId: AbsentPoolType,
            poolHostRule: FixedPoolHostRule.Never().HostedElsewhere(AbsentPool).PlacedBy(rig.Assignments),
            pooledTypes: PooledFactories.TypesOver(
                rig.Replicas, new PoolCalls(() => rig.Replicas, TestPoolLaunches.Child()), rig.Bindings, rig.Time,
                options: new PluginsOptions { PluginsDirectory = _root }, assignments: rig.Assignments, verification: rig.Verifications));
        var startup = new PluginStartupState();
        var logger = new RecordingLogger<PluginHostedService>();
        service = BootService(startup, logger);

        await service.StartAsync(CancellationToken.None).WaitAsync(HangGuard);
        await startup.WaitSettledAsync(CancellationToken.None).WaitAsync(HangGuard);

        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
        manager.GetHealthSnapshot(_instanceId).FaultedReason.Should().BeNull();
        startup.OverdueStarts().Should().BeEmpty();
        logger.Entries.Should().NotContain(entry => entry.Message.Contains(_instanceId.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_boot_pass_logs_no_Error_for_an_instance_that_waits_for_a_pool_that_connects_from_outside()
    {
        InstallPoolFixture();
        rig.Assignments.Assign(AbsentPoolType, AbsentPool);
        manager = NewManager(pooledTypes: PooledFactories.TypesOver(
            rig.Replicas, new PoolCalls(() => rig.Replicas, TestPoolLaunches.Child()), rig.Bindings, rig.Time,
            options: new PluginsOptions { PluginsDirectory = _root }, assignments: rig.Assignments, verification: rig.Verifications));
        var startup = new PluginStartupState();
        var logger = new RecordingLogger<PluginHostedService>();
        service = BootService(startup, logger);

        await service.StartAsync(CancellationToken.None).WaitAsync(HangGuard);
        await startup.WaitSettledAsync(CancellationToken.None).WaitAsync(HangGuard);

        logger.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning);
        logger.Entries.Should().Contain(entry => entry.Level == LogLevel.Debug && entry.Message.Contains("during startup", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_boot_pass_logs_no_Error_for_an_instance_that_waits_for_the_default_pool()
    {
        InstallPoolFixture();
        manager = NewManager(pooledTypes: PooledFactories.TypesOver(
            new NeverPublishedReplicas(), new PoolCalls(() => new NeverPublishedReplicas(), TestPoolLaunches.Child()), rig.Bindings, rig.Time,
            options: new PluginsOptions { PluginsDirectory = _root }));
        var startup = new PluginStartupState();
        var logger = new RecordingLogger<PluginHostedService>();
        service = BootService(startup, logger);

        await service.StartAsync(CancellationToken.None).WaitAsync(HangGuard);
        await rig.Time.WaitForTimerAsync(PooledPlugin.PoolComesUp, 1);
        rig.Time.Advance(PooledPlugin.PoolComesUp);
        await startup.WaitSettledAsync(CancellationToken.None).WaitAsync(HangGuard);

        logger.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning);
        logger.Entries.Should().Contain(entry => entry.Level == LogLevel.Debug && entry.Message.Contains("during startup", StringComparison.Ordinal));
    }

    private void InstallBareTypeWith(IReadOnlyCollection<Guid> instanceIds)
    {
        const string version = "1.1.0";
        Install(version, "PluginForPool/PluginForPool", BareType);
        using var db = NewDb();
        db.PluginInstallations.Add(new PluginInstallation(Guid.NewGuid(), BareType, version, Guid.NewGuid(), DateTimeOffset.UtcNow));
        db.SaveChanges();
        AddInstances(BareType, instanceIds);
    }

    private void AddInstances(string pluginTypeId, IEnumerable<Guid> instanceIds)
    {
        using var db = NewDb();
        foreach (var id in instanceIds)
        {
            db.PluginInstances.Add(new PluginInstance(id, pluginTypeId, "Instance", true, DateTimeOffset.UtcNow));
        }

        db.SaveChanges();
    }

    private PluginHostedService BootService(PluginStartupState startup, ILogger<PluginHostedService>? logger = null)
    {
        var scopes = EmptyInstallRecords.Scopes();
        var options = Options.Create(new PluginsOptions { PluginsDirectory = _root });
        return new PluginHostedService(
            manager!, Registry,
            new WasmBootRegistrationActivator(Substitute.For<IWasmRegistrar>(), Registry, options,
                NullLogger<WasmBootRegistrationActivator>.Instance, scopes, _records),
            new PluginArtifactBootReconciler(scopes, Substitute.For<IPluginArtifactRePull>(), NullLogger<PluginArtifactBootReconciler>.Instance),
            new PluginOrphanArtifactBootReporter(
                new Reeve.Tests.Shared.Fakes.FakePluginInstallationRecords(), options, NullLogger<PluginOrphanArtifactBootReporter>.Instance),
            scopes, CreateInstanceRowStore(InstallRecordScopes()), new SafeModeState(false, null), startup, new FakePhase(ReplicaPhase.Serving),
            rig.Time, logger ?? NullLogger<PluginHostedService>.Instance);
    }
}
