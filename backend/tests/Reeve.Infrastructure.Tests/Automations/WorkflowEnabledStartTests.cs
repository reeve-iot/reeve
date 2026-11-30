using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Infrastructure.Automations;
using ReeveWorkflow.Core.Hosting;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowEnabledStartTests
{
    private readonly IWorkflowEnabledStates _states = Substitute.For<IWorkflowEnabledStates>();
    private readonly Guid _workflowId = Guid.NewGuid();
    private readonly ReeveWorkflowStartAdmission _admission;

    public WorkflowEnabledStartTests()
    {
        var scopes = new ServiceCollection().AddScoped(_ => _states).BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>();
        var scripting = Substitute.For<IWorkflowScriptingStartGate>();
        scripting.HoldsSwitchedOffBlockAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(false);
        var retiring = Substitute.For<IRetiringBlocksStartGate>();
        retiring.RetiringPluginReachedAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((string?)null);
        _admission = new ReeveWorkflowStartAdmission(new WorkflowEnabledGate(scopes, NullLogger<WorkflowEnabledGate>.Instance), scripting, retiring);
    }

    private void Stored(bool? enabled) =>
        _states.FindAsync(_workflowId, Arg.Any<CancellationToken>()).Returns(enabled);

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

    [Fact]
    public async Task A_workflow_whose_state_cannot_be_read_is_admitted_because_an_unreadable_state_must_not_silence_a_home()
    {
        _states.FindAsync(_workflowId, Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("db down"));

        var decision = await DecideAsync(WorkflowStartKind.Manual);

        decision.IsAdmitted.Should().BeTrue();
    }
}
