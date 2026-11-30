using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Application.Automations;
using Reeve.Infrastructure.Automations;
using Xunit;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowGraphHelpersTests
{
    private static WorkflowNodeDefinition Node(string id) => new() { Id = id, BlockTypeId = "x" };
    private static WorkflowConnectionDefinition Conn(string from, string to) =>
        new() { SourceNodeId = from, TargetNodeId = to };

    [Fact]
    public void TopologicalSort_orders_dependencies_before_dependents()
    {
        var def = new WorkflowDefinition
        {
            Nodes = new[] { Node("C"), Node("B"), Node("A") },
            Edges = new[] { Conn("A", "B"), Conn("B", "C") },
        };

        var order = WorkflowGraphHelpers.TopologicalSort(def).ToList();

        order.Should().HaveCount(3);
        order.IndexOf("A").Should().BeLessThan(order.IndexOf("B"));
        order.IndexOf("B").Should().BeLessThan(order.IndexOf("C"));
    }

    [Fact]
    public void TopologicalSort_throws_on_cycle()
    {
        var def = new WorkflowDefinition
        {
            Nodes = new[] { Node("A"), Node("B") },
            Edges = new[] { Conn("A", "B"), Conn("B", "A") },
        };

        var act = () => WorkflowGraphHelpers.TopologicalSort(def);

        act.Should().Throw<WorkflowValidationException>().WithMessage("*cycle*");
    }

    [Fact]
    public void TopologicalSort_ignores_connections_referencing_unknown_nodes()
    {
        var def = new WorkflowDefinition
        {
            Nodes = new[] { Node("A"), Node("B") },
            Edges = new[] { Conn("A", "B"), Conn("GHOST", "A"), Conn("B", "PHANTOM") },
        };

        var order = WorkflowGraphHelpers.TopologicalSort(def).ToList();

        order.Should().BeEquivalentTo(new[] { "A", "B" });
        order.IndexOf("A").Should().BeLessThan(order.IndexOf("B"));
    }

    [Fact]
    public void HasExpressionInputs_true_for_non_raw_expr_input()
    {
        var inputs = new Dictionary<string, object?> { ["x"] = "expr:1 == 1" };
        WorkflowExecutionHelpers.HasExpressionInputs(inputs, rawInputs: null).Should().BeTrue();
    }

    [Fact]
    public void HasExpressionInputs_false_when_no_expr_inputs()
    {
        var inputs = new Dictionary<string, object?> { ["x"] = "plain", ["y"] = 5 };
        WorkflowExecutionHelpers.HasExpressionInputs(inputs, rawInputs: null).Should().BeFalse();
    }

    [Fact]
    public void HasExpressionInputs_skips_raw_declared_inputs()
    {
        var inputs = new Dictionary<string, object?> { ["x"] = "expr:1 == 1" };
        var raw = new HashSet<string> { "x" };
        WorkflowExecutionHelpers.HasExpressionInputs(inputs, raw).Should().BeFalse();
    }

    [Fact]
    public void GetDownstreamNodes_empty_when_no_connections()
    {
        WorkflowGraphHelpers.GetDownstreamNodes("A", connections: null).Should().BeEmpty();
        WorkflowGraphHelpers.GetDownstreamNodes("A", Array.Empty<WorkflowConnectionDefinition>()).Should().BeEmpty();
    }

    [Fact]
    public void GetDownstreamNodes_follows_edges_forward_only()
    {
        var conns = new[] { Conn("A", "B"), Conn("B", "C") };

        WorkflowGraphHelpers.GetDownstreamNodes("A", conns).Should().BeEquivalentTo(new[] { "B", "C" });
        WorkflowGraphHelpers.GetDownstreamNodes("C", conns).Should().BeEmpty();
    }

    [Fact]
    public void GetDownstreamNodes_excludes_start_node_and_terminates_on_cycle()
    {
        var conns = new[] { Conn("A", "B"), Conn("B", "C"), Conn("C", "B") };

        var downstream = WorkflowGraphHelpers.GetDownstreamNodes("A", conns);

        downstream.Should().BeEquivalentTo(new[] { "B", "C" });
        downstream.Should().NotContain("A");
    }

    [Fact]
    public void GetDownstreamNodes_excludes_start_node_on_back_edge()
    {
        var conns = new[] { Conn("A", "B"), Conn("B", "A") };

        var downstream = WorkflowGraphHelpers.GetDownstreamNodes("A", conns);

        downstream.Should().BeEquivalentTo(new[] { "B" });
        downstream.Should().NotContain("A");
    }

    private static WorkflowNodeDefinition InputNode(string id) =>
        new() { Id = id, BlockTypeId = "WorkflowInput" };

    [Fact]
    public void ValidateStartAndReachability_passes_for_single_input_root_spine()
    {
        var def = new WorkflowDefinition
        {
            Nodes = new[] { InputNode("in"), Node("a"), Node("b") },
            Edges = new[] { Conn("in", "a"), Conn("a", "b") },
        };

        var act = () => WorkflowGraphHelpers.ValidateStartAndReachability(def);

        act.Should().NotThrow();
    }

    [Fact]
    public void ValidateStartAndReachability_passes_on_empty_canvas()
    {
        var def = new WorkflowDefinition { Nodes = Array.Empty<WorkflowNodeDefinition>() };

        var act = () => WorkflowGraphHelpers.ValidateStartAndReachability(def);

        act.Should().NotThrow();
    }

    [Fact]
    public void ValidateStartAndReachability_throws_when_a_second_node_has_no_incoming_edge()
    {
        var def = new WorkflowDefinition
        {
            Nodes = new[] { InputNode("in"), Node("notify"), Node("a") },
            Edges = new[] { Conn("in", "a"), Conn("notify", "a") },
        };

        var act = () => WorkflowGraphHelpers.ValidateStartAndReachability(def);

        act.Should().Throw<WorkflowValidationException>()
            .WithMessage("*single start*").WithMessage("*notify*");
    }

    [Fact]
    public void ValidateStartAndReachability_throws_when_there_is_no_input_node()
    {
        var def = new WorkflowDefinition
        {
            Nodes = new[] { Node("a"), Node("b") },
            Edges = new[] { Conn("a", "b") },
        };

        var act = () => WorkflowGraphHelpers.ValidateStartAndReachability(def);

        act.Should().Throw<WorkflowValidationException>().WithMessage("*no start node*");
    }

    [Fact]
    public void ValidateStartAndReachability_reports_unreachable_node_with_real_incoming_edge()
    {
        var def = new WorkflowDefinition
        {
            Nodes = new[] { InputNode("in"), Node("a"), Node("iso1"), Node("iso2") },
            Edges = new[] { Conn("in", "a"), Conn("iso1", "iso2"), Conn("iso2", "iso1") },
        };

        var act = () => WorkflowGraphHelpers.ValidateStartAndReachability(def);

        act.Should().Throw<WorkflowValidationException>()
            .WithMessage("*not reachable*").WithMessage("*iso1*");
    }

    [Fact]
    public void ValidateStartAndReachability_throws_when_the_input_node_has_an_incoming_edge()
    {
        var def = new WorkflowDefinition
        {
            Nodes = new[] { InputNode("in"), Node("a") },
            Edges = new[] { Conn("in", "a"), Conn("a", "in") },
        };

        var act = () => WorkflowGraphHelpers.ValidateStartAndReachability(def);

        act.Should().Throw<WorkflowValidationException>()
            .WithMessage("*Workflow Input node*");
    }

    private static WorkflowConnectionDefinition MappedConn(string from, string to, params string[] targetInputs)
    {
        var obj = string.Join(",", targetInputs.Select(i => $"\"{i}\":{{\"type\":\"direct\",\"sourceOutputName\":\"{i}\"}}"));
        using var doc = System.Text.Json.JsonDocument.Parse("{" + obj + "}");
        return new WorkflowConnectionDefinition { SourceNodeId = from, TargetNodeId = to, Mappings = doc.RootElement.Clone() };
    }

    [Fact]
    public void ValidateNoDuplicateInputMappings_throws_when_one_input_is_fed_by_two_edges()
    {
        var def = new WorkflowDefinition
        {
            Nodes = new[] { InputNode("in"), Node("a"), Node("b"), Node("join") },
            Edges = new[]
            {
                Conn("in", "a"), Conn("in", "b"),
                MappedConn("a", "join", "DeviceId"),
                MappedConn("b", "join", "DeviceId"),
            },
        };

        var act = () => WorkflowGraphHelpers.ValidateNoDuplicateInputMappings(def);

        act.Should().Throw<WorkflowValidationException>()
            .WithMessage("*DeviceId*").WithMessage("*join*");
    }

    [Fact]
    public void ValidateNoDuplicateInputMappings_passes_when_two_parents_map_different_inputs()
    {
        var def = new WorkflowDefinition
        {
            Nodes = new[] { InputNode("in"), Node("a"), Node("b"), Node("join") },
            Edges = new[]
            {
                Conn("in", "a"), Conn("in", "b"),
                MappedConn("a", "join", "Lock"),
                MappedConn("b", "join", "Light"),
            },
        };

        var act = () => WorkflowGraphHelpers.ValidateNoDuplicateInputMappings(def);

        act.Should().NotThrow();
    }

    [Fact]
    public void ValidateNoDuplicateInputMappings_ignores_order_only_edges()
    {
        var def = new WorkflowDefinition
        {
            Nodes = new[] { InputNode("in"), Node("a"), Node("b"), Node("join") },
            Edges = new[] { Conn("in", "a"), Conn("in", "b"), Conn("a", "join"), Conn("b", "join") },
        };

        var act = () => WorkflowGraphHelpers.ValidateNoDuplicateInputMappings(def);

        act.Should().NotThrow();
    }

    [Fact]
    public void ValidateRootCanvas_runs_start_reachability_and_collision_checks()
    {
        var twoRoots = new WorkflowDefinition
        {
            Nodes = new[] { InputNode("in"), Node("orphan"), Node("a") },
            Edges = new[] { Conn("in", "a"), Conn("orphan", "a") },
        };
        var collision = new WorkflowDefinition
        {
            Nodes = new[] { InputNode("in"), Node("a"), Node("b"), Node("join") },
            Edges = new[]
            {
                Conn("in", "a"), Conn("in", "b"),
                MappedConn("a", "join", "DeviceId"),
                MappedConn("b", "join", "DeviceId"),
            },
        };

        var actStart = () => WorkflowGraphHelpers.ValidateRootCanvas(twoRoots);
        var actCollision = () => WorkflowGraphHelpers.ValidateRootCanvas(collision);

        actStart.Should().Throw<WorkflowValidationException>().WithMessage("*single start*");
        actCollision.Should().Throw<WorkflowValidationException>().WithMessage("*multiple parents*");
    }

    private static WorkflowNodeDefinition BranchNode(
        string id, params (string Name, WorkflowDefinition Def)[] subCanvases) =>
        new()
        {
            Id = id,
            BlockTypeId = "IfElse",
            SubCanvases = subCanvases.ToDictionary(s => s.Name, s => s.Def),
        };

    [Fact]
    public void ValidateAllCanvases_passes_when_root_and_subcanvas_are_valid_spines()
    {
        var then = new WorkflowDefinition
        {
            Nodes = new[] { InputNode("__workflow_input__"), Node("act") },
            Edges = new[] { Conn("__workflow_input__", "act") },
        };
        var emptyElse = new WorkflowDefinition { Nodes = Array.Empty<WorkflowNodeDefinition>() };
        var def = new WorkflowDefinition
        {
            Nodes = new[] { InputNode("in"), BranchNode("ifn", ("Then", then), ("Else", emptyElse)) },
            Edges = new[] { Conn("in", "ifn") },
        };

        var act = () => WorkflowGraphHelpers.ValidateAllCanvases(def);

        act.Should().NotThrow();
    }

    [Fact]
    public void ValidateAllCanvases_throws_when_a_subcanvas_node_is_unreachable()
    {
        var brokenThen = new WorkflowDefinition
        {
            Nodes = new[] { InputNode("__workflow_input__"), Node("t_set"), Node("t_notify") },
            Edges = new[] { Conn("__workflow_input__", "t_set") },
        };
        var def = new WorkflowDefinition
        {
            Nodes = new[] { InputNode("in"), BranchNode("ifn", ("Then", brokenThen)) },
            Edges = new[] { Conn("in", "ifn") },
        };

        var rootOnly = () => WorkflowGraphHelpers.ValidateRootCanvas(def);
        rootOnly.Should().NotThrow();

        var act = () => WorkflowGraphHelpers.ValidateAllCanvases(def);

        act.Should().Throw<WorkflowValidationException>().WithMessage("*t_notify*");
    }

    [Fact]
    public void ValidateAllCanvases_recurses_into_nested_subcanvases()
    {
        var innerThen = new WorkflowDefinition
        {
            Nodes = new[] { InputNode("__workflow_input__"), Node("deep_orphan") },
            Edges = Array.Empty<WorkflowConnectionDefinition>(),
        };
        var outerThen = new WorkflowDefinition
        {
            Nodes = new[] { InputNode("__workflow_input__"), BranchNode("inner", ("Then", innerThen)) },
            Edges = new[] { Conn("__workflow_input__", "inner") },
        };
        var def = new WorkflowDefinition
        {
            Nodes = new[] { InputNode("in"), BranchNode("outer", ("Then", outerThen)) },
            Edges = new[] { Conn("in", "outer") },
        };

        var act = () => WorkflowGraphHelpers.ValidateAllCanvases(def);

        act.Should().Throw<WorkflowValidationException>().WithMessage("*deep_orphan*");
    }

    [Fact]
    public void ReadMappings_reads_nothing_from_the_array_form()
    {
        var mappings = JsonDocument.Parse("[{\"sourceOutput\":\"lamp\",\"targetInput\":\"DeviceId\"}]").RootElement.Clone();

        var read = WorkflowGraphHelpers.ReadMappings(mappings).ToList();

        read.Should().BeEmpty();
    }
}
