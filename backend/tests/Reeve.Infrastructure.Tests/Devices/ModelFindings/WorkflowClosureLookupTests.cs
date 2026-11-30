using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Devices.ModelFindings;
using ReeveWorkflow.Core.Execution;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.ModelFindings;

public sealed class WorkflowClosureLookupTests
{
    private static Guid Id(int n) => new(n, 0, 0, [0, 0, 0, 0, 0, 0, 0, 1]);

    private static string Calls(params int[] callees) => JsonSerializer.Serialize(new
    {
        nodes = callees.Select((callee, index) => new
        {
            id = $"call{index}",
            blockTypeId = "SubWorkflow",
            configuration = new { WorkflowId = Id(callee).ToString() },
        }).ToArray(),
        edges = Array.Empty<object>(),
    });

    private static WorkflowClosureLookup Over(params (int Workflow, int[] Callees)[] published) =>
        WorkflowClosureLookup.FromPublished(published.Select(item => (Id(item.Workflow), (string?)Calls(item.Callees))));

    [Fact]
    public void A_grandchild_is_in_its_grandparents_closure_and_a_sibling_branch_is_not()
    {
        var lookup = Over((0, [1]), (1, [2]), (5, [6]));

        lookup.Of(Id(0)).Should().Equal(Id(0), Id(1), Id(2));
        lookup.Of(Id(5)).Should().NotContain(Id(2));
    }

    [Fact]
    public void A_workflow_that_is_deleted_or_unpublished_ends_the_walk_without_failing()
    {
        var lookup = Over((0, [1]), (2, [3]));

        lookup.Of(Id(0)).Should().Equal(Id(0), Id(1));
        lookup.Of(Id(9)).Should().Equal(Id(9));
    }

    [Fact]
    public void A_definition_the_engine_cannot_bind_has_no_targets()
    {
        var lookup = WorkflowClosureLookup.FromPublished([(Id(0), "not json"), (Id(1), null), (Id(2), Calls(3))]);

        lookup.Of(Id(0)).Should().Equal(Id(0));
        lookup.Of(Id(1)).Should().Equal(Id(1));
        lookup.Of(Id(2)).Should().Equal(Id(2), Id(3));
    }

    [Fact]
    public void A_cycle_lists_each_workflow_once()
    {
        var lookup = Over((0, [1]), (1, [2]), (2, [0, 1]));

        lookup.Of(Id(0)).Should().Equal(Id(0), Id(1), Id(2));
        lookup.RootsReaching([Id(2)]).Should().BeEquivalentTo([Id(0), Id(1), Id(2)]);
    }

    [Fact]
    public void The_closure_stops_at_the_engines_call_depth()
    {
        var depth = WorkflowRunAdmission.MaxWorkflowCallDepth;
        var lookup = WorkflowClosureLookup.FromPublished(
            Enumerable.Range(0, depth + 3).Select(i => (Id(i), (string?)Calls(i + 1))));

        lookup.Of(Id(0)).Should().Equal(Enumerable.Range(0, depth + 1).Select(Id));
    }

    [Fact]
    public void The_roots_reaching_a_workflow_are_those_whose_closure_holds_it_within_the_depth()
    {
        var depth = WorkflowRunAdmission.MaxWorkflowCallDepth;
        var lookup = WorkflowClosureLookup.FromPublished(
            Enumerable.Range(0, depth + 3).Select(i => (Id(i), (string?)Calls(i + 1))));

        var reaching = lookup.RootsReaching([Id(depth + 1)]);

        reaching.Should().BeEquivalentTo(Enumerable.Range(1, depth + 1).Select(Id));
        reaching.Should().NotContain(Id(0), "it is depth + 1 hops from the workflow");
    }

    [Fact]
    public void A_workflow_nothing_calls_is_reached_by_itself_alone()
    {
        Over((0, [1])).RootsReaching([Id(7)]).Should().BeEquivalentTo([Id(7)]);
    }
}
