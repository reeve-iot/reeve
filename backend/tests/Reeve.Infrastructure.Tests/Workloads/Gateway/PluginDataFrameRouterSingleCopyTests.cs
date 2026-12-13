using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads.Gateway;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway;

public sealed class PluginDataFrameRouterSingleCopyTests
{
    private static readonly Guid Owner = Guid.NewGuid();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_router_answers_what_the_manager_says_of_the_owner(bool singleCopy)
    {
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.IsSingleCopy(Owner).Returns(singleCopy);

        new PluginDataFrameRouter(manager, () => FixedPoolHostRefusals.Never()).IsSingleCopy(Owner).Should().Be(singleCopy);
    }

    [Fact]
    public void A_router_over_an_owner_the_manager_does_not_name_answers_false()
    {
        new PluginDataFrameRouter(Substitute.For<IPluginInstanceManager>(), () => FixedPoolHostRefusals.Never()).IsSingleCopy(Guid.NewGuid()).Should().BeFalse();
    }
}
