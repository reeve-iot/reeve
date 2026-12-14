using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Plugins.Pools;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PoolLaunchesTests
{
    [Fact]
    public void With_the_default_launch_the_default_pool_does_not_connect_and_every_other_pool_does()
    {
        var launches = new PoolLaunches(Options.Create(new PluginPoolsOptions { Default = { Launch = DefaultPoolLaunch.Child } }));

        launches.LaunchesDefault.Should().BeTrue();
        launches.Connects(PoolIds.Default).Should().BeFalse();
        launches.Connects("garage").Should().BeTrue();
    }

    [Fact]
    public void With_no_launch_the_default_pool_connects_as_every_other_pool()
    {
        var launches = TestPoolLaunches.None();

        launches.LaunchesDefault.Should().BeFalse();
        launches.Connects(PoolIds.Default).Should().BeTrue();
        launches.Connects("garage").Should().BeTrue();
    }
}
