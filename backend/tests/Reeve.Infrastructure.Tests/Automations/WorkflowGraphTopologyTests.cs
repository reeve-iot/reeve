using System;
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

public sealed class WorkflowGraphTopologyTests
{
    private static WorkflowNodeDefinition Node(string id) => new() { Id = id, BlockTypeId = "x" };

    private static WorkflowConnectionDefinition Conn(string from, string to) =>
        new() { SourceNodeId = from, TargetNodeId = to };

    private static WorkflowNodeDefinition InputNode(string id) =>
        new() { Id = id, BlockTypeId = "WorkflowInput" };

    [Fact]
    public void TopologicalSort_a_long_chain_keeps_strict_dependency_order()
    {
        var def = new WorkflowDefinition
        {
            Nodes = new[] { Node("D"), Node("C"), Node("B"), Node("A") },
            Edges = new[] { Conn("A", "B"), Conn("B", "C"), Conn("C", "D") },
        };

        var order = WorkflowGraphHelpers.TopologicalSort(def).ToList();

        order.Should().HaveCount(4);
        order.IndexOf("A").Should().BeLessThan(order.IndexOf("B"));
        order.IndexOf("B").Should().BeLessThan(order.IndexOf("C"));
        order.IndexOf("C").Should().BeLessThan(order.IndexOf("D"));
    }

    [Fact]
    public void TopologicalSort_diamond_places_fan_in_node_last()
    {
        var def = new WorkflowDefinition
        {
            Nodes = new[] { Node("A"), Node("B"), Node("C"), Node("D") },
            Edges = new[] { Conn("A", "B"), Conn("A", "C"), Conn("B", "D"), Conn("C", "D") },
        };

        var order = WorkflowGraphHelpers.TopologicalSort(def).ToList();

        order.Should().HaveCount(4);
        order.IndexOf("A").Should().BeLessThan(order.IndexOf("B"));
        order.IndexOf("A").Should().BeLessThan(order.IndexOf("C"));
        order.IndexOf("D").Should().BeGreaterThan(order.IndexOf("B"));
        order.IndexOf("D").Should().BeGreaterThan(order.IndexOf("C"));
        order.Last().Should().Be("D");
    }

    [Fact]
    public void TopologicalSort_detects_a_genuine_cycle()
    {
        var def = new WorkflowDefinition
        {
            Nodes = new[] { Node("A"), Node("B"), Node("C") },
            Edges = new[] { Conn("A", "B"), Conn("B", "C"), Conn("C", "A") },
        };

        var act = () => WorkflowGraphHelpers.TopologicalSort(def);

        act.Should().Throw<WorkflowValidationException>();
    }

    [Fact]
    public void TopologicalSort_emits_every_node_exactly_once_for_a_valid_dag()
    {
        var def = new WorkflowDefinition
        {
            Nodes = new[] { Node("A"), Node("B"), Node("C"), Node("D"), Node("E") },
            Edges = new[] { Conn("A", "B"), Conn("A", "C"), Conn("B", "D"), Conn("C", "D"), Conn("D", "E") },
        };

        var order = WorkflowGraphHelpers.TopologicalSort(def).ToList();

        order.Should().HaveCount(5);
        order.Should().OnlyHaveUniqueItems();
        order.Should().BeEquivalentTo(new[] { "A", "B", "C", "D", "E" });
    }

    [Fact]
    public void ValidateStartAndReachability_tolerates_dangling_edges_on_a_clean_spine()
    {
        var def = new WorkflowDefinition
        {
            Nodes = new[] { InputNode("in"), Node("a"), Node("b") },
            Edges = new[]
            {
                Conn("in", "a"), Conn("a", "b"),
                Conn("b", "PHANTOM_TARGET"),
                Conn("GHOST_SOURCE", "a"),
            },
        };

        var act = () => WorkflowGraphHelpers.ValidateStartAndReachability(def);

        act.Should().NotThrow();
    }

    [Fact]
    public void ValidateStartAndReachability_dangling_edge_with_real_endpoint_does_not_corrupt_root_detection()
    {
        var def = new WorkflowDefinition
        {
            Nodes = new[] { InputNode("in"), Node("a"), Node("b") },
            Edges = new[] { Conn("in", "a"), Conn("a", "b"), Conn("a", "PHANTOM") },
        };

        var act = () => WorkflowGraphHelpers.ValidateStartAndReachability(def);
        act.Should().NotThrow();

        var twoRoots = new WorkflowDefinition
        {
            Nodes = new[] { InputNode("in"), Node("orphan"), Node("a") },
            Edges = new[] { Conn("in", "a"), Conn("orphan", "a") },
        };
        var rejected = () => WorkflowGraphHelpers.ValidateStartAndReachability(twoRoots);
        rejected.Should().Throw<WorkflowValidationException>().WithMessage("*orphan*");
    }

    private static WorkflowConnectionDefinition LiteralMapping(
        string from, string to, string targetInput, string type, string literalJson)
    {
        var raw = $"{{\"{targetInput}\":{{\"type\":\"{type}\",\"literalValue\":{literalJson}}}}}";
        return new WorkflowConnectionDefinition
        {
            SourceNodeId = from,
            TargetNodeId = to,
            Mappings = JsonDocument.Parse(raw).RootElement.Clone(),
        };
    }

    [Fact]
    public void ReadMappings_marks_a_literal_typed_mapping_as_literal_with_its_value()
    {
        var conn = LiteralMapping("src", "tgt", "Threshold", "literal", "42");

        var mapping = WorkflowGraphHelpers.ReadMappings(conn.Mappings!.Value).Single();

        mapping.TargetInput.Should().Be("Threshold");
        mapping.IsLiteral.Should().BeTrue();
        mapping.LiteralValue.Should().Be(42L);
        mapping.SourceOutput.Should().BeEmpty();
    }

    [Fact]
    public void ReadMappings_matches_literal_type_case_insensitively()
    {
        var conn = LiteralMapping("src", "tgt", "Mode", "Literal", "\"auto\"");

        var mapping = WorkflowGraphHelpers.ReadMappings(conn.Mappings!.Value).Single();

        mapping.IsLiteral.Should().BeTrue();
        mapping.LiteralValue.Should().Be("auto");
        mapping.TargetInput.Should().Be("Mode");
    }

    [Fact]
    public void ReadMappings_a_non_literal_mapping_is_not_treated_as_literal()
    {
        var raw = "{\"DeviceId\":{\"type\":\"direct\",\"sourceOutputName\":\"deviceOut\"}}";
        var element = JsonDocument.Parse(raw).RootElement.Clone();

        var mapping = WorkflowGraphHelpers.ReadMappings(element).Single();

        mapping.IsLiteral.Should().BeFalse();
        mapping.SourceOutput.Should().Be("deviceOut");
        mapping.TargetInput.Should().Be("DeviceId");
    }
}
