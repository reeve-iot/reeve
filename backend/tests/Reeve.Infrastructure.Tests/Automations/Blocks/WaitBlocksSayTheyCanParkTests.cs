using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Editor;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations.Blocks;

public sealed class WaitBlocksSayTheyCanParkTests
{
    private const string ContainerTypeId = "plugin.container";

    [Theory]
    [InlineData("WaitForTrigger")]
    [InlineData("WaitTemplate")]
    public void A_wait_inside_a_container_that_does_more_than_drive_it_is_refused_at_the_save(string blockTypeId)
    {
        var definition = $$"""
            {
              "nodes": [
                { "id": "start", "blockTypeId": "WorkflowInput" },
                { "id": "box", "blockTypeId": "{{ContainerTypeId}}",
                  "subCanvases": {
                    "Body": { "nodes": [ { "id": "waiter", "blockTypeId": "{{blockTypeId}}" } ], "edges": [] }
                  }
                }
              ],
              "edges": [ { "id": "e1", "sourceNodeId": "start", "targetNodeId": "box" } ]
            }
            """;

        var refusing = () => WorkflowDefinitionAdmission.EnsureWaitsCanBeParked(SeededWorkflow.WellFormed(definition), Blocks());

        refusing.Should().Throw<InvalidWorkflowDefinitionException>()
            .WithMessage("*waiter*", "the author is told which block cannot sit where they put it");
    }

    [Theory]
    [InlineData("WaitForTrigger")]
    [InlineData("WaitTemplate")]
    public void The_same_wait_on_the_root_canvas_is_saved(string blockTypeId)
    {
        var definition = $$"""
            {
              "nodes": [
                { "id": "start", "blockTypeId": "WorkflowInput" },
                { "id": "waiter", "blockTypeId": "{{blockTypeId}}" }
              ],
              "edges": [ { "id": "e1", "sourceNodeId": "start", "targetNodeId": "waiter" } ]
            }
            """;

        var saving = () => WorkflowDefinitionAdmission.EnsureWaitsCanBeParked(SeededWorkflow.WellFormed(definition), Blocks());

        saving.Should().NotThrow();
    }

    private static WorkflowBlockRegistry Blocks()
    {
        var container = Substitute.For<IWorkflowBlockFactory>();
        container.BlockTypeId.Returns(ContainerTypeId);
        container.SubCanvasNames.Returns(["Body"]);
        container.OnlyDrivesItsSubCanvases.Returns(false);

        return new WorkflowBlockRegistry(
            [new WaitForTriggerBlockFactory(TimeProvider.System), new WaitTemplateBlockFactory(TimeProvider.System), container], [], true);
    }
}
