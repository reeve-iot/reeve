using AwesomeAssertions;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.PluginHost.Tests.Loading;

public sealed class PluginTypeDescriberBlockTests
{
    private static PluginTypeDescriptor Describe(string fixture, string pluginTypeId) =>
        new PluginTypeDescriber().Describe(new DescribeTypeRequest(PoolFixtureAssemblies.PathOf(fixture), pluginTypeId));

    [Fact]
    public void Every_block_member_port_field_and_sub_canvas_is_described_as_declared()
    {
        var block = Describe("PluginForPool", "pool-fixture").Parts.Blocks.Single(candidate => candidate.BlockTypeId == "pool-fixture.described-only");

        block.DisplayName.Should().Be("Described only");
        block.Description.Should().Be("Sets every member the description carries.");
        block.Category.Should().Be("Pool fixture");
        block.IsIdempotent.Should().BeTrue();
        block.IsPrivileged.Should().BeTrue();
        block.Source.Should().Be("pool-fixture-source");
        block.HasDynamicPorts.Should().BeTrue();
        block.SupportsDeclaredOutputs.Should().BeTrue();
        block.DeclaredOutputsCollect.Should().BeTrue();
        block.OnlyDrivesItsSubCanvases.Should().BeTrue();
        block.CanSuspend.Should().BeTrue();
        block.PortsAreResolvedElsewhere.Should().BeTrue();
        block.RunsWorkflowFrom.Should().Be("Workflow");
        block.TypeParameters.Should().ContainSingle().Which.Should().BeEquivalentTo(new BlockTypeParameterDescriptor("T", ["Comparable"]));
        block.Inputs.Should().BeEquivalentTo(
            [
                new BlockPortDescriptor("Items", "Items", "Collection<$T>", true, null, [], false),
                new BlockPortDescriptor("Filter", "Filter", "Expression<Boolean>", false, null, [new BlockScopeVariableDescriptor("item", "$T")], false),
                new BlockPortDescriptor("Headers", "Headers", "Map<String,String>", false, null, [], true),
                new BlockPortDescriptor("Mode", "Mode", "String", false, ["One", "Two"], [], false),
            ],
            options => options.WithStrictOrdering());
        block.Outputs.Should().ContainSingle().Which.Should().BeEquivalentTo(new BlockPortDescriptor("Result", "Result", "$T", false, null, [], false));
        block.ConfigurationSchema.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new BlockConfigFieldDescriptor("Limit", "Limit", BlockConfigFieldType.Int, true, "3", "How many", null));
        var subCanvas = block.SubCanvases.Should().ContainSingle().Subject;
        subCanvas.Name.Should().Be("Body");
        subCanvas.Inputs.Should().ContainSingle().Which.Should().BeEquivalentTo(new BlockPortDescriptor("Entry", "Entry", "$T", true, null, [], false));
        subCanvas.Outputs.Should().ContainSingle().Which.Should().BeEquivalentTo(new BlockPortDescriptor("Exit", "Exit", "Boolean", false, null, [], false));
    }

    [Fact]
    public void A_registrable_block_keeps_its_secret_input_allowed_values_and_enum_field()
    {
        var block = Describe("PluginForPool", "pool-fixture").Parts.Blocks.Single(candidate => candidate.BlockTypeId == "pool-fixture.echo");

        block.Inputs.Select(port => (port.Name, port.Type, port.IsRequired, port.Sensitive)).Should().Equal(
            ("Text", "String", true, false), ("Case", "String", false, false), ("Headers", "Map<String,String>", false, true));
        block.Inputs.Single(port => port.Name == "Case").AllowedValues.Should().Equal("Upper", "Lower");
        block.ConfigurationSchema.Select(field => (field.Name, field.Type, field.Required, field.DefaultValue)).Should().Equal(
            ("Suffix", BlockConfigFieldType.String, false, "!"), ("Mode", BlockConfigFieldType.Enum, true, "Plain"));
        block.ConfigurationSchema[1].AllowedValues.Should().Equal("Plain", "Loud");
        block.Outputs.Select(port => port.Name).Should().Equal("Echoed", "Length");
        block.IsIdempotent.Should().BeTrue();
        block.IsPrivileged.Should().BeFalse();
        block.Source.Should().Be("pool-fixture");
    }

    [Fact]
    public void Every_config_field_type_of_the_abstractions_has_a_mirror()
    {
        Enum.GetNames<BlockConfigFieldType>().Should().BeEquivalentTo(Enum.GetNames<ConfigFieldType>());
    }

    [Fact]
    public void A_block_only_assembly_is_described_without_a_factory()
    {
        var descriptor = Describe("PluginWithBlocksOnly", "blocks-only");

        descriptor.PluginTypeId.Should().Be("blocks-only");
        descriptor.Factory.Should().BeNull();
        descriptor.Parts.Blocks.Select(block => block.BlockTypeId).Should().BeEquivalentTo("blocks-only.counting", "blocks-only.naming");
    }

    [Fact]
    public void An_assembly_with_a_factory_and_blocks_is_described_with_both()
    {
        var descriptor = Describe("PluginForPool", "pool-fixture");

        descriptor.Factory!.DisplayName.Should().Be("Pool fixture");
        descriptor.Parts.Blocks.Select(block => block.BlockTypeId).Should().BeEquivalentTo(
            "pool-fixture.echo", "pool-fixture.described-only", "pool-fixture.suspending", "pool-fixture.flaky-metadata",
            "pool-fixture.probe", "pool-fixture.outputs", "pool-fixture.throwing", "pool-fixture.parking", "pool-fixture.reveal",
            "pool-fixture.context", "pool-fixture.counting", "pool-fixture.facades");
    }

    [Fact]
    public void An_assembly_without_blocks_has_empty_parts()
    {
        var descriptor = Describe("PluginWithBareFactory", "bare-factory");

        descriptor.Parts.Blocks.Should().BeEmpty();
    }

    [Fact]
    public void Every_type_id_of_an_assembly_lists_the_assembly_s_blocks()
    {
        var first = Describe("PluginForPool", "pool-fixture").Parts.Blocks.Select(block => block.BlockTypeId);
        var second = Describe("PluginForPool", "pool-fixture-json").Parts.Blocks.Select(block => block.BlockTypeId);

        second.Should().NotBeEmpty().And.Equal(first);
    }

    [Fact]
    public void An_assembly_whose_registrations_have_no_factory_for_the_id_is_still_refused()
    {
        var refusal = Assert.Throws<PoolCallException>(() => Describe("PluginForPool", "other"));

        refusal.Code.Should().Be(PluginCallCodes.TypeNotFound);
    }
}

