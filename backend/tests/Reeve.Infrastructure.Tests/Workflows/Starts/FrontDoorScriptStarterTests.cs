#pragma warning disable RWMACHINE001

using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.Automations.Scripting;
using Reeve.Infrastructure.Workflows.Starts;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine;
using WorkflowStartAnswer = Reeve.Infrastructure.Automations.WorkflowStartAnswer;

namespace Reeve.Infrastructure.Tests.Workflows.Starts;

public sealed class FrontDoorScriptStarterTests
{
    private readonly IWorkflowCalls calls = Substitute.For<IWorkflowCalls>();
    private readonly ILogger logger = Substitute.For<ILogger>();
    private readonly Guid workflowId = Guid.NewGuid();
    private readonly Guid runId = Guid.NewGuid();
    private readonly FrontDoorScriptStarter starter;

    public FrontDoorScriptStarterTests() => starter = new FrontDoorScriptStarter(calls);

    [Fact]
    public async Task The_call_carries_the_inputs_the_parent_and_the_chain_and_leaves_the_run_going_on_cancel()
    {
        var parent = Guid.NewGuid();
        WorkflowCall? made = null;
        calls.CallAsync(Arg.Do<WorkflowCall>(call => made = call), Arg.Any<CancellationToken>())
            .Returns(new WorkflowCallResult.Completed(runId, new Dictionary<string, object?> { ["x"] = 1 }));

        var answer = await starter.StartAsync(
            new ScriptWorkflowStart(workflowId, new Dictionary<string, object?> { ["in"] = 2 }, parent, [parent, workflowId]),
            logger,
            CancellationToken.None);

        answer.Should().BeOfType<WorkflowStartAnswer.Returned>().Which.Outputs.Should().ContainKey("x");
        made!.CancelsRun.Should().BeFalse();
        made.Command.ParentExecutionId.Should().Be(parent);
        made.Command.StartChain.Should().Equal(parent, workflowId);
        made.Command.Arguments.Should().ContainKey("in");
    }

    [Fact]
    public async Task A_parked_run_answers_parked()
    {
        Answer(new WorkflowCallResult.Parked(runId));

        (await StartAsync()).Should().Be(new WorkflowStartAnswer.Parked(runId));
    }

    [Fact]
    public async Task A_start_that_was_not_admitted_is_refused_and_said_once_for_the_same_verdict()
    {
        Answer(new WorkflowCallResult.NotStarted("skipped", "restart_stood_aside"));

        var first = await StartAsync();
        await StartAsync();

        first.Should().BeOfType<WorkflowStartAnswer.Refused>().Which.Refusal.Exception.Message
            .Should().Contain("skipped").And.Contain("restart_stood_aside");
        logger.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(ILogger.Log)).Should().Be(1);
    }

    [Fact]
    public async Task A_run_that_was_gone_before_it_started_is_a_refusal()
    {
        calls.CallAsync(Arg.Any<WorkflowCall>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(WorkflowStartUnansweredException.RunGone(workflowId, runId));

        (await StartAsync()).Should().BeOfType<WorkflowStartAnswer.Refused>()
            .Which.Refusal.Reason.Should().Be(WorkflowStartRefusalReason.NotAdmitted);
    }

    [Fact]
    public async Task A_start_the_host_refuses_keeps_its_reason()
    {
        calls.CallAsync(Arg.Any<WorkflowCall>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new WorkflowNotFoundException(workflowId));

        (await StartAsync()).Should().BeOfType<WorkflowStartAnswer.Refused>()
            .Which.Refusal.Reason.Should().Be(WorkflowStartRefusalReason.WorkflowNotFound);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_call_without_a_known_end_reaches_the_script_as_a_plain_invalid_operation(bool lost)
    {
        Exception thrown = lost
            ? new WorkflowOutcomeLostException(workflowId, runId, null)
            : WorkflowStartUnansweredException.AdmitFailed(workflowId, runId, new TimeoutException());
        calls.CallAsync(Arg.Any<WorkflowCall>(), Arg.Any<CancellationToken>()).ThrowsAsync(thrown);

        var start = StartAsync;

        (await start.Should().ThrowExactlyAsync<InvalidOperationException>()).Which.Message.Should().Be(thrown.Message);
    }

    [Fact]
    public async Task A_failed_run_throws_the_failure_of_its_node()
    {
        Answer(new WorkflowCallResult.Failed(runId, new MachineFailure("code", null, "it broke", "n1", "Probe", null)));

        var start = StartAsync;

        var thrown = (await start.Should().ThrowAsync<WorkflowNodeExecutionException>()).Which;
        thrown.NodeId.Should().Be("n1");
        thrown.BlockTypeId.Should().Be("Probe");
    }

    [Fact]
    public async Task A_timed_out_run_and_a_cancelled_run_throw_their_own_exceptions()
    {
        var start = StartAsync;

        Answer(new WorkflowCallResult.TimedOut(runId, 5));
        await start.Should().ThrowAsync<WorkflowRunTimedOutException>();
        Answer(new WorkflowCallResult.Cancelled(runId));
        await start.Should().ThrowAsync<WorkflowRunCancelledException>();
    }

    private void Answer(WorkflowCallResult result) =>
        calls.CallAsync(Arg.Any<WorkflowCall>(), Arg.Any<CancellationToken>()).Returns(result);

    private Task<WorkflowStartAnswer> StartAsync() =>
        starter.StartAsync(
            new ScriptWorkflowStart(workflowId, null, Guid.NewGuid(), [workflowId]), logger, CancellationToken.None);
}
