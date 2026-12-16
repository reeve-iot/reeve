using Reeve.PluginAbstractions;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;
using NSubstitute;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledNonHostStartTests : PooledManagerTestBase, IAsyncLifetime
{
    private const string FixtureTypeId = "pool-fixture";
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly FixedPoolHostRule rule = FixedPoolHostRule.Never();
    private readonly RecordingLog<PluginInstanceManager> log = new();
    private PooledRig rig = null!;
    private PluginInstanceManager? manager;

    public async ValueTask InitializeAsync()
    {
        rig = await PooledRig.StartAsync();
        HostServicesAre(PoolHostFakes.Create().Host);
    }

    public async ValueTask DisposeAsync()
    {
        if (manager is not null)
        {
            await manager.StopAllAsync(CancellationToken.None);
        }

        await rig.DisposeAsync();
    }

    [Fact]
    public async Task A_start_on_a_replica_that_does_not_host_the_pool_ends_not_started_and_leaves_no_trace()
    {
        InstallPoolFixture();
        SetConfig();
        rule.HostedElsewhere(PoolIds.Default).PlacedBy(rig.Assignments);
        manager = PooledManager();

        var result = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);

        result.Should().Be(new CallResult.NotStarted(NotStartedReason.NotPoolHost));
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
        manager.GetHealthSnapshot(_instanceId).FaultedReason.Should().BeNull();
        manager.RuntimeRecords.Get(_instanceId).Should().BeNull("the starting record was removed");
        manager.RecoveryBackoff.RetryAt(_instanceId).Should().BeNull("a skip is no failed start");
        rig.Calls.CountOf(LifecycleTargets.Create).Should().Be(0);
        rig.Bindings.InstancesBoundTo(rig.ReplicaId).Should().BeEmpty();
        log.At(LogLevel.Warning).Should().BeEmpty();
        log.At(LogLevel.Error).Should().BeEmpty();
        log.At(LogLevel.Debug).Should().ContainSingle(line => line.Contains("not hosted", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_start_on_a_non_host_clears_the_standing_fault_a_lost_pool_left()
    {
        InstallPoolFixture();
        SetConfig();
        manager = PooledManager();
        await rig.LoseReplica();
        (await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard))
            .Should().BeOfType<CallResult.Failed>();
        manager.GetHealthSnapshot(_instanceId).FaultedReason.Should().Contain(PooledCallFailures.NotConnected(PoolIds.Default));
        rule.HostedElsewhere(PoolIds.Default).PlacedBy(rig.Assignments);

        var result = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);

        result.Should().Be(new CallResult.NotStarted(NotStartedReason.NotPoolHost));
        manager.GetHealthSnapshot(_instanceId).FaultedReason.Should().BeNull();
    }

    [Fact]
    public async Task The_sweep_requests_nothing_for_an_instance_the_replica_does_not_host_and_logs_nothing()
    {
        InstallPoolFixture();
        SetConfig();
        rule.HostedElsewhere(PoolIds.Default).PlacedBy(rig.Assignments);
        manager = PooledManager();
        _records.MarkBootFinished();

        manager.SelectInstancesNeedingRecovery([(_instanceId, FixtureTypeId)]).Should().BeEmpty();
        (await manager.RecoverEnabledInstancesAsync(CancellationToken.None).WaitAsync(HangGuard)).Should().Be(0);

        log.Everything().Should().BeEmpty();
        manager.GetHealthSnapshot(_instanceId).FaultedReason.Should().BeNull();
    }

    [Fact]
    public async Task The_sweep_keeps_an_instance_with_a_standing_fault_so_one_attempt_clears_it()
    {
        InstallPoolFixture();
        SetConfig();
        manager = PooledManager();
        await rig.LoseReplica();
        await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);
        manager.GetHealthSnapshot(_instanceId).FaultedReason.Should().Contain(PooledCallFailures.NotConnected(PoolIds.Default));
        rule.HostedElsewhere(PoolIds.Default).PlacedBy(rig.Assignments);
        manager.RecoveryBackoff.Reset(_instanceId);

        manager.SelectInstancesNeedingRecovery([(_instanceId, FixtureTypeId)]).Should().Equal(_instanceId);
        (await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard))
            .Should().Be(new CallResult.NotStarted(NotStartedReason.NotPoolHost));

        manager.SelectInstancesNeedingRecovery([(_instanceId, FixtureTypeId)]).Should().BeEmpty();
    }

    [Fact]
    public async Task An_instance_of_a_type_that_does_not_run_in_a_pool_starts_although_the_rule_holds_for_the_default_pool()
    {
        using (var db = NewDb())
        {
            db.PluginInstances.Add(new PluginInstance(_instanceId, TypeId, "Instance", true, DateTimeOffset.UtcNow));
            db.SaveChanges();
        }

        rule.HostedElsewhere(PoolIds.Default);
        manager = NewManager(registryFactory: new StubFactory(), poolHostRule: rule, logger: log);
        _records.MarkBootFinished();

        manager.SelectInstancesNeedingRecovery([(_instanceId, TypeId)]).Should().Equal(_instanceId);
        var result = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);

        result.Should().BeOfType<CallResult.Ok>();
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
    }

    [Fact]
    public async Task A_restart_that_ends_on_a_non_host_leaves_the_workload_frames_of_the_instance_resolvable()
    {
        InstallPoolFixture();
        SetConfig();
        await using var ingestion = new RealWorkloadIngestion(Guid.NewGuid(), _instanceId, FixtureTypeId);
        WorkloadIngestion = ingestion.Resolver;
        manager = PooledManager();
        (await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard)).Should().BeOfType<CallResult.Ok>();
        (await ingestion.ResolvesAsync()).Should().BeTrue();
        rule.HostedElsewhere(PoolIds.Default).PlacedBy(rig.Assignments);

        var result = await manager.RestartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);

        result.Should().Be(new CallResult.NotStarted(NotStartedReason.NotPoolHost));
        (await ingestion.ResolvesAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task A_skip_with_a_remote_copy_handed_out_asks_the_local_sessions_to_reconnect()
    {
        InstallPoolFixture();
        SetConfig();
        var remote = new RemotePluginRig();
        var remotes = new FakeRemotePlugins();
        remotes.Add(new RemotePlugin(_instanceId, FixtureTypeId, PoolIds.Default, true, remote.Plugin));
        var requester = Substitute.For<IWorkloadSessionResyncRequester>();
        SessionResync = requester;
        rule.HostedElsewhere(PoolIds.Default).PlacedBy(rig.Assignments);
        manager = PooledManager(remotes);

        await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);

        await requester.Received(1).RequestResyncAsync(_instanceId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_skip_with_no_remote_copy_handed_out_asks_no_session_to_reconnect()
    {
        InstallPoolFixture();
        SetConfig();
        var requester = Substitute.For<IWorkloadSessionResyncRequester>();
        SessionResync = requester;
        rule.HostedElsewhere(PoolIds.Default).PlacedBy(rig.Assignments);
        manager = PooledManager();

        await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);

        await requester.DidNotReceiveWithAnyArgs().RequestResyncAsync(default, default);
    }

    private PluginInstanceManager PooledManager(FakeRemotePlugins? remotes = null) =>
        NewManager(
            registryFactory: rig.Factory, registryTypeId: FixtureTypeId, poolHostRule: rule, logger: log,
            pooledTypes: PooledFactories.TypesOver(
                rig.Replicas, new PoolCalls(() => rig.Replicas), rig.Bindings, rig.Time,
                options: new PluginsOptions { PluginsDirectory = _root }),
            remotePlugins: remotes is null ? null : () => remotes);
}
