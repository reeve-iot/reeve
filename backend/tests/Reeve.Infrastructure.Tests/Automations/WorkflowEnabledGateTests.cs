using AwesomeAssertions;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Tests.Workflows;
using Reeve.Infrastructure.Workflows.Reconciling;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowEnabledGateTests
{
    private readonly LoadedWorkflows workflows = new();
    private readonly Guid workflowId = Guid.NewGuid();

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(null, true)]
    public async Task The_answer_follows_the_state_this_replica_holds_now(bool? stored, bool enabled)
    {
        var gate = new WorkflowEnabledGate(workflows);
        workflows.State = WorkflowDefinitionState.Build(
            [], stored is { } value ? [new WorkflowEnabledRow(workflowId, value)] : []);

        (await gate.IsEnabledAsync(workflowId, CancellationToken.None)).Should().Be(enabled);
    }

    [Fact]
    public async Task A_replica_that_has_not_loaded_the_workflows_does_not_answer()
    {
        var gate = new WorkflowEnabledGate(workflows);

        var act = () => gate.IsEnabledAsync(workflowId, CancellationToken.None);

        await act.Should().ThrowAsync<ConfigurationNotLoadedException>();
    }
}