[Collection(PoolBlockMarksCollection.Name)]
public sealed class PluginTypeDescriberBlockFaultTests
{
    [Fact]
    public void A_block_registration_whose_constructor_throws_is_answered_factory_failed()
    {
        using var mark = new EnvironmentMark("POOL_BLOCK_REGISTRATION_MARK");

        var refusal = Assert.Throws<PoolCallException>(() => Describe());

        refusal.Code.Should().Be(PluginCallCodes.FactoryFailed);
        refusal.Message.Should().Contain("PoolBlockFlakyRegistration").And.Contain("constructing this block registration throws");
    }

    [Fact]
    public void A_block_registration_whose_factory_listing_throws_is_answered_factory_failed_naming_it()
    {
        using var mark = new EnvironmentMark("POOL_BLOCK_LISTING_MARK");

        var refusal = Assert.Throws<PoolCallException>(() => Describe());

        refusal.Code.Should().Be(PluginCallCodes.FactoryFailed);
        refusal.Message.Should().Contain("PoolBlockListingRegistration").And.Contain("listing this block registration's factories throws");
    }

    [Fact]
    public void A_block_factory_whose_metadata_throws_is_answered_factory_failed_naming_it()
    {
        using var mark = new EnvironmentMark("POOL_BLOCK_METADATA_MARK");

        var refusal = Assert.Throws<PoolCallException>(() => Describe());

        refusal.Code.Should().Be(PluginCallCodes.FactoryFailed);
        refusal.Message.Should().Contain("PoolFlakyMetadataBlockFactory").And.Contain("reading this block's description throws");
    }

    [Fact]
    public void A_describe_succeeds_again_once_the_mark_is_gone()
    {
        using (new EnvironmentMark("POOL_BLOCK_METADATA_MARK"))
        {
            Assert.Throws<PoolCallException>(() => Describe());
        }

        Describe().Parts.Blocks.Should().NotBeEmpty();
    }

    private static PluginTypeDescriptor Describe() =>
        new PluginTypeDescriber().Describe(new DescribeTypeRequest(PoolFixtureAssemblies.PathOf("PluginForPool"), "pool-fixture"));

    private sealed class EnvironmentMark : IDisposable
    {
        private readonly string name;

        public EnvironmentMark(string name)
        {
            this.name = name;
            Environment.SetEnvironmentVariable(name, "set");
        }

        public void Dispose() => Environment.SetEnvironmentVariable(name, null);
    }
}
