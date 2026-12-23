using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledFacadesTests
{
    [Fact]
    public void Every_instance_binding_is_offered_connection_ownership_which_the_pool_answers_itself()
    {
        PooledFacades.NamesHeldBy(DenyAllHostServices.Instance, PooledBindingKind.Instance)
            .Should().Equal(HostFacades.ConnectionOwnership);
    }

    [Fact]
    public void A_type_binding_is_not_offered_connection_ownership()
    {
        PooledFacades.NamesHeldBy(DenyAllHostServices.Instance, PooledBindingKind.Type).Should().BeEmpty();
    }
}
