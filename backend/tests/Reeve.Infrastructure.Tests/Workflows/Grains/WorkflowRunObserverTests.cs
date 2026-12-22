#pragma warning disable RWMACHINE001
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Application.Automations;
using ReeveWorkflow.Machine;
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
    private readonly RecordingNotifier notifier = new();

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

    private WorkflowRunObserver Observer() => new(100, new WorkflowRunExecutionCount(metrics), metrics, notifier, logger);

    [Fact]
    public async Task The_blocks_of_a_commit_are_published_in_order_with_a_call_running_once_and_the_callee_left_out()
    {
        var committed = Committed(1) with
        {
            Events =
            [
                Started(Path("a")),
                Finished(Path("a"), WorkflowExecutionStepStatus.Succeeded, outputs: Values("out")),
                Started(Path("call")),
                new CallEntered(At, 1, Path("call"), Guid.NewGuid(), Guid.NewGuid(), 0),
                Started(MachineNodePath.Of(new("call", null), new("inner", "callee"))),
                Finished(MachineNodePath.Of(new("call", null), new("inner", "callee")), WorkflowExecutionStepStatus.Succeeded),
                Started(MachineNodePath.Of(new("loop", null), new("body", "body"))),
                Finished(Path("skipped"), WorkflowExecutionStepStatus.Skipped),
                Finished(Path("call"), WorkflowExecutionStepStatus.Failed, error: "no luck"),
            ],
        };

        var observer = Observer();

        await observer.CommittedAsync(committed, CancellationToken.None);
        await observer.Published;

        var run = $"{committed.Row.WorkflowId}/{committed.Row.ExecutionId}";
        notifier.Told.Should().Equal(
            $"started {run} a ", $"completed {run} a out", $"started {run} call ", $"started {run} body ",
            $"completed {run} skipped ", $"failed {run} call no luck");
    }

    [Fact]
    public async Task A_notifier_that_throws_is_logged_and_the_later_blocks_and_the_metrics_go_on()
    {
        notifier.Fault = new InvalidOperationException("hub gone");
        var committed = Committed(1) with { Events = [Started(Path("a")), Started(Path("b"))] };

        var observer = Observer();

        await observer.CommittedAsync(committed, CancellationToken.None);
        await observer.Published;

        notifier.Told.Should().HaveCount(2);
        metrics.Received(1).RunStartedExecuting();
        logger.Entries.Should().HaveCount(2).And.OnlyContain(entry => entry.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task A_commit_does_not_wait_for_the_notifier_and_the_blocks_arrive_in_order()
    {
        var gate = new TaskCompletionSource();
        notifier.Gate = gate.Task;
        var observer = Observer();
        var first = Committed(1) with { Events = [Started(Path("a")), Finished(Path("a"), WorkflowExecutionStepStatus.Succeeded)] };
        var second = first with { Events = [Started(Path("b"))] };
        using var cancelled = new CancellationTokenSource();

        var committing = observer.CommittedAsync(first, cancelled.Token);
        var next = observer.CommittedAsync(second, cancelled.Token);
        await cancelled.CancelAsync();

        committing.IsCompletedSuccessfully.Should().BeTrue();
        next.IsCompletedSuccessfully.Should().BeTrue();
        notifier.Told.Should().ContainSingle();
        gate.SetResult();
        await observer.Published;
        notifier.Told.Select(told => told.Split(' ')[0] + " " + told.Split(' ')[2]).Should().Equal("started a", "completed a", "started b");
    }

    [Theory]
    [InlineData(WorkflowExecutionStatus.Cancelled, "Workflow execution was cancelled.")]
    [InlineData(WorkflowExecutionStatus.TimedOut, "Workflow execution timed out after 30 seconds.")]
    public async Task A_run_ending_over_an_open_block_fails_it_with_the_run_s_ending_and_no_other_block(
        WorkflowExecutionStatus status, string message)
    {
        var observer = Observer();
        var running = Committed(1) with
        {
            Events = [Started(Path("a")), Finished(Path("a"), WorkflowExecutionStepStatus.Succeeded), Started(Path("w"))],
        };
        var ended = running with { Events = [new RunFinished(At, 1, status, message, null, null, false, null)] };

        await observer.CommittedAsync(running, CancellationToken.None);
        await observer.CommittedAsync(ended, CancellationToken.None);
        await observer.CommittedAsync(ended, CancellationToken.None);
        await observer.Published;

        var run = $"{running.Row.WorkflowId}/{running.Row.ExecutionId}";
        notifier.Told.Skip(3).Should().Equal($"failed {run} w {message}");
    }

    [Fact]
    public async Task A_commit_that_finishes_the_run_without_events_fails_the_open_blocks_even_when_telling_of_one_fails()
    {
        var observer = Observer();
        var running = Committed(1) with { Events = [Started(Path("loop")), Started(Path("body"))] };
        var finished = Committed(1) with { Events = [] };
        var ended = running with
        {
            Events = [],
            Row = finished.Row with
            {
                ExecutionId = running.Row.ExecutionId,
                WorkflowId = running.Row.WorkflowId,
                State = MachineRunState.Finished,
                Outcome = MachineRunOutcome.Failed,
                GrantedAt = At,
                FinishedAt = At.AddSeconds(3),
            },
        };
        await observer.CommittedAsync(running, CancellationToken.None);
        await observer.Published;
        notifier.Fault = new InvalidOperationException("hub gone");

        await observer.CommittedAsync(ended, CancellationToken.None);
        await observer.Published;

        var run = $"{running.Row.WorkflowId}/{running.Row.ExecutionId}";
        notifier.Told.Skip(2).Should().BeEquivalentTo(
            $"failed {run} loop Workflow execution failed.", $"failed {run} body Workflow execution failed.");
    }

    private static readonly DateTimeOffset At = DateTimeOffset.UnixEpoch;

    private static MachineNodePath Path(string id) => MachineNodePath.Of(id);

    private static NodeStarted Started(MachineNodePath node) => new(At, 1, node, "probe", "Probe", 0, false);

    private static NodeFinished Finished(
        MachineNodePath node, WorkflowExecutionStepStatus status, IReadOnlyDictionary<string, JsonElement>? outputs = null, string? error = null) =>
        new(At, 1, node, "probe", status, At, At, 5, null, outputs, error is null ? null : new MachineNodeError(error, null, "{}"));

    private static Dictionary<string, JsonElement> Values(string name) => new() { [name] = JsonSerializer.SerializeToElement(1) };

    private sealed class RecordingNotifier : IWorkflowExecutionNotifier
    {
        public List<string> Told { get; } = [];

        public Exception? Fault { get; set; }

        public Task Gate { get; set; } = Task.CompletedTask;

        public Task NotifyNodeStartedAsync(Guid workflowId, Guid executionId, string nodeId, IReadOnlyDictionary<string, object?> inputs, CancellationToken cancellationToken = default) =>
            Tell($"started {workflowId}/{executionId} {nodeId} {string.Join(',', inputs.Keys)}");

        public Task NotifyNodeCompletedAsync(Guid workflowId, Guid executionId, string nodeId, IReadOnlyDictionary<string, object?> inputs, IReadOnlyDictionary<string, object?> outputs, long durationMs, CancellationToken cancellationToken = default) =>
            Tell($"completed {workflowId}/{executionId} {nodeId} {string.Join(',', outputs.Keys)}");

        public Task NotifyNodeFailedAsync(Guid workflowId, Guid executionId, string nodeId, IReadOnlyDictionary<string, object?> inputs, string error, long durationMs, CancellationToken cancellationToken = default) =>
            Tell($"failed {workflowId}/{executionId} {nodeId} {error}");

        private Task Tell(string told)
        {
            Told.Add(told);
            return Fault is { } fault ? Task.FromException(fault) : Gate;
        }
    }

    private static MachineRunCommitted Committed(
        int bytes, MachineRunState state = MachineRunState.Running, MachineRunOutcome? outcome = null) => new(
        new MachineRunRow(
            Guid.NewGuid(), Guid.NewGuid(), state, null, outcome, 1, 0, 1, Guid.NewGuid(), null,
            WorkflowStartKind.Manual, WorkflowTraceMode.Full, true, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch,
            outcome is null ? null : DateTimeOffset.UnixEpoch.AddSeconds(90)),
        [], bytes, false);
}
