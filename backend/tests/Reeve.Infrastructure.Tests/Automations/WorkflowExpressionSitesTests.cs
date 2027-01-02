using AwesomeAssertions;
using Reeve.Infrastructure.Automations;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowExpressionSitesTests
{
    private const string Definition = """
        {
          "nodes": [
            { "id": "a", "configuration": { "Expression": "expr:${helper.x}", "Label": "${helper.y}", "Count": 2 } },
            { "id": "loop", "subCanvases": { "body": {
                "nodes": [ { "id": "b", "configuration": { "Value": "expr:1" } } ],
                "edges": [ { "targetNodeId": "b", "mappings": {
                    "In": { "type": "literal", "literalValue": "expr:2" },
                    "Text": { "type": "literal", "literalValue": "plain" },
                    "Wire": { "type": "direct", "sourceOutputName": "expr:3" } } } ] } } }
          ],
          "edges": [ { "targetNodeId": "a", "mappings": { "Other": { "type": "literal", "literalValue": "expr:4" } } } ]
        }
        """;

    [Fact]
    public void Every_expression_of_every_canvas_is_found_with_its_node_and_field()
    {
        var sites = WorkflowExpressionSites.Read(Definition)!.Value.Sites;

        sites.Select(site => (site.NodeId, string.Join("/", site.CanvasPath.Select(s => $"{s.NodeId}.{s.BranchName}")), site.Field, site.Text))
            .Should().BeEquivalentTo(new[]
            {
                ("a", "", "Expression", "expr:${helper.x}"),
                ("a", "", "Other", "expr:4"),
                ("b", "loop.body", "Value", "expr:1"),
                ("b", "loop.body", "In", "expr:2"),
            });
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"nodes":[],"nodes":[]}""")]
    public void A_definition_the_library_refuses_is_left_to_it(string definition)
    {
        WorkflowExpressionSites.Read(definition).Should().BeNull();
    }
}
