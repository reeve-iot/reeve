using System.Text.Json;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Contracts.Automations;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests;

public sealed class ContainerBlockMachineTests
{
    private const int HangGuardMilliseconds = 120_000;

    private static readonly GraphStep Notify = new("n", "SendNotification")
    {
        Config = new Dictionary<string, object?> { ["Title"] = "Door", ["Message"] = "Open" },
    };

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_rethrow_in_the_catch_fails_the_run_after_the_finally_ran()
    {
        var graph = MachineGraphs.Chain(MachineGraphs.TryCatch(
            "tc", MachineGraphs.Body(Notify), MachineGraphs.Body(new GraphStep("again", "Rethrow")),
            MachineGraphs.Body(new GraphStep("fin", "recording"))));

        var run = await ReeveMachineChecks.RecordAsync("rethrow", effects =>
        {
            effects.Notifications.SendNotificationAsync(
                    Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CameraNotificationMedia?>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromException(new InvalidOperationException("notification service down")));
            return ReeveMachineWorlds.Build(graph, effects);
        });

        run.Record.Outcome.Should().StartWith("failed:");
        run.Record.Steps.Should().Contain(step => step.StartsWith("attempt 1: fin|", StringComparison.Ordinal));
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task The_finally_output_replaces_the_try_output_on_a_declared_port()
    {
        var graph = JsonSerializer.Deserialize<WorkflowDefinition>(
            """
            {
              "nodes": [
                { "id": "start", "blockTypeId": "WorkflowInput" },
                { "id": "tc", "blockTypeId": "TryCatch",
                  "outputPorts": [ { "name": "value", "displayName": "Value", "type": "String", "sources": { "Try": "tryVal", "Finally": "finVal" } } ],
                  "subCanvases": {
                    "Try": {
                      "nodes": [ { "id": "tryIn", "blockTypeId": "WorkflowInput" }, { "id": "tryOut", "blockTypeId": "WorkflowOutput" } ],
                      "edges": [ { "id": "tryC", "sourceNodeId": "tryIn", "targetNodeId": "tryOut", "mappings": { "tryVal": { "type": "literal", "literalValue": "from-try" } } } ]
                    },
                    "Catch": { "nodes": [ { "id": "catchIn", "blockTypeId": "WorkflowInput" } ], "edges": [] },
                    "Finally": {
                      "nodes": [ { "id": "finIn", "blockTypeId": "WorkflowInput" }, { "id": "finOut", "blockTypeId": "WorkflowOutput" } ],
                      "edges": [ { "id": "finC", "sourceNodeId": "finIn", "targetNodeId": "finOut", "mappings": { "finVal": { "type": "literal", "literalValue": "from-finally" } } } ]
                    }
                  } },
                { "id": "n", "blockTypeId": "SendNotification", "configuration": { "Title": "Door", "Message": "expr:${previous.tc.value}" } }
              ],
              "edges": [
                { "id": "c1", "sourceNodeId": "start", "targetNodeId": "tc", "mappings": {} },
                { "id": "c2", "sourceNodeId": "tc", "targetNodeId": "n", "mappings": {} }
              ]
            }
            """, WorkflowGraphHelpers.JsonOptions)!;

        var run = await ReeveMachineChecks.RecordAsync("finally output", effects => ReeveMachineWorlds.Build(graph, effects));

        run.Record.Outcome.Should().StartWith("completed:");
        run.Effects.NotifiedMessages.Should().Equal("from-finally");
    }
}
