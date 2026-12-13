using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PoolRequestRefusalsTests
{
    [Fact]
    public void A_pool_assigned_while_it_is_deleted_names_the_types_it_was_assigned()
    {
        var refused = PoolRequestRefusals.PoolAssignedWhileDeleting("edge", ["type-a", "type-b"]);

        refused.Code.Should().Be(PoolRequestRefusals.PoolHasTypesCode);
        refused.Message.Should().Be(
            "The pool 'edge' was assigned the plugin types type-a, type-b while it was being deleted. Delete it again, or move the types to another pool in Settings > Plugins > Pools first.");
    }

    [Fact]
    public void A_pool_assigned_while_it_is_deleted_counts_the_types_beyond_the_named_ones()
    {
        var types = Enumerable.Range(0, PoolRequestRefusals.NamedTypesMax + 3).Select(index => $"type-{index:D2}").ToList();

        var refused = PoolRequestRefusals.PoolAssignedWhileDeleting("edge", types);

        refused.Message.Should().Contain("type-09 and 3 more");
    }

    [Fact]
    public void A_pool_assigned_while_it_is_deleted_whose_assignment_is_gone_again_names_no_empty_list()
    {
        var refused = PoolRequestRefusals.PoolAssignedWhileDeleting("edge", []);

        refused.Code.Should().Be(PoolRequestRefusals.PoolHasTypesCode);
        refused.Message.Should().Be(
            "The pool 'edge' was assigned a plugin type while it was being deleted. Delete it again, or move the types to another pool in Settings > Plugins > Pools first.");
    }
}
