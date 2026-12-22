#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Workflows.Grains;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Kernel;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workflows.Grains;

public sealed class WorkflowRunObserverTests
{
    private readonly RecordingLogger logger = new();
    private readonly IWorkflowRunMetrics metrics = Substitute.For<IWorkflowRunMetrics>();

    [Fact]
    public async Task A_running_commit_counts_the_run_and_a_parked_one_stops_counting_it()
    {
        var observer = Observer();

        await observer.CommittedAsync(Committed(1), CancellationToken.None);
        await observer.CommittedAsync(Committed(1), CancellationToken.None);
        await observer.CommittedAsync(Committed(1, MachineRunState.Parked), CancellationToken.None);

        metrics.Received(1).RunStartedExecuting();
        metrics.Received(1).RunStoppedExecuting();
        metrics.DidNotReceiveWithAnyArgs().RunFinished(default!, default);
    }

    [Theory]
    [InlineData(MachineRunOutcome.Completed, "succeeded")]
    [InlineData(MachineRunOutcome.Failed, "failed")]
    [InlineData(MachineRunOutcome.Cancelled, "cancelled")]
    [InlineData(MachineRunOutcome.TimedOut, "timed_out")]
    public async Task A_finishing_commit_records_the_end_with_the_time_since_the_grant(MachineRunOutcome outcome, string status)
    {
        var observer = Observer();

        await observer.CommittedAsync(Committed(1, MachineRunState.Finished, outcome), CancellationToken.None);

        metrics.Received(1).RunFinished(status, 90);
        metrics.DidNotReceive().RunStoppedExecuting();
    }

    [Fact]
    public async Task An_image_above_the_threshold_is_warned_about_once_for_the_activation()
    {
        var observer = Observer();
        var committed = Committed(101);

        await observer.CommittedAsync(committed, CancellationToken.None);
        await observer.CommittedAsync(Committed(500), CancellationToken.None);

        var warning = logger.Entries.Should().ContainSingle().Subject;
        warning.Level.Should().Be(LogLevel.Warning);
        warning.Message.Should().Contain("101").And.Contain("100").And.Contain(committed.Row.ExecutionId.ToString())
            .And.Contain(committed.Row.WorkflowId.ToString()).And.Contain(WorkflowRunObserver.WarningSetting);
    }

    [Fact]
    public async Task An_image_at_the_threshold_is_not_warned_about_and_the_workflow_is_remembered()
    {
        var observer = Observer();
        var committed = Committed(100);

        await observer.CommittedAsync(committed, CancellationToken.None);

        logger.Entries.Should().BeEmpty();
        observer.WorkflowId.Should().Be(committed.Row.WorkflowId);
    }

    private WorkflowRunObserver Observer() => new(100, new WorkflowRunExecutionCount(metrics), metrics, logger);

    private static MachineRunCommitted Committed(
        int bytes, MachineRunState state = MachineRunState.Running, MachineRunOutcome? outcome = null) => new(
        new MachineRunRow(
            Guid.NewGuid(), Guid.NewGuid(), state, null, outcome, 1, 0, 1, Guid.NewGuid(), null,
            WorkflowStartKind.Manual, WorkflowTraceMode.Full, true, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch,
            outcome is null ? null : DateTimeOffset.UnixEpoch.AddSeconds(90)),
        [], bytes, false);
}
