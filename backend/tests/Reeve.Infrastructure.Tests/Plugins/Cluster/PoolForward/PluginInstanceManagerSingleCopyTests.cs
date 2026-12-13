using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;

public sealed class PluginInstanceManagerSingleCopyTests : PluginInstanceManagerExitTestBase
{
    private readonly RemotePluginRig rig = new();
    private readonly FakeRemotePlugins remotes = new();
    private readonly ControllableReplicas replicas = new();
    private readonly Guid instanceId = Guid.NewGuid();

    private PluginInstanceManager ManagerOf(bool clustered, DefaultPoolLaunch launch = DefaultPoolLaunch.Child, IPluginFactory? factory = null, IPoolAssignments? assignments = null)
    {
        var coordination = Substitute.For<IOwnershipCoordinationMode>();
        coordination.IsClustered.Returns(clustered);
        return NewManager(
            registryFactory: factory ?? rig.Factory, registryTypeId: RemotePluginRig.TypeId,
            poolHostRule: new PoolHostRule(coordination, TestPoolLaunches.Of(launch), replicas, assignments ?? rig.Assignments), remotePlugins: () => remotes);
    }

    private void RunsHere(PluginInstanceManager manager)
    {
        replicas.PublishIn(PoolForwardRig.PoolId);
        manager.RegisterTestPlugin(instanceId, Substitute.For<IReevePlugin>(), RemotePluginRig.TypeId);
    }

    [Fact]
    public void An_instance_loaded_at_the_host_of_a_connecting_pool_on_a_cluster_is_a_single_copy()
    {
        var manager = ManagerOf(clustered: true);
        RunsHere(manager);

        manager.IsSingleCopy(instanceId).Should().BeTrue();
    }

    [Fact]
    public void An_instance_the_host_table_hands_out_at_a_backend_that_does_not_host_the_pool_is_a_single_copy()
    {
        var manager = ManagerOf(clustered: true);
        remotes.Add(new RemotePlugin(instanceId, RemotePluginRig.TypeId, PoolForwardRig.PoolId, false, rig.Plugin));

        manager.GetPluginTypeId(instanceId).Should().Be(RemotePluginRig.TypeId);
        manager.IsSingleCopy(instanceId).Should().BeTrue();
    }

    [Fact]
    public void An_instance_on_one_backend_is_not_a_single_copy()
    {
        var manager = ManagerOf(clustered: false);
        RunsHere(manager);

        manager.IsSingleCopy(instanceId).Should().BeFalse();
    }

    [Fact]
    public void An_instance_in_the_launched_default_pool_is_not_a_single_copy_on_a_cluster()
    {
        rig.Assignments.Assign(RemotePluginRig.TypeId, PoolIds.Default);
        var manager = ManagerOf(clustered: true);
        manager.RegisterTestPlugin(instanceId, Substitute.For<IReevePlugin>(), RemotePluginRig.TypeId);

        manager.IsSingleCopy(instanceId).Should().BeFalse();
    }

    [Fact]
    public void An_in_process_instance_is_not_a_single_copy_on_a_cluster()
    {
        var factory = Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns(RemotePluginRig.TypeId);
        var manager = ManagerOf(clustered: true, factory: factory, assignments: new FixedPoolAssignments());
        RunsHere(manager);

        manager.IsSingleCopy(instanceId).Should().BeFalse();
    }

    [Fact]
    public void An_instance_the_backend_does_not_know_is_not_a_single_copy()
    {
        ManagerOf(clustered: true).IsSingleCopy(Guid.NewGuid()).Should().BeFalse();
    }
}
