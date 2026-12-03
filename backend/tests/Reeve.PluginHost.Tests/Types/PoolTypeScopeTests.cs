using AwesomeAssertions;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Tests.Egress;
using Reeve.PluginHost.Types;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.PluginHost.Tests.Types;

public sealed class PoolTypeScopeTests
{
    [Fact]
    public async Task A_call_that_began_before_the_close_holds_the_close_and_a_call_after_it_is_refused()
    {
        await using var rig = await PoolRig.StartAsync();
        var scope = NewScope(rig);

        scope.TryBeginCall().Should().BeTrue();
        var closing = scope.BeginClose();

        closing.IsCompleted.Should().BeFalse();
        scope.TryBeginCall().Should().BeFalse();
        scope.EndCall();
        await Guarded.For(closing, "the close to see the call end");
    }

    [Fact]
    public async Task A_close_with_no_call_running_is_drained_at_once_and_refuses_every_later_call()
    {
        await using var rig = await PoolRig.StartAsync();
        var scope = NewScope(rig);

        var closing = scope.BeginClose();

        closing.IsCompleted.Should().BeTrue();
        scope.TryBeginCall().Should().BeFalse();
        scope.BeginClose().IsCompleted.Should().BeTrue();
    }

    private static PoolTypeScope NewScope(PoolRig rig)
    {
        var path = PoolFixtureAssemblies.PathOf("PluginForPool");
        var context = new PoolTypeContext("pool-fixture", "sha", path, PoolPluginLoadContext.Open(path, "scope-test"));
        var bindingId = Guid.NewGuid();
        var services = new PoolHostServices(new HostCallIdentity(Guid.NewGuid(), bindingId, PoolOwners.Type("pool-fixture"), ForInstance: false), rig.ScopeGrantOf("sha"), rig.Caller, rig.HostTime, rig.Logs);
        return new PoolTypeScope(bindingId, Guid.NewGuid(), context, services);
    }
}
