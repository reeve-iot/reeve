using System.Collections.Frozen;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;

public sealed class PoolObservationApplierTests
{
    private const string Pool = "pool-a";
    private const string Type = "fixture.plugin";

    private readonly Guid instance = Guid.NewGuid();
    private readonly PluginRuntimeRecords records = TestPluginRuntimeRecords.Create();
    private readonly List<Guid> stopCompleted = [];
    private readonly Dictionary<Guid, PluginInstanceRowState> rows = [];
    private readonly PluginInstanceManager manager;
    private readonly PoolObservationApplier applier;

    public PoolObservationApplierTests()
    {
        manager = SupervisionManagers.Build(records);
        records.InstanceStopCompleted += stopCompleted.Add;
        rows[instance] = new PluginInstanceRowState(Type, true, 1);
        var generations = Substitute.For<IClusterGenerations>();
        generations.Current.Returns(_ =>
        {
            var generation = Substitute.For<IGeneration>();
            generation.Get<PluginInstanceState>(PluginInstanceConvergence.AggregateType).Returns(new PluginInstanceState(rows.ToFrozenDictionary()));
            return generation;
        });
        applier = new PoolObservationApplier(() => manager, generations, NullLogger<PoolObservationApplier>.Instance);
    }

    [Fact]
    public void A_running_instance_is_recorded_as_running_and_clears_a_standing_fault()
    {
        applier.Apply(Pool, Observed(Failed("broke")));
        applier.Apply(Pool, Observed(Running(1)));

        records.Get(instance)!.Status.Should().Be(InstanceStatus.Running);
        manager.FaultedPlugins.Should().NotContainKey(instance);
    }

    [Fact]
    public void A_failed_instance_stands_faulted_with_the_fault_text()
    {
        applier.Apply(Pool, Observed(Failed("broke")));

        manager.FaultedPlugins[instance].ErrorMessage.Should().Be("broke");
        records.Get(instance)!.Status.Should().Be(InstanceStatus.Faulted);
    }

    [Fact]
    public void An_instance_observed_stopped_completes_its_stop_so_that_its_devices_can_be_marked_offline_once()
    {
        applier.Apply(Pool, Observed(Running(1)));

        applier.Apply(Pool, Observed(new ObservedInstance(instance, 0, new InstanceState.Stopped(), [])));
        applier.Apply(Pool, Observed(new ObservedInstance(instance, 0, new InstanceState.Stopped(), [])));

        records.Get(instance)!.Status.Should().Be(InstanceStatus.Stopped);
        stopCompleted.Should().Equal(instance);
    }

    [Fact]
    public void An_instance_that_leaves_the_observation_of_its_pool_counts_as_stopped_and_loses_its_fault()
    {
        applier.Apply(Pool, Observed(Failed("broke")));

        applier.Apply(Pool, Observed());

        records.Get(instance)!.Status.Should().Be(InstanceStatus.Stopped);
        manager.FaultedPlugins.Should().NotContainKey(instance);
        stopCompleted.Should().Equal(instance);
        applier.Apply(Pool, Observed());
        stopCompleted.Should().HaveCount(1, "the record of the instance was dropped");
    }

    [Fact]
    public void The_observation_of_another_pool_does_not_end_the_instances_of_this_one()
    {
        applier.Apply(Pool, Observed(Running(1)));

        applier.Apply("pool-b", Observed());

        records.Get(instance)!.Status.Should().Be(InstanceStatus.Running);
        stopCompleted.Should().BeEmpty();
    }

    [Fact]
    public void An_instance_the_replica_refuses_stands_faulted_with_the_cause_and_stands_no_more_when_it_is_listed_no_more()
    {
        applier.Refuse(Pool, [new RefusedInstance(instance, Type, "The manifest is missing.")]);

        manager.FaultedPlugins[instance].ErrorMessage.Should().Be("The manifest is missing.");
        records.Get(instance)!.Status.Should().Be(InstanceStatus.Faulted);

        applier.Refuse(Pool, []);

        manager.FaultedPlugins.Should().NotContainKey(instance);
    }

    [Fact]
    public void A_type_refused_here_while_a_peers_set_keeps_the_instance_running_causes_no_fault_no_occurrence_and_no_outage_on_repeated_passes()
    {
        applier.Apply(Pool, Observed(Running(1)));
        var occurrences = records.Occurrences.ForType(Type).Count;

        for (var pass = 0; pass < 3; pass++)
        {
            applier.Apply(Pool, Observed(Running(1)));
            applier.Refuse(Pool, [new RefusedInstance(instance, Type, "The manifest is missing.")]);
        }

        manager.FaultedPlugins.Should().NotContainKey(instance);
        records.Get(instance)!.Status.Should().Be(InstanceStatus.Running);
        records.Occurrences.ForType(Type).Count.Should().Be(occurrences);
        stopCompleted.Should().BeEmpty();
    }

    [Fact]
    public void A_type_refused_here_while_the_pool_lists_the_instance_starting_causes_no_fault()
    {
        applier.Apply(Pool, Observed(new ObservedInstance(instance, 0, new InstanceState.Starting(), [])));

        applier.Refuse(Pool, [new RefusedInstance(instance, Type, "The manifest is missing.")]);

        manager.FaultedPlugins.Should().NotContainKey(instance);
    }

    [Fact]
    public void An_instance_whose_row_is_gone_loses_its_record_when_it_leaves_the_observation()
    {
        applier.Apply(Pool, Observed(Running(1)));
        rows.Clear();

        applier.Apply(Pool, Observed());

        records.Get(instance).Should().BeNull();
    }

    [Fact]
    public void A_refusal_that_heals_leaves_the_instance_stopped_and_not_faulted_without_a_text()
    {
        applier.Refuse(Pool, [new RefusedInstance(instance, Type, "The manifest is missing.")]);

        applier.Refuse(Pool, []);

        records.Get(instance)!.Status.Should().Be(InstanceStatus.Stopped);
        manager.FaultedPlugins.Should().NotContainKey(instance);
    }

    private ObservedInstance Failed(string message) =>
        new(instance, 0, new InstanceState.Failed(new Fault("x", message, new Dictionary<string, string>())), []);

    private ObservedInstance Running(long incarnation) =>
        new(instance, incarnation, new InstanceState.Running(
            [],
            new InstanceBuild(Type, "sha", "digest", 1),
            JsonSerializer.SerializeToUtf8Bytes(new InstanceFacts(null, null, null, null, null, "1.0.0"), PoolPluginJson.Default.InstanceFacts),
            new InstanceHealth(InstanceHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch),
            incarnation), []);

    private static PoolObserved Observed(params ObservedInstance[] instances) => new(1, "build", instances);
}
