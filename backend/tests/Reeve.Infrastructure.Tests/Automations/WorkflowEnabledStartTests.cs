using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Tests.Workflows;
using Reeve.Infrastructure.Workflows.Reconciling;
using ReeveWorkflow.Core.Hosting;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowEnabledStartTests
{
    private readonly LoadedWorkflows _workflows = new();
    private readonly Guid _workflowId = Guid.NewGuid();
    private readonly ReeveWorkflowStartAdmission _admission;

    public WorkflowEnabledStartTests()
    {
        var scripting = Substitute.For<IWorkflowScriptingStartGate>();
        scripting.JudgeAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(ScriptBlockStart.Runs);
        var retiring = Substitute.For<IRetiringBlocksStartGate>();
        retiring.RetiringPluginReachedAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((string?)null);
        _admission = new ReeveWorkflowStartAdmission(new WorkflowEnabledGate(_workflows), scripting, retiring);
    }

    private void Stored(bool? enabled) =>
        _workflows.State = WorkflowDefinitionState.Build(
            [], enabled is { } value ? [new WorkflowEnabledRow(_workflowId, value)] : []);

    private ValueTask<WorkflowStartDecision> DecideAsync(WorkflowStartKind kind) =>
        _admission.DecideAsync(new WorkflowStartRequest(_workflowId, Guid.NewGuid(), kind), CancellationToken.None);

    [Theory]
    [InlineData(WorkflowStartKind.Manual)]
    [InlineData(WorkflowStartKind.Trigger)]
    [InlineData(WorkflowStartKind.SubWorkflow)]
    public async Task A_switched_off_workflow_is_refused_at_every_door_with_the_hosts_code(WorkflowStartKind kind)
    {
        Stored(false);

        var decision = await DecideAsync(kind);

        decision.IsAdmitted.Should().BeFalse();
        decision.Code.Should().Be("workflow-disabled");
        decision.Message.Should().Contain(_workflowId.ToString()).And.Contain("switched off");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public async Task An_enabled_workflow_or_one_with_no_stored_state_is_admitted(bool? stored)
    {
        Stored(stored);

        var decision = await DecideAsync(WorkflowStartKind.Trigger);

        decision.IsAdmitted.Should().BeTrue();
    }
}
