#pragma warning disable RWMACHINE001

using AwesomeAssertions;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.Workflows.Starts;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Kernel;

namespace Reeve.Infrastructure.Tests.Workflows.Starts;

public sealed class ManualWorkflowRunsTests
{
    private readonly IWorkflowCalls calls = Substitute.For<IWorkflowCalls>();
    private readonly IHostApplicationLifetime host = Substitute.For<IHostApplicationLifetime>();
    private readonly Guid workflowId = Guid.NewGuid();
    private readonly Guid runId = Guid.NewGuid();

    [Fact]
    public async Task A_completed_run_answers_its_outputs_to_a_call_that_cancels_the_run()
    {
        WorkflowCall? made = null;
        calls.CallAsync(Arg.Do<WorkflowCall>(call => made = call), Arg.Any<CancellationToken>())
            .Returns(new WorkflowCallResult.Completed(runId, new Dictionary<string, object?> { ["x"] = 1 }));

        var outputs = await RunAsync();

        outputs.Should().ContainKey("x");
        made!.CancelsRun.Should().BeTrue();
    }

    [Fact]
    public async Task The_wait_of_a_call_ends_with_the_stop_of_the_host()
    {
        using var stopping = new CancellationTokenSource();
        host.ApplicationStopping.Returns(stopping.Token);
        WorkflowCall? made = null;
        calls.CallAsync(Arg.Do<WorkflowCall>(call => made = call), Arg.Any<CancellationToken>())
            .Returns(new WorkflowCallResult.Parked(runId));

        await RunAsync();

        made!.HostStopping.Should().Be(stopping.Token);
    }

    [Fact]
    public async Task A_run_that_did_not_complete_answers_no_outputs()
    {
        WorkflowCallResult[] results =
        [
            new WorkflowCallResult.Failed(runId, new MachineFailure("code", null, "it broke", null, null, null)),
            new WorkflowCallResult.TimedOut(runId, 5),
            new WorkflowCallResult.Parked(runId),
            new WorkflowCallResult.NotStarted("dropped", "fire_dedup"),
        ];
        foreach (var result in results)
        {
            calls.CallAsync(Arg.Any<WorkflowCall>(), Arg.Any<CancellationToken>()).Returns(result);

            (await RunAsync()).Should().BeEmpty();
        }
    }

    [Fact]
    public async Task A_cancelled_run_throws()
    {
        calls.CallAsync(Arg.Any<WorkflowCall>(), Arg.Any<CancellationToken>())
            .Returns(new WorkflowCallResult.Cancelled(runId));

        var run = RunAsync;

        await run.Should().ThrowAsync<WorkflowRunCancelledException>();
    }

    [Fact]
    public async Task A_workflow_with_nothing_to_run_is_invalid_input()
    {
        calls.CallAsync(Arg.Any<WorkflowCall>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new ReeveWorkflow.Core.Execution.WorkflowStartRefusedException(
                workflowId, MachineKernelRules.RunEndsAtStart, "no blocks to run"));

        var run = RunAsync;

        await run.Should().ThrowAsync<WorkflowValidationException>();
    }

    private Task<IReadOnlyDictionary<string, object?>> RunAsync() =>
        new ManualWorkflowRuns(calls, host).RunAsync(
            new ManualWorkflowRun(workflowId, new Dictionary<string, object?>(), true), CancellationToken.None);
}
