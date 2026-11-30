using AwesomeAssertions;
using Reeve.Infrastructure.Devices.ModelFindings;
using ReeveWorkflow.Core.Execution;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.ModelFindings;

public sealed class StaticSubWorkflowClosureTests
{
    private static Guid Id(int n) => new(n, 0, 0, [0, 0, 0, 0, 0, 0, 0, 1]);

    private static Func<Guid, IEnumerable<Guid>> Graph(params (int From, int[] To)[] edges)
    {
        var map = edges.ToDictionary(e => Id(e.From), e => e.To.Select(Id).ToArray());
        return id => map.TryGetValue(id, out var to) ? to : [];
    }

    private static Func<Guid, IEnumerable<Guid>> Chain(int length) =>
        Graph(Enumerable.Range(0, length).Select(i => (i, new[] { i + 1 })).ToArray());

    [Fact]
    public void A_workflow_with_no_sub_workflows_is_its_own_closure()
    {
        StaticSubWorkflowClosure.Of(Id(0), Graph()).Should().Equal(Id(0));
    }

    [Fact]
    public void The_root_comes_first_and_nearer_workflows_before_farther_ones()
    {
        var graph = Graph((0, [1, 2]), (1, [3]), (2, [4]));

        var closure = StaticSubWorkflowClosure.Of(Id(0), graph);

        closure[0].Should().Be(Id(0));
        closure.Skip(1).Take(2).Should().BeEquivalentTo([Id(1), Id(2)]);
        closure.Skip(3).Should().BeEquivalentTo([Id(3), Id(4)]);
    }

    [Fact]
    public void The_closure_reaches_as_deep_as_the_engine_runs_sub_workflows()
    {
        var depth = WorkflowRunAdmission.MaxWorkflowCallDepth;

        StaticSubWorkflowClosure.Of(Id(0), Chain(depth)).Should().Equal(Enumerable.Range(0, depth + 1).Select(Id));
    }

    [Fact]
    public void A_workflow_deeper_than_the_engine_runs_is_not_in_the_closure()
    {
        var depth = WorkflowRunAdmission.MaxWorkflowCallDepth;

        StaticSubWorkflowClosure.Of(Id(0), Chain(depth + 1)).Should().Equal(Enumerable.Range(0, depth + 1).Select(Id));
    }

    [Fact]
    public void A_workflow_at_the_deepest_level_is_listed_but_not_looked_up()
    {
        var depth = WorkflowRunAdmission.MaxWorkflowCallDepth;
        var asked = new List<Guid>();
        var chain = Chain(depth + 2);

        StaticSubWorkflowClosure.Of(Id(0), id => { asked.Add(id); return chain(id); });

        asked.Should().Equal(Enumerable.Range(0, depth).Select(Id));
    }

    [Fact]
    public void A_diamond_counts_the_shared_workflow_once()
    {
        var asked = new List<Guid>();
        var graph = Graph((0, [1, 2]), (1, [3]), (2, [3]), (3, [4]));

        var closure = StaticSubWorkflowClosure.Of(Id(0), id => { asked.Add(id); return graph(id); });

        closure.Should().BeEquivalentTo([Id(0), Id(1), Id(2), Id(3), Id(4)]).And.HaveCount(5);
        asked.Where(id => id == Id(3)).Should().HaveCount(1);
    }

    [Fact]
    public void A_duplicate_target_of_one_workflow_counts_once()
    {
        StaticSubWorkflowClosure.Of(Id(0), Graph((0, [1, 1, 1]))).Should().Equal(Id(0), Id(1));
    }

    [Fact]
    public void A_self_cycle_terminates()
    {
        StaticSubWorkflowClosure.Of(Id(0), Graph((0, [0]))).Should().Equal(Id(0));
    }

    [Fact]
    public void A_two_cycle_terminates_and_holds_both_members_once()
    {
        StaticSubWorkflowClosure.Of(Id(0), Graph((0, [1]), (1, [0]))).Should().Equal(Id(0), Id(1));
    }

    [Fact]
    public void A_cycle_that_does_not_include_the_root_terminates()
    {
        StaticSubWorkflowClosure.Of(Id(0), Graph((0, [1]), (1, [2]), (2, [1]))).Should().Equal(Id(0), Id(1), Id(2));
    }

    [Fact]
    public void A_loop_that_is_re_entered_more_than_once_asks_each_workflow_once()
    {
        var asked = new List<Guid>();
        var graph = Graph((0, [1]), (1, [2, 1]), (2, [3, 1]), (3, [2, 0]));

        var closure = StaticSubWorkflowClosure.Of(Id(0), id => { asked.Add(id); return graph(id); });

        closure.Should().Equal(Id(0), Id(1), Id(2), Id(3));
        asked.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void A_workflow_is_counted_at_its_shortest_depth_not_the_first_one_found()
    {
        var graph = Graph(
            (0, [1, 6]), (1, [2]), (2, [3]), (3, [4]), (4, [5]), (5, [6]), (6, [7]), (7, [8]), (8, [9]), (9, [10]),
            (10, [11]), (11, [12]), (12, [13]), (13, [14]));

        StaticSubWorkflowClosure.Of(Id(0), graph).Should().Contain(Id(14));
    }

    [Fact]
    public void A_deleted_or_unpublished_workflow_is_listed_and_contributes_nothing_beyond_itself()
    {
        var asked = new List<Guid>();
        var graph = Graph((0, [7]));

        var closure = StaticSubWorkflowClosure.Of(Id(0), id => { asked.Add(id); return graph(id); });

        closure.Should().Equal(Id(0), Id(7));
        asked.Should().BeEquivalentTo([Id(0), Id(7)]);
    }

    [Fact]
    public void One_walk_does_not_leak_into_the_next()
    {
        var graph = Graph((0, [1]), (1, [0]));

        StaticSubWorkflowClosure.Of(Id(0), graph);

        StaticSubWorkflowClosure.Of(Id(1), graph).Should().Equal(Id(1), Id(0));
    }

    [Fact]
    public void Targets_come_from_the_static_calls_of_a_traced_definition()
    {
        var childA = Id(1);
        var childB = Id(2);
        var json = $$$"""
            {"nodes":[
              {"id":"a","blockTypeId":"SubWorkflow","configuration":{"WorkflowId":"{{{childA}}}"}},
              {"id":"again","blockTypeId":"SubWorkflow","configuration":{"WorkflowId":"{{{childA}}}"}},
              {"id":"b","blockTypeId":"SubWorkflow","configuration":{"WorkflowId":"{{{childB}}}"}}
            ],"edges":[]}
            """;

        StaticSubWorkflowClosure.TargetsOf(WorkflowInputTracer.Trace(json)).Should().BeEquivalentTo([childA, childB]);
    }
}
