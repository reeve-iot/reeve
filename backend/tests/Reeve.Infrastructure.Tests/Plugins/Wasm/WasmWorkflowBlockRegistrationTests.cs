using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Tests.Plugins.Wasm;

public sealed class WasmWorkflowBlockRegistrationTests
{

    private static (IWasmRuntime Runtime, IWasmModule Module) MakeFakes()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        return (runtime, module);
    }

    private static WasmPluginDescriptor BuildHelloDescriptor()
    {
        var block = new WasmBlockDescriptor(
            BlockTypeId: "hello",
            DisplayName: "Hello World",
            Description: "Greets the caller",
            Category: "Utility",
            Inputs: [new BlockPortDefinition("name", "Name", PortValueType.String, IsRequired: true)],
            Outputs: [new BlockPortDefinition("greeting", "Greeting", PortValueType.String, IsRequired: false)],
            IsIdempotent: true);

        return new WasmPluginDescriptor(SchemaVersion: "1.0", WorkflowBlocks: [block]);
    }

    [Fact]
    public void GetWorkflowBlockFactories_single_block_returns_one_factory_with_correct_metadata()
    {
        var (runtime, module) = MakeFakes();
        var descriptor = BuildHelloDescriptor();
        var sut = new WasmWorkflowBlockRegistration(descriptor, runtime, module, "acme.hello@1.2.0");

        var factories = sut.GetWorkflowBlockFactories();

        factories.Should().HaveCount(1);

        var factory = factories.Single();

        factory.BlockTypeId.Should().Be("hello");
        factory.DisplayName.Should().Be("Hello World");
        factory.Description.Should().Be("Greets the caller");
        factory.Category.Should().Be("Utility");
        factory.IsIdempotent.Should().BeTrue();
        factory.HasDynamicPorts.Should().BeFalse();
        factory.Source.Should().Be("acme.hello@1.2.0", "a compilation report names the plugin a block came from");
    }

    [Fact]
    public void GetWorkflowBlockFactories_ports_mirror_descriptor()
    {
        var (runtime, module) = MakeFakes();
        var descriptor = BuildHelloDescriptor();
        var sut = new WasmWorkflowBlockRegistration(descriptor, runtime, module, "acme.hello@1.2.0");

        var factory = sut.GetWorkflowBlockFactories().Single();

        factory.Inputs.Should().HaveCount(1);
        var inputPort = factory.Inputs.Single();
        inputPort.Name.Should().Be("name");
        inputPort.Type.Should().Be(PortValueType.String);

        factory.Outputs.Should().HaveCount(1);
        var outputPort = factory.Outputs.Single();
        outputPort.Name.Should().Be("greeting");
        outputPort.Type.Should().Be(PortValueType.String);
    }

    [Fact]
    public void Factory_Create_returns_WasmWorkflowBlockPlugin()
    {
        var (runtime, module) = MakeFakes();
        var descriptor = BuildHelloDescriptor();
        var sut = new WasmWorkflowBlockRegistration(descriptor, runtime, module, "acme.hello@1.2.0");

        var factory = sut.GetWorkflowBlockFactories().Single();
        var plugin = factory.Create();

        plugin.Should().NotBeNull();
        plugin.Should().BeOfType<WasmWorkflowBlockPlugin>(
            "the factory must return the WASM proxy type, not a different IWorkflowBlockPlugin");
    }

    [Fact]
    public void GetWorkflowBlockFactories_two_block_descriptor_returns_two_factories()
    {
        var (runtime, module) = MakeFakes();

        var blockA = new WasmBlockDescriptor(
            BlockTypeId: "block.alpha",
            DisplayName: "Alpha",
            Description: null,
            Category: null,
            Inputs: [],
            Outputs: [],
            IsIdempotent: false);

        var blockB = new WasmBlockDescriptor(
            BlockTypeId: "block.beta",
            DisplayName: "Beta",
            Description: null,
            Category: null,
            Inputs: [],
            Outputs: [],
            IsIdempotent: true);

        var descriptor = new WasmPluginDescriptor(
            SchemaVersion: "1.0",
            WorkflowBlocks: [blockA, blockB]);

        var sut = new WasmWorkflowBlockRegistration(descriptor, runtime, module, "acme.hello@1.2.0");

        var factories = sut.GetWorkflowBlockFactories();

        factories.Should().HaveCount(2, "one factory per block in the descriptor");

        var ids = factories.Select(f => f.BlockTypeId).ToList();
        ids.Should().Contain("block.alpha");
        ids.Should().Contain("block.beta");
    }
}
