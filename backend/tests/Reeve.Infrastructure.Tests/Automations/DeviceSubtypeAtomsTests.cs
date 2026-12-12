using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Automations;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class DeviceSubtypeAtomsTests
{
    private static readonly string[] SpecSubtypes =
    [
        "SwitchDevice", "LightDevice", "OutletDevice", "SensorDevice", "ClimateDevice", "CoverDevice", "LockDevice", "FanDevice",
        "SmokeCoDetectorDevice", "GasDetectorDevice", "ValveDevice", "CoordinatorDevice", "SirenDevice", "HumidifierDevice",
        "WaterHeaterDevice", "VacuumDevice", "SceneControllerDevice", "MediaPlayerDevice", "AlarmControlPanelDevice", "CameraDevice", "ChimeDevice",
    ];

    [Fact]
    public void The_registry_holds_one_atom_per_concrete_device_type_and_none_for_unknown()
    {
        var types = TestTypeRegistry.Create().Current.Types;

        types.Where(t => t.Owner == "host" && t.Name.EndsWith("Device", StringComparison.Ordinal) && t.Name != "Device")
            .Select(t => t.Name).Should().BeEquivalentTo(SpecSubtypes);
        types.Should().NotContain(t => t.Name == "UnknownDevice");
    }

    [Theory]
    [MemberData(nameof(Subtypes))]
    public void A_subtype_has_the_devices_clr_type_one_json_form_and_one_row_to_device(string name)
    {
        var types = TestTypeRegistry.Create().Current.Types;
        var device = types.Single(t => t.Name == "Device");

        var subtype = types.Single(t => t.Name == name);

        subtype.ClrType.Should().Be<DevicePortValue>().And.Be(device.ClrType);
        subtype.WidensTo.Should().Equal("Device");
        subtype.Literal.Should().BeEquivalentTo(device.Literal);
        subtype.Implements.Should().BeEquivalentTo(device.Implements);
        device.WidensTo.Should().BeEmpty();
    }

    public static TheoryData<string> Subtypes() => new(SpecSubtypes);

    [Theory]
    [InlineData("LightDevice", "Device", true)]
    [InlineData("LightDevice", "LightDevice", true)]
    [InlineData("Device", "Device", true)]
    [InlineData("Device", "LightDevice", false)]
    [InlineData("SwitchDevice", "LightDevice", false)]
    [InlineData("LightDevice", "SwitchDevice", false)]
    [InlineData("Collection<LightDevice>", "Collection<Device>", true)]
    [InlineData("Collection<Device>", "Collection<LightDevice>", false)]
    [InlineData("LightDevice?", "Device?", true)]
    [InlineData("Device?", "LightDevice?", false)]
    public void A_wire_between_device_terms_follows_the_rows_and_a_plain_device_never_narrows(string from, string to, bool accepted)
    {
        var diagnostics = Compile(from, to).Diagnostics;
        var shown = string.Join("; ", diagnostics.Select(d => $"{d.RuleId} {d.NodeId}: {d.Message}"));

        if (accepted)
            diagnostics.Should().BeEmpty(shown);
        else
            diagnostics.Should().ContainSingle(shown).Which.RuleId.Should().Be(CompilationRules.PortTypeMismatch);
    }

    [Fact]
    public void A_device_literal_on_a_subtype_input_is_a_literal_of_that_input_and_a_non_id_is_not()
    {
        var accepted = CompileLiteral("LightDevice", "3f2504e0-4f89-11d3-9a0c-0305e82c3301");
        var refused = CompileLiteral("LightDevice", "not-an-id");

        accepted.Diagnostics.Should().BeEmpty();
        refused.Diagnostics.Should().ContainSingle().Which.RuleId.Should().Be(CompilationRules.LiteralPortValueInvalid);
    }

    private static CompilationResult Compile(string from, string to)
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
        return WorkflowCompiler.CompileAsync(definition,
            new Shapes(new Block("src", [], [Port("d", from)]), new Block("sink", [Port("d", to)], [])),
            CanvasSignature.Empty, new CompilationOptions { TypeRegistry = TestTypeRegistry.Create() }).GetAwaiter().GetResult();
    }

    private static CompilationResult CompileLiteral(string term, string literal)
    {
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
                    Mappings = JsonSerializer.SerializeToElement(new { d = new { type = "literal", literalValue = literal } }),
                },
            ],
        };
        return WorkflowCompiler.CompileAsync(definition, new Shapes(new Block("sink", [Port("d", term)], [])),
            CanvasSignature.Empty, new CompilationOptions { TypeRegistry = TestTypeRegistry.Create() }).GetAwaiter().GetResult();
    }

    private static BlockPortDefinition Port(string name, string term) => new(name, name, PortValueType.Of(term), false);

    private sealed class Shapes(params Block[] blocks) : IBlockShapeSource
    {
        private readonly Dictionary<string, BlockShape> shapes = blocks.ToDictionary(b => b.BlockTypeId, BlockShape.From, StringComparer.OrdinalIgnoreCase);

        public BlockShape? Find(string blockTypeId) => shapes.GetValueOrDefault(blockTypeId);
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
