using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledInstancesTests
{
    [Fact]
    public void An_unbind_removes_only_the_binding_it_names()
    {
        var instances = new PooledInstances();
        var replica = PoolReplicaId.New();
        var id = Guid.NewGuid();
        var older = new PooledBinding(id, replica, Substitute.For<IPluginHostServices>());
        var newer = new PooledBinding(id, replica, Substitute.For<IPluginHostServices>());
        instances.Bind(older);
        instances.Bind(newer);

        instances.Unbind(older);

        instances.Find(id, replica).Should().BeSameAs(newer);
        instances.Unbind(newer);
        instances.Find(id, replica).Should().BeNull();
    }

    [Fact]
    public void A_binding_of_a_bound_id_replaces_the_earlier_binding()
    {
        var instances = new PooledInstances();
        var id = Guid.NewGuid();
        var first = PoolReplicaId.New();
        var second = PoolReplicaId.New();
        instances.Bind(new PooledBinding(id, first, Substitute.For<IPluginHostServices>()));

        instances.Bind(new PooledBinding(id, second, Substitute.For<IPluginHostServices>()));

        instances.Find(id, first).Should().BeNull();
        instances.Find(id, second).Should().NotBeNull();
        instances.BoundTo(first).Should().BeEmpty();
        instances.BoundTo(second).Should().Equal(id);
    }
}
