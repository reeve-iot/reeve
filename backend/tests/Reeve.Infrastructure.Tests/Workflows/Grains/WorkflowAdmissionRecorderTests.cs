#pragma warning disable RWMACHINE001

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Workflows.Grains;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Kernel;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workflows.Grains;

public sealed class WorkflowAdmissionRecorderTests
{
    private static readonly Guid WorkflowId = Guid.NewGuid();

    private readonly IServiceScopeFactory scopes = Substitute.For<IServiceScopeFactory>();
    private readonly IWorkflowMetrics metrics = Substitute.For<IWorkflowMetrics>();
    private readonly WorkflowAdmissionRecorder recorder;

    public WorkflowAdmissionRecorderTests() =>
        recorder = new WorkflowAdmissionRecorder(scopes, metrics, NullLogger<WorkflowAdmissionRecorder>.Instance);

    [Fact]
    public async Task A_queued_and_a_restart_pending_run_are_counted_without_reading_the_workflow()
    {
        await recorder.RecordAsync(WorkflowId, Actions(
            new MachineWorkflowAudit.Queued(Row()),
            new MachineWorkflowAudit.RestartPending(Row(), [Guid.NewGuid()])));

        metrics.Received(1).RecordSupersession(WorkflowId, "Queued", "queued");
        metrics.Received(1).RecordSupersession(WorkflowId, "Restart", "restarted");
        scopes.DidNotReceive().CreateScope();
    }

    [Fact]
    public async Task A_count_that_fails_does_not_stop_the_next_one()
    {
        metrics.When(m => m.RecordSupersession(WorkflowId, "Queued", "queued"))
            .Do(_ => throw new InvalidOperationException("the meter failed"));

        await recorder.RecordAsync(WorkflowId, Actions(
            new MachineWorkflowAudit.Queued(Row()),
            new MachineWorkflowAudit.RestartPending(Row(), [])));

        metrics.Received(1).RecordSupersession(WorkflowId, "Restart", "restarted");
    }

    [Fact]
    public async Task A_start_that_stood_aside_is_counted_when_the_workflow_cannot_be_read()
    {
        await recorder.RecordAsync(WorkflowId, Actions(new MachineWorkflowAudit.StoodAside(Row(), "a reason")));

        metrics.Received(1).RecordSupersession(WorkflowId, "Restart", "skipped");
    }

    [Theory]
    [InlineData(MachineRunState.Admitted, 0)]
    [InlineData(MachineRunState.Queued, 0)]
    [InlineData(MachineRunState.RestartPending, 1)]
    public async Task A_granted_run_is_counted_as_started_when_the_workflow_cannot_be_read(
        MachineRunState from, int restarts)
    {
        await recorder.RecordAsync(WorkflowId, Actions(new MachineWorkflowAudit.Granted(Row(), from)));

        metrics.Received(1).RecordExecutionStarted();
        metrics.Received(restarts).RecordSupersession(WorkflowId, "Restart", "started");
        metrics.Received(restarts).RecordSupersession(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>());
    }

    [Fact]
    public async Task A_start_count_that_fails_does_not_stop_the_counts_after_it()
    {
        metrics.When(m => m.RecordExecutionStarted())
            .Do(_ => throw new InvalidOperationException("the meter failed"));

        await recorder.RecordAsync(WorkflowId, Actions(
            new MachineWorkflowAudit.Granted(Row(), MachineRunState.RestartPending),
            new MachineWorkflowAudit.Queued(Row())));

        metrics.Received(1).RecordSupersession(WorkflowId, "Restart", "started");
        metrics.Received(1).RecordSupersession(WorkflowId, "Queued", "queued");
    }

    private static MachineWorkflowActions Actions(params MachineWorkflowAudit[] audit) => new([], [], audit, true);

    private static MachineRunRow Row() => new(
        Guid.NewGuid(), WorkflowId, MachineRunState.Queued, null, null, 1, 0, 1,
        Guid.NewGuid(), null, WorkflowStartKind.Manual, WorkflowTraceMode.Full, true,
        DateTimeOffset.UnixEpoch, null, null);
}
