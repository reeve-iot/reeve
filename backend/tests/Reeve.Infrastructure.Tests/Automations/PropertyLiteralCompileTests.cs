using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class PropertyLiteralCompileTests
{
    private const string Device = "3f2504e0-4f89-11d3-9a0c-0305e82c3301";

    public static TheoryData<string> MalformedLiterals() => new()
    {
        "\"light.isOn\"",
        "7",
        "true",
        "[]",
        "[{\"deviceId\":\"" + Device + "\",\"key\":\"light.isOn\"}]",
        "{}",
        "{\"key\":\"light.isOn\"}",
        "{\"deviceId\":\"" + Device + "\"}",
        "{\"deviceId\":\"" + Device + "\",\"key\":\"light.isOn\",\"channel\":1}",
        "{\"deviceId\":\"not-a-uuid\",\"key\":\"light.isOn\"}",
        "{\"deviceId\":\"\",\"key\":\"light.isOn\"}",
        "{\"deviceId\":7,\"key\":\"light.isOn\"}",
        "{\"deviceId\":null,\"key\":\"light.isOn\"}",
        "{\"deviceId\":\"" + Device + "\",\"key\":7}",
        "{\"deviceId\":\"" + Device + "\",\"key\":null}",
    };

    [Fact]
    public void An_object_with_exactly_a_uuid_device_id_and_a_key_is_a_literal_of_the_term()
    {
        var result = CompileLiteral("{\"deviceId\":\"" + Device + "\",\"key\":\"light.isOn\"}");

        result.Diagnostics.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(MalformedLiterals))]
    public void A_malformed_literal_is_literal_port_value_invalid_and_no_compilation_fault(string literal)
    {
        CompilationResult? result = null;

        var compile = () => result = CompileLiteral(literal);

        compile.Should().NotThrow();
        result!.Diagnostics.Select(d => d.RuleId).Should().Equal(CompilationRules.LiteralPortValueInvalid);
        result.Diagnostics.Should().ContainSingle().Which.NodeId.Should().Be("sink");
    }

    [Theory]
    [InlineData("false")]
    [InlineData("\"expr:1 < 2\"")]
    public void A_value_in_the_node_configuration_feeds_the_value_input(string value)
    {
        CompileConfiguredValue(value).Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void A_configured_value_of_another_type_is_refused_on_the_value_input()
    {
        var finding = CompileConfiguredValue("\"warm\"").Diagnostics.Should().ContainSingle().Which;

        finding.RuleId.Should().Be(CompilationRules.LiteralPortValueInvalid);
        finding.PortName.Should().Be("Value");
    }

    private static CompilationResult CompileConfiguredValue(string valueJson) =>
        Compile(
            new() { ["Target"] = Literal("{\"deviceId\":\"" + Device + "\",\"key\":\"light.isOn\"}") },
            new() { ["Value"] = JsonSerializer.Deserialize<JsonElement>(valueJson) });

    private static CompilationResult CompileLiteral(string literalJson) =>
        Compile(new() { ["Target"] = Literal(literalJson), ["Value"] = Literal("true") }, []);

    private static object Literal(string json) =>
        new { type = "literal", literalValue = JsonSerializer.Deserialize<JsonElement>(json) };

    private static CompilationResult Compile(Dictionary<string, object> mappings, Dictionary<string, JsonElement> configuration)
    {
        var definition = new WorkflowDefinition
        {
            Nodes =
            [
                new() { Id = "start", BlockTypeId = WorkflowGraphHelpers.WorkflowInputBlockTypeId },
                new() { Id = "sink", BlockTypeId = "SetProperty", Config = configuration, TypeArguments = new Dictionary<string, string> { ["T"] = "Boolean" } },
            ],
            Edges =
            [
                new() { Id = "e1", SourceNodeId = "start", TargetNodeId = "sink", Mappings = JsonSerializer.SerializeToElement(mappings) },
            ],
        };
        return WorkflowCompiler.CompileAsync(definition, new Shapes(BlockShape.From(new SetPropertyBlockFactory())),
            CanvasSignature.Empty, new CompilationOptions { TypeRegistry = TestTypeRegistry.Create() }).GetAwaiter().GetResult();
    }

    private sealed class Shapes(BlockShape shape) : IBlockShapeSource
    {
        public BlockShape? Find(string blockTypeId) =>
            string.Equals(blockTypeId, shape.BlockTypeId, StringComparison.OrdinalIgnoreCase) ? shape : null;
    }
}
