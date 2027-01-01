using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WaitBoundCompileTests
{
    private const string Trigger = "WaitForTrigger";
    private const string Template = "WaitTemplate";
    private const string Property = "WaitForProperty";

    [Theory]
    [InlineData(Trigger, null)]
    [InlineData(Trigger, 0)]
    [InlineData(Trigger, -5)]
    [InlineData(Template, null)]
    [InlineData(Template, 0)]
    [InlineData(Template, -5)]
    public async Task A_wait_without_a_timeout_above_zero_does_not_compile(string blockTypeId, int? timeoutSeconds)
    {
        var result = await CompileAsync(blockTypeId, timeoutSeconds);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Subject;
        diagnostic.RuleId.Should().Be(CompilationRules.WaitBoundRequired);
        diagnostic.NodeId.Should().Be("wait");
    }

    [Theory]
    [InlineData(Trigger)]
    [InlineData(Template)]
    public async Task A_wait_with_a_timeout_above_zero_compiles(string blockTypeId)
    {
        var result = await CompileAsync(blockTypeId, 1);

        result.Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task A_property_wait_without_a_timeout_compiles_because_its_default_bounds_it()
    {
        var result = await CompileAsync(Property, null);

        result.Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task A_stored_poll_interval_override_on_a_template_compiles_without_a_finding()
    {
        var result = await CompileAsync(Template, 30, new() { ["PollIntervalSecondsOverride"] = JsonSerializer.SerializeToElement(2) });

        result.Diagnostics.Should().BeEmpty();
    }

    private static async Task<CompilationResult> CompileAsync(
        string blockTypeId, int? timeoutSeconds, Dictionary<string, JsonElement>? stored = null)
    {
        var config = blockTypeId switch
        {
            Trigger => new Dictionary<string, JsonElement> { ["TriggerIds"] = JsonSerializer.SerializeToElement(Guid.Empty.ToString("D")) },
            Template => new Dictionary<string, JsonElement> { ["Expression"] = JsonSerializer.SerializeToElement("expr:1 == 1") },
            Property => new Dictionary<string, JsonElement> { ["Predicate"] = JsonSerializer.SerializeToElement("expr:${value}") },
            _ => throw new ArgumentOutOfRangeException(nameof(blockTypeId), blockTypeId, null),
        };
        if (timeoutSeconds is { } seconds)
        {
            config["TimeoutSeconds"] = JsonSerializer.SerializeToElement(seconds);
        }

        foreach (var (key, value) in stored ?? [])
        {
            config[key] = value;
        }

        var definition = new WorkflowDefinition
        {
            Nodes =
            [
                new() { Id = "start", BlockTypeId = WorkflowGraphHelpers.WorkflowInputBlockTypeId },
                new() { Id = "wait", BlockTypeId = blockTypeId, Config = config, TypeArguments = TypeArgumentsOf(blockTypeId) },
            ],
            Edges = [new() { Id = "e1", SourceNodeId = "start", TargetNodeId = "wait", Mappings = MappingsOf(blockTypeId) }],
        };
        return await WorkflowCompiler.CompileAsync(
            definition, new Shapes(), CanvasSignature.Empty, new CompilationOptions { TypeRegistry = TestTypeRegistry.Create() });
    }

    private static Dictionary<string, string>? TypeArgumentsOf(string blockTypeId) =>
        blockTypeId == Property ? new Dictionary<string, string> { ["T"] = "Boolean" } : null;

    private static JsonElement MappingsOf(string blockTypeId) => JsonSerializer.SerializeToElement(
        blockTypeId == Property
            ? new Dictionary<string, object>
            {
                ["Target"] = new { type = "literal", literalValue = new { deviceId = Guid.NewGuid().ToString("D"), key = "light.isOn" } },
            }
            : []);

    private sealed class Shapes : IBlockShapeSource
    {
        public BlockShape? Find(string blockTypeId) => blockTypeId switch
        {
            Trigger => BlockShape.From(new WaitForTriggerBlockFactory(TimeProvider.System)),
            Template => BlockShape.From(new WaitTemplateBlockFactory()),
            Property => BlockShape.From(new WaitForPropertyBlockFactory(TimeProvider.System)),
            _ => null,
        };
    }
}
