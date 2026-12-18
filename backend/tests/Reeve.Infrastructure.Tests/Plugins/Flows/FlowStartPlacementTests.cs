using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Cluster;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Flows;
using Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Flows;

public sealed class FlowStartPlacementTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly RemotePluginRig rig = new();
    private readonly FixedPoolHostRule rule = FixedPoolHostRule.Never().HostedElsewhere(PoolForwardRig.PoolId).Placing(RemotePluginRig.TypeId, PoolForwardRig.PoolId);
    private readonly IClusterGenerations generations = Substitute.For<IClusterGenerations>();
    private readonly IPluginInstanceManager plugins = Substitute.For<IPluginInstanceManager>();
    private readonly IAlertLookup alerts = Substitute.For<IAlertLookup>();
    private readonly Guid instanceId = Guid.NewGuid();
    private readonly FlowStartPlacementService service;

    public FlowStartPlacementTests()
    {
        service = new FlowStartPlacementService(rule, generations, plugins, alerts);
        plugins.GetPlugin(instanceId).Returns((IReevePlugin?)null);
        Committed(instanceId, RemotePluginRig.TypeId);
    }

    [Fact]
    public async Task A_pooled_type_whose_pool_another_replica_hosts_is_placed_at_the_host_of_the_pool()
    {
        var placement = await service.ForTypeAsync(RemotePluginRig.TypeId, CancellationToken.None).WaitAsync(HangGuard);

        placement.Should().Be(new FlowStartPlacement.PoolHost(PoolForwardRig.PoolId));
    }

    [Fact]
    public async Task A_pooled_type_whose_pool_this_replica_hosts_runs_here()
    {
        rule.HostedHere(PoolForwardRig.PoolId);

        var placement = await service.ForTypeAsync(RemotePluginRig.TypeId, CancellationToken.None).WaitAsync(HangGuard);

        placement.Should().Be(new FlowStartPlacement.Here());
    }

    [Fact]
    public async Task A_type_the_registry_does_not_hold_runs_here()
    {
        var placement = await service.ForTypeAsync("not-registered", CancellationToken.None).WaitAsync(HangGuard);

        placement.Should().Be(new FlowStartPlacement.Here());
    }

    [Fact]
    public async Task An_instance_whose_committed_type_is_pooled_elsewhere_is_placed_by_its_type()
    {
        var placement = await service.ForInstanceTypeAsync(instanceId, CancellationToken.None).WaitAsync(HangGuard);

        placement.Should().Be(new FlowStartPlacement.PoolHost(PoolForwardRig.PoolId));
    }

    [Fact]
    public async Task An_instance_with_no_committed_row_runs_here_so_the_orchestrator_refuses_it_as_before()
    {
        var placement = await service.ForInstanceTypeAsync(Guid.NewGuid(), CancellationToken.None).WaitAsync(HangGuard);

        placement.Should().Be(new FlowStartPlacement.Here());
    }

    [Fact]
    public async Task A_running_instance_of_a_pool_hosted_elsewhere_is_placed_at_the_host_of_the_pool()
    {
        var placement = await service.ForRunningInstanceAsync(instanceId, CancellationToken.None).WaitAsync(HangGuard);

        placement.Should().Be(new FlowStartPlacement.PoolHost(PoolForwardRig.PoolId));
    }

    [Fact]
    public async Task A_running_instance_whose_committed_type_is_unknown_runs_here()
    {
        var placement = await service.ForRunningInstanceAsync(Guid.NewGuid(), CancellationToken.None).WaitAsync(HangGuard);

        placement.Should().Be(new FlowStartPlacement.Here());
    }

    [Fact]
    public async Task An_instance_that_runs_in_this_process_runs_here_whatever_the_rule_says()
    {
        plugins.GetPlugin(instanceId).Returns(Substitute.For<IReevePlugin>());

        (await service.ForRunningInstanceAsync(instanceId, CancellationToken.None).WaitAsync(HangGuard))
            .Should().Be(new FlowStartPlacement.Here());
    }

    [Fact]
    public async Task An_instance_this_process_holds_only_as_a_remote_object_is_still_placed_by_its_type()
    {
        plugins.GetPlugin(instanceId).Returns(rig.Plugin);

        (await service.ForRunningInstanceAsync(instanceId, CancellationToken.None).WaitAsync(HangGuard))
            .Should().Be(new FlowStartPlacement.PoolHost(PoolForwardRig.PoolId));
    }

    [Fact]
    public async Task An_instance_of_a_pool_this_replica_hosts_runs_here()
    {
        rule.HostedHere(PoolForwardRig.PoolId);

        (await service.ForRunningInstanceAsync(instanceId, CancellationToken.None).WaitAsync(HangGuard))
            .Should().Be(new FlowStartPlacement.Here());
    }

    [Fact]
    public async Task A_repair_is_placed_by_the_type_of_the_instance_of_its_alert()
    {
        var alertId = Guid.NewGuid();
        alerts.FindAsync(alertId, Arg.Any<CancellationToken>()).Returns(AlertOf(alertId, instanceId));

        var placement = await service.ForRepairAsync(alertId, CancellationToken.None).WaitAsync(HangGuard);

        placement.Should().Be(new FlowStartPlacement.PoolHost(PoolForwardRig.PoolId));
    }

    [Fact]
    public async Task A_repair_of_an_alert_with_no_instance_or_no_alert_runs_here()
    {
        var withoutInstance = Guid.NewGuid();
        alerts.FindAsync(withoutInstance, Arg.Any<CancellationToken>()).Returns(AlertOf(withoutInstance, null));

        (await service.ForRepairAsync(withoutInstance, CancellationToken.None).WaitAsync(HangGuard)).Should().Be(new FlowStartPlacement.Here());
        (await service.ForRepairAsync(Guid.NewGuid(), CancellationToken.None).WaitAsync(HangGuard)).Should().Be(new FlowStartPlacement.Here());
    }

    [Fact]
    public async Task An_action_or_options_flow_of_a_supervised_instance_is_refused_wherever_its_pool_is_hosted()
    {
        plugins.IsSupervised(instanceId).Returns(true);
        plugins.GetPlugin(instanceId).Returns(Substitute.For<IReevePlugin>());
        var refused = new FlowStartPlacement.SupervisedInstance(instanceId);

        (await service.ForRunningInstanceAsync(instanceId, CancellationToken.None).WaitAsync(HangGuard)).Should().Be(refused);
        (await service.ForInstanceTypeAsync(instanceId, CancellationToken.None).WaitAsync(HangGuard)).Should().Be(refused);
        rule.HostedHere(PoolForwardRig.PoolId);
        (await service.ForRunningInstanceAsync(instanceId, CancellationToken.None).WaitAsync(HangGuard)).Should().Be(refused);
    }

    [Fact]
    public async Task A_repair_of_an_alert_of_a_supervised_instance_is_refused()
    {
        var alertId = Guid.NewGuid();
        alerts.FindAsync(alertId, Arg.Any<CancellationToken>()).Returns(AlertOf(alertId, instanceId));
        plugins.IsSupervised(instanceId).Returns(true);

        (await service.ForRepairAsync(alertId, CancellationToken.None).WaitAsync(HangGuard))
            .Should().Be(new FlowStartPlacement.SupervisedInstance(instanceId));
    }

    [Fact]
    public async Task A_configuration_flow_for_a_type_whose_instances_are_supervised_is_still_placed_by_its_type()
    {
        plugins.IsSupervised(instanceId).Returns(true);

        (await service.ForTypeAsync(RemotePluginRig.TypeId, CancellationToken.None).WaitAsync(HangGuard))
            .Should().Be(new FlowStartPlacement.PoolHost(PoolForwardRig.PoolId));
    }

    private void Committed(Guid id, string typeId)
    {
        var generation = Substitute.For<IGeneration>();
        generation.Get<PluginInstanceState>(PluginInstanceConvergence.AggregateType).Returns(PluginInstanceState.Build([(id, typeId, true, 1)], previous: null));
        generations.Current.Returns(generation);
    }

    private static AlertRecord AlertOf(Guid id, Guid? pluginInstanceId) =>
        new(id, "fingerprint", "plugin.repair", new Dictionary<string, string>(), pluginInstanceId, IssueSeverity.Warning,
            AlertLifecycle.Condition, new AlertPayload("m", null, "repair", null, null), true, AlertState.Open, 1, 1,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null, 0, DateTimeOffset.UnixEpoch, null, null, null, null);
}
