using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Runtime;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;

public sealed class ObservationSingleCopyTests : PluginInstanceManagerExitTestBase
{
    private static readonly Guid WorkloadInstanceId = Guid.NewGuid();
    private static readonly Guid Owner = Guid.NewGuid();

    private readonly RemotePluginRig rig = new();
    private readonly ControllableReplicas replicas = new();

    private async Task<ObservationOptIn> OptInAsync(bool clustered, IPluginFactory? factory = null, bool launchedDefaultPool = false)
    {
        if (launchedDefaultPool) rig.Assignments.Assign(RemotePluginRig.TypeId, PoolIds.Default);
        var coordination = Substitute.For<IOwnershipCoordinationMode>();
        coordination.IsClustered.Returns(clustered);
        var manager = NewManager(
            registryFactory: factory ?? rig.Factory, registryTypeId: RemotePluginRig.TypeId,
            poolHostRule: new PoolHostRule(coordination, TestPoolLaunches.Child(), replicas, factory is null ? rig.Assignments : new FixedPoolAssignments()));
        replicas.PublishIn(launchedDefaultPool ? PoolIds.Default : PoolForwardRig.PoolId);
        var consumer = Substitute.For<IAdapterObservationConsumer>();
        consumer.ObservedDataKinds.Returns(new HashSet<string> { "reading" });
        consumer.ObservedTelemetry.Returns(ObservedTelemetry.None);
        manager.RegisterTestPlugin(Owner, ObservationTestPlugin.Of(consumer), RemotePluginRig.TypeId);
        var targets = Substitute.For<IWorkloadDeviceIngestionResolver>();
        targets.ResolveTargetAsync(WorkloadInstanceId, Arg.Any<CancellationToken>()).Returns(new ValueTask<WorkloadIngestionTarget?>(
            new WorkloadIngestionTarget(Substitute.For<IDeviceEventSink>(), Owner, "acme/adapter", "wl-1")));
        var resolver = new ObservationOptInResolver(
            ObservationReplicationTestMode.Create(true), targets, new PluginDataFrameRouter(manager, () => FixedPoolHostRefusals.Never()), NullLogger<ObservationOptInResolver>.Instance);

        return await resolver.ResolveAsync(WorkloadInstanceId, CancellationToken.None);
    }

    [Fact]
    public async Task The_owner_of_a_pooled_plugin_on_a_cluster_opts_into_nothing_at_the_host_that_holds_its_loaded_copy()
    {
        (await OptInAsync(clustered: true)).IsOff.Should().BeTrue();
    }

    [Fact]
    public async Task An_owner_on_one_backend_keeps_its_opt_in_although_replication_is_enabled_by_configuration()
    {
        (await OptInAsync(clustered: false)).IsOff.Should().BeFalse();
    }

    [Fact]
    public async Task An_owner_in_the_launched_default_pool_keeps_its_opt_in_on_a_cluster()
    {
        (await OptInAsync(clustered: true, launchedDefaultPool: true)).IsOff.Should().BeFalse();
    }

    [Fact]
    public async Task An_in_process_owner_keeps_its_opt_in_on_a_cluster()
    {
        var factory = Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns(RemotePluginRig.TypeId);

        (await OptInAsync(clustered: true, factory)).IsOff.Should().BeFalse();
    }
}
