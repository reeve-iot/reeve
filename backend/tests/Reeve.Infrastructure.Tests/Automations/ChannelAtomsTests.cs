using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class ChannelAtomsTests
{
    private const string Device = "3f2504e0-4f89-11d3-9a0c-0305e82c3301";

    [Theory]
    [InlineData("OutletChannel", "Property<Boolean>", true)]
    [InlineData("SwitchChannel", "Property<Boolean>", true)]
    [InlineData("OutletChannel", "OutletChannel", true)]
    [InlineData("OutletChannel?", "Property<Boolean>?", true)]
    [InlineData("Property<Boolean>", "OutletChannel", false)]
    [InlineData("Property<Boolean>", "SwitchChannel", false)]
    [InlineData("Property<Boolean>?", "OutletChannel?", false)]
    [InlineData("OutletChannel", "SwitchChannel", false)]
    [InlineData("SwitchChannel", "OutletChannel", false)]
    [InlineData("OutletChannel", "Property<Number>", false)]
    [InlineData("OutletChannel", "Device", false)]
    [InlineData("LightDevice", "OutletChannel", false)]
    public void A_wire_to_or_from_a_channel_follows_its_one_row_and_a_plain_property_never_narrows(string from, string to, bool accepted)
    {
        var diagnostics = CompileWire(from, to).Diagnostics;
        var shown = string.Join("; ", diagnostics.Select(d => $"{d.RuleId} {d.NodeId}: {d.Message}"));

        if (accepted)
            diagnostics.Should().BeEmpty(shown);
        else
            diagnostics.Should().ContainSingle(shown).Which.RuleId.Should().Be(CompilationRules.PortTypeMismatch);
    }

    [Fact]
    public void A_channel_wired_to_a_set_property_target_binds_its_t_to_boolean()
    {
        var shown = CompileIntoSetProperty("OutletChannel", "true");

        shown.Should().BeEmpty();
        CompileIntoSetProperty("OutletChannel", "\"on\"").Should().NotBeEmpty("a String value cannot feed the Boolean the channel binds");
    }

    [Theory]
    [InlineData("OutletChannel", "outlet.channels[1].isOn")]
    [InlineData("SwitchChannel", "switch.channels[2].isOn")]
    public void A_property_object_is_a_literal_of_a_channel_input(string term, string key)
    {
        CompileLiteral(term, $"{{\"deviceId\":\"{Device}\",\"key\":\"{key}\"}}").Diagnostics.Should().BeEmpty();
    }

    [Theory]
    [InlineData("\"outlet.channels[1].isOn\"")]
    [InlineData("true")]
    [InlineData("{}")]
    [InlineData("{\"key\":\"outlet.channels[1].isOn\"}")]
    [InlineData("{\"deviceId\":\"not-a-uuid\",\"key\":\"outlet.channels[1].isOn\"}")]
    [InlineData("{\"deviceId\":\"" + Device + "\",\"key\":\"outlet.channels[1].isOn\",\"channel\":1}")]
    public void A_literal_that_is_not_a_property_object_is_refused_on_a_channel_input(string literal)
    {
        CompileLiteral("OutletChannel", literal).Diagnostics.Should().ContainSingle().Which.RuleId.Should().Be(CompilationRules.LiteralPortValueInvalid);
    }

    private static CompilationResult CompileWire(string from, string to)
    {
        var definition = new WorkflowDefinition
        {
            Nodes =
            [
                new() { Id = "start", BlockTypeId = WorkflowGraphHelpers.WorkflowInputBlockTypeId },
                new() { Id = "src", BlockTypeId = "src" },
                new() { Id = "sink", BlockTypeId = "sink" },
            ],
            Edges =
            [
                new() { Id = "e1", SourceNodeId = "start", TargetNodeId = "src", Mappings = JsonSerializer.SerializeToElement(new { }) },
                new()
                {
                    Id = "e2", SourceNodeId = "src", TargetNodeId = "sink",
                    Mappings = JsonSerializer.SerializeToElement(new { d = new { type = "direct", sourceOutputName = "d" } }),
                },
            ],
        };
        return Compile(definition, new Block("src", [], [Port("d", from)]), new Block("sink", [Port("d", to)], []));
    }

    private static CompilationResult CompileLiteral(string term, string literalJson)
    {
        using var literal = JsonDocument.Parse(literalJson);
        var definition = new WorkflowDefinition
        {
            Nodes =
            [
                new() { Id = "start", BlockTypeId = WorkflowGraphHelpers.WorkflowInputBlockTypeId },
                new() { Id = "sink", BlockTypeId = "sink" },
            ],
            Edges =
            [
                new()
                {
                    Id = "e1", SourceNodeId = "start", TargetNodeId = "sink",
                    Mappings = JsonSerializer.SerializeToElement(new { d = new { type = "literal", literalValue = literal.RootElement } }),
                },
            ],
        };
        return Compile(definition, new Block("sink", [Port("d", term)], []));
    }

    private static string CompileIntoSetProperty(string channelTerm, string valueJson)
    {
        using var value = JsonDocument.Parse(valueJson);
        var definition = new WorkflowDefinition
        {
            Nodes =
            [
                new() { Id = "start", BlockTypeId = WorkflowGraphHelpers.WorkflowInputBlockTypeId },
                new() { Id = "src", BlockTypeId = "src" },
                new() { Id = "set", BlockTypeId = "SetProperty" },
            ],
            Edges =
            [
                new() { Id = "e1", SourceNodeId = "start", TargetNodeId = "src", Mappings = JsonSerializer.SerializeToElement(new { }) },
                new()
                {
                    Id = "e2", SourceNodeId = "src", TargetNodeId = "set",
                    Mappings = JsonSerializer.SerializeToElement(new
                    {
                        Target = new { type = "direct", sourceOutputName = "c" },
                        Value = new { type = "literal", literalValue = value.RootElement },
                    }),
                },
            ],
        };
        var result = Compile(definition, new Block("src", [], [Port("c", channelTerm)]), new SetPropertyBlockFactory());
        return string.Join("; ", result.Diagnostics.Select(d => $"{d.RuleId} {d.NodeId}: {d.Message}"));
    }

    private static CompilationResult Compile(WorkflowDefinition definition, params IWorkflowBlockFactory[] blocks) =>
        WorkflowCompiler.CompileAsync(definition, new Shapes(blocks.Select(BlockShape.From).ToArray()),
            CanvasSignature.Empty, new CompilationOptions { TypeRegistry = TestTypeRegistry.Create() }).GetAwaiter().GetResult();

    private static BlockPortDefinition Port(string name, string term) => new(name, name, PortValueType.Of(term), false);

    private sealed class Shapes(params BlockShape[] shapes) : IBlockShapeSource
    {
        public BlockShape? Find(string blockTypeId) =>
            shapes.FirstOrDefault(s => string.Equals(s.BlockTypeId, blockTypeId, StringComparison.OrdinalIgnoreCase));
    }

    private sealed class Block(string id, IReadOnlyCollection<BlockPortDefinition> inputs, IReadOnlyCollection<BlockPortDefinition> outputs)
        : IWorkflowBlockFactory
    {
        public string BlockTypeId => id;
        public string DisplayName => id;
        public string Description => id;
        public string Category => "Test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => inputs;
        public IReadOnlyCollection<BlockPortDefinition> Outputs => outputs;
        public IWorkflowBlockPlugin Create() => throw new NotSupportedException();
    }
}
