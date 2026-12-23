using Reeve.PluginPackaging.Loading;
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

    [Fact]
    public async Task Owning_on_a_closed_scope_disposes_before_it_throws()
    {
        await using var rig = await PoolRig.StartAsync();
        var scope = NewScope(rig);
        var owned = new Owned();
        _ = scope.BeginClose();

        var act = async () => await scope.OwnAsync(owned);

        await act.Should().ThrowAsync<ObjectDisposedException>();
        owned.Disposals.Should().Be(1);
        scope.TakeOwned().Should().BeEmpty();
    }

    [Fact]
    public async Task What_a_scope_owns_is_taken_once_in_reverse_order()
    {
        await using var rig = await PoolRig.StartAsync();
        var scope = NewScope(rig);
        var first = new Owned();
        var second = new Owned();
        await Guarded.For(scope.OwnAsync(first).AsTask(), "the scope to own the object");
        await Guarded.For(scope.OwnAsync(second).AsTask(), "the scope to own the object");

        var taken = scope.TakeOwned();

        taken.Should().Equal(second, first);
        scope.TakeOwned().Should().BeEmpty();
    }

    [Fact]
    public async Task A_failing_dispose_on_a_closed_scope_is_logged_and_the_scope_refuses_with_one_exception()
    {
        await using var rig = await PoolRig.StartAsync();
        var scope = NewScope(rig);
        _ = scope.BeginClose();

        var act = async () => await scope.OwnAsync(new Owned(throws: true));

        await act.Should().ThrowAsync<ObjectDisposedException>();
        await Guarded.For(rig.Logs.WaitForAsync(entry => entry.Exception is InvalidOperationException), "the failed dispose to be logged");
    }

    private sealed class NoClaims : IPoolTypeClaims
    {
        public bool TryClaim(PoolTypeContext context) => true;

        public void Release(PoolTypeContext context)
        {
        }
    }

    private sealed class Owned(bool throws = false) : IAsyncDisposable
    {
        private int disposals;

        public int Disposals => Volatile.Read(ref disposals);

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref disposals);
            return throws ? throw new InvalidOperationException("dispose refused") : ValueTask.CompletedTask;
        }
    }

    private static PoolTypeScope NewScope(PoolRig rig)
    {
        var path = PoolFixtureAssemblies.PathOf("PluginForPool");
        var loadContext = PluginLoadContext.Open(path, "scope-test");
        var context = new PoolTypeContext("pool-fixture", "sha", null, new AssemblyCode(PoolFactoryScan.LoadAssembly(loadContext, path), loadContext), new NoClaims());
        var bindingId = Guid.NewGuid();
        var services = new PoolHostServices(new HostCallIdentity(Guid.NewGuid(), bindingId, PoolOwners.Type("pool-fixture"), ForInstance: false), PoolRig.ScopeGrantOf("sha"), rig.Caller, NoHostReplicas.Instance, rig.HostTime, rig.Logs);
        return new PoolTypeScope(bindingId, Guid.NewGuid(), context, services, PoolRig.ScopeGrantOf("sha"), rig.Logs.CreateLogger("scope-test"));
    }
}
