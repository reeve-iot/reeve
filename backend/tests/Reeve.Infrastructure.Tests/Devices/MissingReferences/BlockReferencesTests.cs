using AwesomeAssertions;
using Reeve.Infrastructure.Devices.MissingReferences;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.MissingReferences;

public sealed class BlockReferencesTests
{
    [Fact]
    public void A_helper_block_names_its_literal_helper_and_a_wired_one_names_none()
    {
        var set = Guid.NewGuid();
        var nested = Guid.NewGuid();
        var wired = Guid.NewGuid();
        var json = $$$$"""
        {"nodes":[
          {"id":"set","blockTypeId":"SetHelperValue","position":{"x":0,"y":0},"configuration":{"HelperId":"{{{{set}}}}"}},
          {"id":"loop","blockTypeId":"ForEach","position":{"x":0,"y":0},"configuration":{},"subCanvases":{"body":{"nodes":[
            {"id":"inc","blockTypeId":"IncrementHelper","position":{"x":0,"y":0},"configuration":{"HelperId":"{{{{nested}}}}"}}],"edges":[]}}},
          {"id":"wired","blockTypeId":"IncrementHelper","position":{"x":0,"y":0},"configuration":{"HelperId":"{{{{wired}}}}"}}],
         "edges":[{"id":"e","sourceNodeId":"set","targetNodeId":"wired","mappings":{"HelperId":{"type":"direct","sourceOutputName":"HelperId"}}}]}
        """;

        var read = BlockReferences.Read(json);

        read.Select(item => item.TargetId).Should().BeEquivalentTo([set, nested]);
        read.Select(item => item.Reference).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void A_scene_and_a_called_workflow_are_named_by_id_while_an_expression_and_a_wire_name_none()
    {
        var scene = Guid.NewGuid();
        var workflow = Guid.NewGuid();
        var json = $$$$"""
        {"nodes":[
          {"id":"s","blockTypeId":"ActivateScene","position":{"x":0,"y":0},"configuration":{"Scene":"{{{{scene}}}}"}},
          {"id":"loop","blockTypeId":"ForEach","position":{"x":0,"y":0},"configuration":{},"subCanvases":{"body":{"nodes":[
            {"id":"c","blockTypeId":"SubWorkflow","position":{"x":0,"y":0},"configuration":{"WorkflowId":"{{{{workflow}}}}"}}],"edges":[]}}},
          {"id":"computed","blockTypeId":"ActivateScene","position":{"x":0,"y":0},"configuration":{"Scene":"expr:input.Scene"}},
          {"id":"wired","blockTypeId":"ActivateScene","position":{"x":0,"y":0},"configuration":{"Scene":"{{{{Guid.NewGuid()}}}}"}}],
         "edges":[{"id":"e","sourceNodeId":"s","targetNodeId":"wired","mappings":{"Scene":{"type":"direct","sourceOutputName":"Scene"}}}]}
        """;

        BlockReferences.Read(json).Select(item => (item.Kind, item.TargetId)).Should()
            .BeEquivalentTo([(MissingReferenceKind.Scene, scene), (MissingReferenceKind.Workflow, workflow)]);
    }

    [Theory]
    [InlineData("ActivateScene", "Scene")]
    [InlineData("IncrementHelper", "HelperId")]
    public void A_constant_on_the_incoming_connection_counts_instead_of_the_one_in_the_block(string blockType, string field)
    {
        var onTheConnection = Guid.NewGuid();
        var json = $$$$"""
        {"nodes":[
          {"id":"first","blockTypeId":"Expression","position":{"x":0,"y":0},"configuration":{}},
          {"id":"named","blockTypeId":"{{{{blockType}}}}","position":{"x":0,"y":0},"configuration":{"{{{{field}}}}":"{{{{Guid.NewGuid()}}}}"}}],
         "edges":[{"id":"e","sourceNodeId":"first","targetNodeId":"named","mappings":{"{{{{field}}}}":{"type":"literal","literalValue":"{{{{onTheConnection}}}}"}}}]}
        """;

        BlockReferences.Read(json).Should().ContainSingle().Which.TargetId.Should().Be(onTheConnection);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{")]
    [InlineData("""{"nodes":[{"id":"x","blockTypeId":"SetHelperValue","position":{"x":0,"y":0},"configuration":{"HelperId":"not-a-guid"}}],"edges":[]}""")]
    public void Anything_else_names_nothing(string? json) => BlockReferences.Read(json).Should().BeEmpty();
}
