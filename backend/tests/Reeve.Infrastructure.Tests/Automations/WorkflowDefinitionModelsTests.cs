using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Automations;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowDefinitionModelsTests
{
    private static readonly JsonSerializerOptions Opts = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    [Fact]
    public void OutputPorts_with_per_branch_sources_round_trip()
    {
        const string json = """
        {
          "nodes": [{
            "id": "ifelse-1",
            "blockTypeId": "IfElse",
            "outputPorts": [{
              "name": "setpoint",
              "displayName": "Setpoint",
              "type": "Number",
              "sources": { "Then": "warmTemp", "Else": "coolTemp" }
            }]
          }]
        }
        """;

        var def = JsonSerializer.Deserialize<WorkflowDefinition>(json, Opts)!;

        var node = def.Nodes.Single();
        node.OutputPorts.Should().NotBeNull();
        var port = node.OutputPorts!.Single();
        port.Name.Should().Be("setpoint");
        port.DisplayName.Should().Be("Setpoint");
        port.Type.Should().Be("Number");
        port.Sources.Should().NotBeNull();
        port.Sources!["Then"].Should().Be("warmTemp");
        port.Sources!["Else"].Should().Be("coolTemp");
    }

    [Fact]
    public void OutputPorts_absent_deserializes_to_null()
    {
        const string json = """{ "nodes": [{ "id": "n1", "blockTypeId": "IfElse" }] }""";
        var def = JsonSerializer.Deserialize<WorkflowDefinition>(json, Opts)!;
        def.Nodes.Single().OutputPorts.Should().BeNull();
    }
}
