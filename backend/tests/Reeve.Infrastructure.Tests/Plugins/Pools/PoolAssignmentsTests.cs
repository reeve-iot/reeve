using Reeve.Tests.Shared;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PoolAssignmentsTests
{
    [Fact]
    public void Before_the_configuration_is_read_no_type_has_a_pool()
    {
        var assignments = new PoolAssignments(new FixedPluginConfig { Value = null });

        assignments.PoolOf("acme.driver").Should().BeNull();
    }

    [Fact]
    public void A_type_with_a_row_is_in_the_pool_of_the_row()
    {
        var config = new FixedPluginConfig();
        config.Assign(("acme.driver", "edge"));

        new PoolAssignments(config).PoolOf("Acme.Driver").Should().Be("edge");
    }

    [Fact]
    public void A_type_with_no_row_has_no_pool_and_nothing_stands_in()
    {
        var config = new FixedPluginConfig();
        config.Assign(("acme.driver", "edge"));

        new PoolAssignments(config).PoolOf("acme.other").Should().BeNull();
    }

    [Fact]
    public void A_later_configuration_is_read_at_the_next_question()
    {
        var config = new FixedPluginConfig();
        config.Assign(("acme.driver", "edge"));
        var assignments = new PoolAssignments(config);
        assignments.PoolOf("acme.driver").Should().Be("edge");

        config.Assign(("acme.driver", "far"));

        assignments.PoolOf("acme.driver").Should().Be("far");
    }
}
