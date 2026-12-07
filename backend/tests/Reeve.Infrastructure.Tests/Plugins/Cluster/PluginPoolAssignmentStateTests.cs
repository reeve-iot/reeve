using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins.Cluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster;

public sealed class PluginPoolAssignmentStateTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    private static PluginPoolAssignment Row(string typeId, string poolId) => new(typeId, poolId, Now);

    [Fact]
    public void A_row_answers_its_pool()
    {
        var state = PluginPoolAssignmentState.Build([Row("acme.driver", "edge")], null);

        state.TryPoolOf("acme.driver").Should().Be("edge");
    }

    [Fact]
    public void A_type_id_in_another_case_or_with_spaces_answers_the_same_pool()
    {
        var state = PluginPoolAssignmentState.Build([Row("acme.driver", "edge")], null);

        state.TryPoolOf("ACME.Driver").Should().Be("edge");
        state.TryPoolOf("  acme.driver ").Should().Be("edge");
    }

    [Fact]
    public void A_type_with_no_row_answers_null()
    {
        var state = PluginPoolAssignmentState.Build([Row("acme.driver", "edge")], null);

        state.TryPoolOf("acme.other").Should().BeNull();
        PluginPoolAssignmentState.Build([], null).TryPoolOf("acme.driver").Should().BeNull();
    }

    [Fact]
    public void An_unchanged_table_keeps_the_object_of_the_previous_state()
    {
        var first = PluginPoolAssignmentState.Build([Row("acme.driver", "edge"), Row("acme.other", "far")], null);

        var second = PluginPoolAssignmentState.Build([Row("acme.other", "far"), Row("acme.driver", "edge")], first);

        ReferenceEquals(second, first).Should().BeTrue();
    }

    [Fact]
    public void A_moved_assignment_makes_a_new_state_that_answers_the_new_pool()
    {
        var first = PluginPoolAssignmentState.Build([Row("acme.driver", "edge")], null);

        var second = PluginPoolAssignmentState.Build([Row("acme.driver", "far")], first);

        ReferenceEquals(second, first).Should().BeFalse();
        second.TryPoolOf("acme.driver").Should().Be("far");
    }

    [Fact]
    public void An_added_or_removed_assignment_makes_a_new_state()
    {
        var first = PluginPoolAssignmentState.Build([Row("acme.driver", "edge")], null);

        var added = PluginPoolAssignmentState.Build([Row("acme.driver", "edge"), Row("acme.other", "edge")], first);
        var removed = PluginPoolAssignmentState.Build([], first);

        ReferenceEquals(added, first).Should().BeFalse();
        added.TryPoolOf("acme.other").Should().Be("edge");
        ReferenceEquals(removed, first).Should().BeFalse();
        removed.TryPoolOf("acme.driver").Should().BeNull();
    }
}
