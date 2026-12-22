using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;

public sealed class SpecReleaseTests
{
    private const string Type = "fixture.plugin";

    [Fact]
    public async Task Releasing_everything_of_a_lost_pool_ends_the_camera_viewers_of_its_observer_and_leaves_the_instance_hosts_standing()
    {
        var instance = Guid.NewGuid();
        var bindings = new PooledBindings();
        var observers = new PoolHostObservers(() => [], "replica-a", TimeProvider.System, NullLoggerFactory.Instance);
        var replica = Substitute.For<IReplicaIdentity>();
        replica.ReplicaId.Returns("replica-a");
        var facts = new ScriptedInstanceFacts();
        facts.Publish(new InstanceRowFacts(Type, true, 1, null, "pool-a", PluginGrantTypeState.None));
        var assembly = new ScriptedInstanceAssembly();
        var hosts = new PooledInstanceHosts(facts, assembly, bindings, replica, TimeProvider.System, NullLogger<PooledInstanceHosts>.Instance);
        var specs = new PooledInstanceSpecs(
            () => throw new InvalidOperationException("A release assembles nothing."), hosts, assembly, bindings, () => observers, replica, Substitute.For<IPooledTypeJudge>(), NullLogger<PooledInstanceSpecs>.Instance);
        var lost = observers.For("pool-a").ReplicaId;
        var viewer = Viewer(lost);
        var elsewhere = Viewer(observers.For("pool-b").ReplicaId);
        bindings.Bind(viewer);
        bindings.Bind(elsewhere);
        var host = await hosts.GetAsync(instance, "pool-a", CancellationToken.None);

        await specs.ReleaseAllAsync(lost);

        viewer.Ended.IsCancellationRequested.Should().BeTrue();
        elsewhere.Ended.IsCancellationRequested.Should().BeFalse();
        host.Binding.Ended.IsCancellationRequested.Should().BeFalse();
        specs.Holds(instance, lost).Should().BeTrue();
    }

    private static PooledBinding Viewer(PoolReplicaId replicaId) =>
        new(PooledBindingKind.Viewer, Type, Guid.NewGuid(), replicaId, Substitute.For<IPluginHostServices>());
}
