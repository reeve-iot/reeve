using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.Automations;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Debug;
using Xunit;
using IWorkflowDebugSessions = Reeve.Application.Workflows.IWorkflowDebugSessions;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class EngineDebugSessionsTests
{
    private readonly Guid sessionId = Guid.NewGuid();
    private readonly Guid workflowId = Guid.NewGuid();
    private readonly IWorkflowDebugSessionService service = Substitute.For<IWorkflowDebugSessionService>();
    private readonly IWorkflowDebugStarts starts = Substitute.For<IWorkflowDebugStarts>();

    [Theory]
    [InlineData(WorkflowAdmissionDecisionKind.Admitted)]
    [InlineData(WorkflowAdmissionDecisionKind.Queued)]
    public async Task A_start_that_will_run_or_waits_its_turn_is_started(WorkflowAdmissionDecisionKind kind)
    {
        Decide(new WorkflowAdmissionDecision(workflowId, kind));

        (await StartAsync()).Should().BeOfType<WorkflowDebugStart.Started>();
    }

    [Fact]
    public async Task A_start_the_run_mode_refuses_names_the_outcome_and_reason()
    {
        Decide(new WorkflowAdmissionDecision(workflowId, WorkflowAdmissionDecisionKind.Refused)
        {
            Outcome = "skipped",
            Reason = "single_mode_already_running",
        });

        (await StartAsync()).Should().Be(new WorkflowDebugStart.Refused("skipped", "single_mode_already_running"));
    }

    [Fact]
    public async Task A_start_refused_with_an_exception_rethrows_it()
    {
        var refusal = new WorkflowConcurrencyException(workflowId, "Queued", "errored", "The queue is full.");
        Decide(new WorkflowAdmissionDecision(workflowId, WorkflowAdmissionDecisionKind.Refused)
        {
            Outcome = "errored",
            Exception = refusal,
        });

        var act = StartAsync;

        (await act.Should().ThrowAsync<WorkflowConcurrencyException>()).Which.Should().BeSameAs(refusal);
    }

    [Theory]
    [InlineData(WorkflowDebugSessionCommand.Step)]
    [InlineData(WorkflowDebugSessionCommand.Resume)]
    [InlineData(WorkflowDebugSessionCommand.Kill)]
    public async Task A_command_answers_the_outcome_and_status_of_the_engine(WorkflowDebugSessionCommand command)
    {
        var actor = Guid.NewGuid();
        var refused = new WorkflowDebugCommandResult(WorkflowDebugCommandOutcome.WrongState, WorkflowDebugSessionStatus.Running);
        service.StepAsync(sessionId).Returns(refused);
        service.ResumeAsync(sessionId, actor).Returns(refused);
        service.KillAsync(sessionId, actor, "user_initiated_kill").Returns(refused);

        var answer = await Sessions().CommandAsync(sessionId, command, actor, CancellationToken.None);

        answer.Should().Be(new WorkflowDebugSessionAnswer(WorkflowDebugAnswerOutcome.WrongState, "Running"));
    }

    private IWorkflowDebugSessions Sessions() => new EngineDebugSessions(service, starts, Substitute.For<IServiceScopeFactory>());

    private Task<WorkflowDebugStart> StartAsync() => Sessions().StartAsync(
        new WorkflowDebugSessionView(
            sessionId, workflowId, null, Guid.NewGuid(), "[]", null, "Idle", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch),
        null,
        CancellationToken.None);

    private void Decide(WorkflowAdmissionDecision decision) =>
        starts.StartAsync(sessionId, workflowId, Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .Returns(decision);
}
