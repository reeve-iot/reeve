using System.Collections.Frozen;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.ReplicaStatus;
using Reeve.Cluster;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Flows;
using Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Flows;

public sealed class FlowStartPlacementTests
{
    private const string OtherReplica = "reeve-1";

    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly RemotePluginRig rig = new();
    private readonly FixedPoolHostRule rule = FixedPoolHostRule.Never().HostedElsewhere(PoolForwardRig.PoolId);
    private readonly IPoolHostTable table = Substitute.For<IPoolHostTable>();
    private readonly IClusterGenerations generations = Substitute.For<IClusterGenerations>();
    private readonly IReplicaRosterReader roster = Substitute.For<IReplicaRosterReader>();
    private readonly IPluginInstanceManager plugins = Substitute.For<IPluginInstanceManager>();
    private readonly IAlertLookup alerts = Substitute.For<IAlertLookup>();
    private readonly ReplicaProcessIdentity local;
    private readonly Guid hostProcess = Guid.NewGuid();
    private readonly Guid instanceId = Guid.NewGuid();
    private readonly RemotePoolInstances remote;
    private readonly FlowStartPlacementService service;

    public FlowStartPlacementTests()
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns(RemoteRoster.Self);
        local = new ReplicaProcessIdentity(identity);
        var coordination = Substitute.For<IOwnershipCoordinationMode>();
        coordination.IsClustered.Returns(true);
        remote = new RemotePoolInstances(
            roster, Options.Create(new ClusterOptions { StatusReportInterval = RemotePluginRig.Interval }), coordination, rig.Time,
            () => [], NullLogger<RemotePoolInstances>.Instance);
        service = new FlowStartPlacementService(() => rig.Registry, rule, () => table, generations, local, remote, plugins, alerts);
        plugins.GetPlugin(instanceId).Returns((IReevePlugin?)null);
        Committed(instanceId, RemotePluginRig.TypeId);
    }

    [Fact]
    public async Task A_pooled_type_whose_pool_another_replica_hosts_is_placed_at_that_process()
    {
        table.ReadAsync(Arg.Any<CancellationToken>()).Returns(PoolHosts.Of([HostOf(hostProcess)]));

        var placement = await service.ForTypeAsync(RemotePluginRig.TypeId, CancellationToken.None).WaitAsync(HangGuard);

        placement.Should().Be(new FlowStartPlacement.Host(new ReplicaProcess(OtherReplica, hostProcess)));
    }

    [Fact]
    public async Task A_pooled_type_whose_pool_this_replica_hosts_runs_here_and_the_table_is_not_read()
    {
        rule.HostedHere(PoolForwardRig.PoolId);

        var placement = await service.ForTypeAsync(RemotePluginRig.TypeId, CancellationToken.None).WaitAsync(HangGuard);

        placement.Should().Be(new FlowStartPlacement.Here());
        await table.DidNotReceiveWithAnyArgs().ReadAsync(default);
    }

    [Fact]
    public async Task A_type_the_registry_does_not_hold_runs_here()
    {
        var placement = await service.ForTypeAsync("not-registered", CancellationToken.None).WaitAsync(HangGuard);

        placement.Should().Be(new FlowStartPlacement.Here());
        await table.DidNotReceiveWithAnyArgs().ReadAsync(default);
    }

    [Fact]
    public async Task A_host_table_that_is_not_known_places_nowhere()
    {
        table.ReadAsync(Arg.Any<CancellationToken>()).Returns(PoolHosts.NotKnown);

        (await service.ForTypeAsync(RemotePluginRig.TypeId, CancellationToken.None).WaitAsync(HangGuard))
            .Should().Be(new FlowStartPlacement.NoHost());
    }

    [Fact]
    public async Task A_pool_no_replica_hosts_places_nowhere()
    {
        table.ReadAsync(Arg.Any<CancellationToken>()).Returns(PoolHosts.Of([]));

        (await service.ForTypeAsync(RemotePluginRig.TypeId, CancellationToken.None).WaitAsync(HangGuard))
            .Should().Be(new FlowStartPlacement.NoHost());
    }

    [Fact]
    public async Task A_host_without_a_process_places_nowhere()
    {
        table.ReadAsync(Arg.Any<CancellationToken>()).Returns(PoolHosts.Of([HostOf(null)]));

        (await service.ForTypeAsync(RemotePluginRig.TypeId, CancellationToken.None).WaitAsync(HangGuard))
            .Should().Be(new FlowStartPlacement.NoHost());
    }

    [Fact]
    public async Task A_host_that_names_this_process_while_this_replica_does_not_hold_the_pool_places_nowhere()
    {
        table.ReadAsync(Arg.Any<CancellationToken>()).Returns(PoolHosts.Of([HostOf(local.Local.ProcessId)]));

        (await service.ForTypeAsync(RemotePluginRig.TypeId, CancellationToken.None).WaitAsync(HangGuard))
            .Should().Be(new FlowStartPlacement.NoHost());
    }

    [Fact]
    public async Task A_host_that_names_this_replica_under_another_process_places_nowhere()
    {
        table.ReadAsync(Arg.Any<CancellationToken>()).Returns(PoolHosts.Of([HostOf(hostProcess) with { HostReplicaId = RemoteRoster.Self }]));

        (await service.ForTypeAsync(RemotePluginRig.TypeId, CancellationToken.None).WaitAsync(HangGuard))
            .Should().Be(new FlowStartPlacement.NoHost());
    }

    [Fact]
    public async Task An_instance_whose_committed_type_is_pooled_elsewhere_is_placed_by_its_type()
    {
        table.ReadAsync(Arg.Any<CancellationToken>()).Returns(PoolHosts.Of([HostOf(hostProcess)]));

        var placement = await service.ForInstanceTypeAsync(instanceId, CancellationToken.None).WaitAsync(HangGuard);

        placement.Should().Be(new FlowStartPlacement.Host(new ReplicaProcess(OtherReplica, hostProcess)));
    }

    [Fact]
    public async Task An_instance_with_no_committed_row_runs_here_so_the_orchestrator_refuses_it_as_before()
    {
        var placement = await service.ForInstanceTypeAsync(Guid.NewGuid(), CancellationToken.None).WaitAsync(HangGuard);

        placement.Should().Be(new FlowStartPlacement.Here());
        await table.DidNotReceiveWithAnyArgs().ReadAsync(default);
    }

    [Fact]
    public async Task A_running_instance_of_a_pool_hosted_elsewhere_is_placed_at_the_process_of_its_remote_entry()
    {
        await RemoteEntryAsync();

        var placement = await service.ForRunningInstanceAsync(instanceId, CancellationToken.None).WaitAsync(HangGuard);

        placement.Should().Be(new FlowStartPlacement.Host(new ReplicaProcess(OtherReplica, hostProcess)));
    }

    [Fact]
    public async Task A_running_instance_whose_entry_names_this_replica_under_another_process_places_nowhere()
    {
        await RemoteEntryAsync(RemoteRoster.Self);

        (await service.ForRunningInstanceAsync(instanceId, CancellationToken.None).WaitAsync(HangGuard))
            .Should().Be(new FlowStartPlacement.NoHost());
    }

    [Fact]
    public async Task A_running_instance_of_a_pool_hosted_elsewhere_with_no_remote_entry_places_nowhere()
    {
        var placement = await service.ForRunningInstanceAsync(instanceId, CancellationToken.None).WaitAsync(HangGuard);

        placement.Should().Be(new FlowStartPlacement.NoHost());
    }

    [Fact]
    public async Task An_instance_that_runs_in_this_process_runs_here_whatever_the_rule_says()
    {
        plugins.GetPlugin(instanceId).Returns(Substitute.For<IReevePlugin>());
        await RemoteEntryAsync();

        (await service.ForRunningInstanceAsync(instanceId, CancellationToken.None).WaitAsync(HangGuard))
            .Should().Be(new FlowStartPlacement.Here());
    }

    [Fact]
    public async Task An_instance_this_process_holds_only_as_a_remote_object_is_still_placed_by_its_entry()
    {
        await RemoteEntryAsync();
        plugins.GetPlugin(instanceId).Returns(rig.Plugin);

        (await service.ForRunningInstanceAsync(instanceId, CancellationToken.None).WaitAsync(HangGuard))
            .Should().Be(new FlowStartPlacement.Host(new ReplicaProcess(OtherReplica, hostProcess)));
    }

    [Fact]
    public async Task An_instance_of_a_pool_this_replica_hosts_runs_here()
    {
        rule.HostedHere(PoolForwardRig.PoolId);
        await RemoteEntryAsync();

        (await service.ForRunningInstanceAsync(instanceId, CancellationToken.None).WaitAsync(HangGuard))
            .Should().Be(new FlowStartPlacement.Here());
    }

    [Fact]
    public async Task A_repair_is_placed_by_the_type_of_the_instance_of_its_alert()
    {
        table.ReadAsync(Arg.Any<CancellationToken>()).Returns(PoolHosts.Of([HostOf(hostProcess)]));
        var alertId = Guid.NewGuid();
        alerts.FindAsync(alertId, Arg.Any<CancellationToken>()).Returns(AlertOf(alertId, instanceId));

        var placement = await service.ForRepairAsync(alertId, CancellationToken.None).WaitAsync(HangGuard);

        placement.Should().Be(new FlowStartPlacement.Host(new ReplicaProcess(OtherReplica, hostProcess)));
    }

    [Fact]
    public async Task A_repair_of_an_alert_with_no_instance_or_no_alert_runs_here()
    {
        var withoutInstance = Guid.NewGuid();
        alerts.FindAsync(withoutInstance, Arg.Any<CancellationToken>()).Returns(AlertOf(withoutInstance, null));

        (await service.ForRepairAsync(withoutInstance, CancellationToken.None).WaitAsync(HangGuard)).Should().Be(new FlowStartPlacement.Here());
        (await service.ForRepairAsync(Guid.NewGuid(), CancellationToken.None).WaitAsync(HangGuard)).Should().Be(new FlowStartPlacement.Here());
        await table.DidNotReceiveWithAnyArgs().ReadAsync(default);
    }

    private async Task RemoteEntryAsync(string hostReplica = OtherReplica)
    {
        roster.ReadAsync(default).ReturnsForAnyArgs(Task.FromResult(RemoteRoster.Of(RemoteRoster.Report(
            hostReplica, hostProcess, RemoteRoster.Pool(PoolForwardRig.PoolId, Guid.NewGuid(), null, RemoteRoster.Instance(instanceId, 3, RemotePluginRig.TypeId))))));
        await remote.RefreshAsync(CancellationToken.None);
    }

    private void Committed(Guid id, string typeId)
    {
        var generation = Substitute.For<IGeneration>();
        generation.Get<PluginInstanceState>(PluginInstanceConvergence.AggregateType).Returns(PluginInstanceState.Build([(id, typeId, true, 1)], previous: null));
        generations.Current.Returns(generation);
    }

    private static PoolHost HostOf(Guid? processId) =>
        new(PoolForwardRig.PoolId, OtherReplica, processId, Guid.NewGuid(), DateTimeOffset.UnixEpoch, "build-1", []);

    private static AlertRecord AlertOf(Guid id, Guid? pluginInstanceId) =>
        new(id, "fingerprint", "plugin.repair", new Dictionary<string, string>(), pluginInstanceId, IssueSeverity.Warning,
            AlertLifecycle.Condition, new AlertPayload("m", null, "repair", null, null), true, AlertState.Open, 1, 1,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null, 0, DateTimeOffset.UnixEpoch, null, null, null, null);
}
