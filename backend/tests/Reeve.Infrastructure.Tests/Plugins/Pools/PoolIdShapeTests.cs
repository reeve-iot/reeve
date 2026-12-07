using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.PluginHost;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PoolIdShapeTests
{
    public static TheoryData<string, bool> Ids => new()
    {
        { string.Empty, false },
        { "a", true },
        { "garage", true },
        { "a-b-1", true },
        { new string('a', 63), true },
        { new string('a', 64), false },
        { "Garage", false },
        { "under_score", false },
        { "garage\n", false },
        { "default", true },
    };

    [Theory]
    [MemberData(nameof(Ids))]
    public void The_pool_host_and_the_domain_agree_on_the_shape_of_a_pool_id(string id, bool valid)
    {
        PoolHostArguments.IsPoolId(id).Should().Be(valid);
        PluginPool.HasShape(id).Should().Be(valid);
    }
}
