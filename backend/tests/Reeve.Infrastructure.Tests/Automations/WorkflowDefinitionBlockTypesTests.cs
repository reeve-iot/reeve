using AwesomeAssertions;
using Reeve.PluginAbstractions.Automations;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowDefinitionBlockTypesTests
{
    [Fact]
    public void It_names_every_block_in_the_top_level_graph()
    {
        const string json = """
            {"nodes":[{"id":"a","blockTypeId":"CSharpScript"},{"id":"b","blockTypeId":"SetDeviceState"}]}
            """;

        WorkflowDefinitionBlockTypes.Collect(json)
            .Should().BeEquivalentTo(["CSharpScript", "SetDeviceState"]);
    }

    [Fact]
    public void A_block_hidden_in_a_sub_canvas_is_still_named()
    {
        const string json = """
            {"nodes":[{"id":"outer","blockTypeId":"TryCatch","subCanvases":{
                "Try":{"nodes":[{"id":"inner","blockTypeId":"CSharpScript"}]}}}]}
            """;

        WorkflowDefinitionBlockTypes.Collect(json).Should().Contain("CSharpScript");
    }

    [Fact]
    public void One_malformed_node_does_not_hide_its_siblings()
    {
        const string json = """
            {"nodes":["not-an-object",{"id":"b","blockTypeId":"CSharpScript"}]}
            """;

        WorkflowDefinitionBlockTypes.Collect(json).Should().Contain("CSharpScript",
            "a gate that a single bad node can silence is not a gate");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{not json")]
    [InlineData("[]")]
    [InlineData("""{"nodes":{}}""")]
    public void Nothing_readable_names_nothing(string? json)
    {
        WorkflowDefinitionBlockTypes.Collect(json).Should().BeEmpty();
    }

    [Theory]
    [InlineData("""{"Nodes":[{"Id":"a","BlockTypeId":"CSharpScript"}]}""")]
    [InlineData("""{"NODES":[{"BLOCKTYPEID":"CSharpScript"}]}""")]
    [InlineData("""{"Nodes":[{"BlockTypeId":"TryCatch","SubCanvases":{"Try":{"Nodes":[{"BlockTypeId":"CSharpScript"}]}}}]}""")]
    public void A_definition_written_in_another_casing_still_names_its_blocks(string json)
    {
        WorkflowDefinitionBlockTypes.Collect(json).Should().Contain("CSharpScript");
    }

    [Fact]
    public void Ids_are_compared_the_way_the_registry_compares_them()
    {
        WorkflowDefinitionBlockTypes.Collect("""{"nodes":[{"blockTypeId":"csharpscript"}]}""")
            .Should().Contain("CSharpScript",
                "the registry keys case-insensitively, so a gate reading this set must too");
    }
}
