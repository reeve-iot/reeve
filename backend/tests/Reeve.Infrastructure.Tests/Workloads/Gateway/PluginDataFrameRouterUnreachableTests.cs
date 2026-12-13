using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway;

public sealed class PluginDataFrameRouterUnreachableTests
{
    private const string NoHost = "The plugin instance runs in the pool 'garage', which no replica hosts now. This replica cannot reach it.";

    private static readonly Guid Owner = Guid.NewGuid();

    private readonly IPluginInstanceManager manager = Substitute.For<IPluginInstanceManager>();

    private PluginDataFrameRouter Router(FixedPoolHostRefusals refusals) => new(manager, () => refusals);

    public PluginDataFrameRouterUnreachableTests()
    {
        manager.GetLoadedPlugin(Owner).Returns((IReevePlugin?)null);
        manager.GetLoadedOrRemotePlugin(Owner).Returns((IReevePlugin?)null);
    }

    [Fact]
    public async Task An_owner_with_no_copy_whose_pool_has_no_known_host_is_unreachable_with_the_refusal_text()
    {
        var router = Router(FixedPoolHostRefusals.Never().RefusingInstance(Owner, NoHost));

        (await router.UnreachableAsync(Owner, CancellationToken.None)).Should().Be(NoHost);
    }

    [Fact]
    public async Task An_owner_with_no_copy_whose_pool_names_another_host_is_not_called_unreachable()
    {
        var router = Router(FixedPoolHostRefusals.Never().RefusingInstanceHostedBy(Owner, "hosted by replica 'b'"));

        (await router.UnreachableAsync(Owner, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task An_owner_that_no_pool_of_this_backend_must_reach_is_not_unreachable()
    {
        (await Router(FixedPoolHostRefusals.Never()).UnreachableAsync(Owner, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task An_owner_with_a_local_copy_is_not_unreachable_and_the_refusals_are_not_asked()
    {
        manager.GetLoadedPlugin(Owner).Returns(Substitute.For<IReevePlugin>());
        var refusals = Substitute.For<IPoolHostRefusals>();

        (await new PluginDataFrameRouter(manager, () => refusals).UnreachableAsync(Owner, CancellationToken.None)).Should().BeNull();

        refusals.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task An_owner_with_a_remote_object_is_not_unreachable_and_the_refusals_are_not_asked()
    {
        manager.GetLoadedOrRemotePlugin(Owner).Returns(Substitute.For<IReevePlugin>());
        var refusals = Substitute.For<IPoolHostRefusals>();

        (await new PluginDataFrameRouter(manager, () => refusals).UnreachableAsync(Owner, CancellationToken.None)).Should().BeNull();

        refusals.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task The_no_op_router_never_calls_an_owner_unreachable()
    {
        (await new NoPluginDataFrameRouter().UnreachableAsync(Owner, CancellationToken.None)).Should().BeNull();
    }
}
