using AwesomeAssertions;
using Reeve.Infrastructure.Workflows.Reconciling;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workflows.Reconciling;

public sealed class WorkflowDefinitionStateTests
{
    [Fact]
    public void A_workflow_is_found_by_its_id_and_an_unknown_one_is_not()
    {
        var row = LoadedWorkflows.Row(Guid.NewGuid());

        var state = WorkflowDefinitionState.Build([row], []);

        state.Find(row.Id).Should().Be(row);
        state.Find(Guid.NewGuid()).Should().BeNull();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(null, true)]
    public void A_workflow_is_enabled_unless_it_is_stored_as_switched_off(bool? stored, bool enabled)
    {
        var workflowId = Guid.NewGuid();

        var state = WorkflowDefinitionState.Build(
            [LoadedWorkflows.Row(workflowId)], stored is { } value ? [new WorkflowEnabledRow(workflowId, value)] : []);

        state.IsEnabled(workflowId).Should().Be(enabled);
    }
}
