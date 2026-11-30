using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading.Channels;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Automations.Seams;
using ReeveWorkflow.Core.Hosting;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Infrastructure.Tests.Plugins;
using Xunit;
using ClusterChannels = Reeve.Application.Abstractions.ClusterChannels;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Infrastructure.Tests.Automations;

internal static class TestDomainMetrics
{
    public static DomainMetrics Create() => new(new NoOpMeterFactory());

    public static TestWorkflowMetrics CreateWorkflowMetrics() => new(Create());

    private sealed class NoOpMeterFactory : IMeterFactory
    {
        private readonly List<Meter> meters = [];

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options.Name, options.Version);
            meters.Add(meter);
            return meter;
        }

        public void Dispose()
        {
            foreach (var meter in meters)
                meter.Dispose();
        }
    }
}

internal sealed class TestWorkflowMetrics(DomainMetrics inner) : IWorkflowMetrics, IDisposable
{
    private readonly ReeveWorkflowMetrics seam = new(inner);

    public void RecordExecutionStarted() => seam.RecordExecutionStarted();

    public void RecordExecutionCompleted(string status, double durationSeconds, string? triggerType = null)
        => seam.RecordExecutionCompleted(status, durationSeconds, triggerType);

    public void RecordNodeError(string blockType, string policy, bool caught, string exceptionType)
        => seam.RecordNodeError(blockType, policy, caught, exceptionType);

    public void RecordSupersession(Guid workflowId, string mode, string outcome)
        => seam.RecordSupersession(workflowId, mode, outcome);

    public void RecordDebugSession(string outcome) => seam.RecordDebugSession(outcome);

    public void RecordDebugPauseDuration(double durationSeconds) => seam.RecordDebugPauseDuration(durationSeconds);

    public void RecordSuspensionStarted(string kind) => seam.RecordSuspensionStarted(kind);

    public void RecordSuspensionResolved(string kind, string outcome, double durationSeconds)
        => seam.RecordSuspensionResolved(kind, outcome, durationSeconds);

    public void Dispose() => inner.Dispose();
}

public sealed class WorkflowRunCoordinatorSingleModeTests : IDisposable
{
    private readonly TestWorkflowMetrics _metrics;

    public WorkflowRunCoordinatorSingleModeTests()
    {
        _metrics = TestDomainMetrics.CreateWorkflowMetrics();
    }

    [Fact]
    public async Task AcquireAsync_Single_first_run_succeeds()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Single, 1, 0, WorkflowOverflowBehavior.Drop,
            _metrics);

        var decision = await coordinator.AcquireAsync(CancellationToken.None);

        decision.Should().NotBeNull();
        decision.Lease.Should().NotBeNull();
        decision.Outcome.Should().Be(WorkflowAdmissionOutcomes.Started);
        decision.Reason.Should().BeNull();
    }

    [Fact]
    public async Task AcquireAsync_Single_second_run_skipped()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Single, 1, 0, WorkflowOverflowBehavior.Drop,
            _metrics);

        var first = await coordinator.AcquireAsync(CancellationToken.None);
        first.Lease.Should().NotBeNull();

        var second = await coordinator.AcquireAsync(CancellationToken.None);

        second.Lease.Should().BeNull();
        second.Outcome.Should().Be(WorkflowAdmissionOutcomes.Skipped);
        second.Reason.Should().Be("single_mode_already_running");
    }

    [Fact]
    public async Task AcquireAsync_Single_after_release_permits_new_run()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Single, 1, 0, WorkflowOverflowBehavior.Drop,
            _metrics);

        var first = await coordinator.AcquireAsync(CancellationToken.None);
        first.Lease!.Dispose();

        var second = await coordinator.AcquireAsync(CancellationToken.None);

        second.Lease.Should().NotBeNull();
        second.Outcome.Should().Be(WorkflowAdmissionOutcomes.Started);
    }

    [Fact]
    public async Task AcquireAsync_Single_respects_cancellation_token()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Single, 1, 0, WorkflowOverflowBehavior.Drop,
            _metrics);

        var first = await coordinator.AcquireAsync(CancellationToken.None);
        first.Lease.Should().NotBeNull();

        var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => coordinator.AcquireAsync(cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    public void Dispose()
    {
        _metrics?.Dispose();
    }
}

public sealed class WorkflowRunCoordinatorRestartModeTests
{
    private readonly TestWorkflowMetrics _metrics;

    public WorkflowRunCoordinatorRestartModeTests()
    {
        _metrics = TestDomainMetrics.CreateWorkflowMetrics();
    }

    [Fact]
    public async Task AcquireAsync_Restart_first_run_succeeds()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Restart, 1, 0, WorkflowOverflowBehavior.Drop,
            _metrics);

        var decision = await coordinator.AcquireAsync(CancellationToken.None);

        decision.Lease.Should().NotBeNull();
        decision.Outcome.Should().Be(WorkflowAdmissionOutcomes.Started);
        decision.Reason.Should().BeNull();
    }

    [Fact]
    public async Task AcquireAsync_Restart_signals_cancellation_of_existing_run()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Restart, 1, 0, WorkflowOverflowBehavior.Drop,
            _metrics);

        var first = await coordinator.AcquireAsync(CancellationToken.None);
        first.Lease.Should().NotBeNull();
        var firstCts = first.Lease!.RunCancellationSource;

        var secondAcquireTask = coordinator.AcquireAsync(CancellationToken.None);

        await Spin.UntilAsync(() => firstCts.IsCancellationRequested);

        secondAcquireTask.IsCompleted.Should().BeFalse("second acquisition must block until the first lease is disposed");

        first.Lease!.Dispose();

        var second = await secondAcquireTask;
        second.Lease.Should().NotBeNull();
        second.Outcome.Should().Be(WorkflowAdmissionOutcomes.Restarted);
    }

    [Fact]
    public async Task AcquireAsync_Restart_waits_for_cancelled_run_to_release()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Restart, 1, 0, WorkflowOverflowBehavior.Drop,
            _metrics);

        var first = await coordinator.AcquireAsync(CancellationToken.None);
        var firstLease = first.Lease!;

        var secondAcquireTask = coordinator.AcquireAsync(CancellationToken.None);

        secondAcquireTask.IsCompleted.Should().BeFalse();

        firstLease.Dispose();

        var second = await secondAcquireTask;
        second.Lease.Should().NotBeNull();
        second.Outcome.Should().Be(WorkflowAdmissionOutcomes.Restarted);
    }

    [Fact]
    public async Task AcquireAsync_Restart_multiple_cancellations()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Restart, 1, 0, WorkflowOverflowBehavior.Drop,
            _metrics);

        var first = await coordinator.AcquireAsync(CancellationToken.None);
        first.Lease.Should().NotBeNull();

        var secondTask = coordinator.AcquireAsync(CancellationToken.None);
        first.Lease!.Dispose();
        var second = await secondTask;
        second.Lease.Should().NotBeNull();
        second.Outcome.Should().Be(WorkflowAdmissionOutcomes.Restarted);

        var thirdTask = coordinator.AcquireAsync(CancellationToken.None);
        second.Lease!.Dispose();
        var third = await thirdTask;

        third.Lease.Should().NotBeNull();
        third.Outcome.Should().Be(WorkflowAdmissionOutcomes.Restarted);
    }

    [Fact]
    public async Task AcquireAsync_Restart_pending_restart_does_not_cancel_pending_acquirer()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Restart, 1, 0, WorkflowOverflowBehavior.Drop,
            _metrics);

        var aDecision = await coordinator.AcquireAsync(CancellationToken.None);
        aDecision.Lease.Should().NotBeNull();
        var aCts = aDecision.Lease!.RunCancellationSource;

        var bTask = coordinator.AcquireAsync(CancellationToken.None);

        await Spin.UntilAsync(() => aCts.IsCancellationRequested);

        bTask.IsCompleted.Should().BeFalse("B must still be parked on the semaphore — A has not released yet");

        coordinator.ActiveRunCount.Should().Be(1, "B is parked on the semaphore and is not yet in _activeRuns");

        var cTask = coordinator.AcquireAsync(CancellationToken.None);

        cTask.IsCompleted.Should().BeFalse("C must still be parked on the semaphore — A has not released yet");

        aDecision.Lease!.Dispose();

        var bDecision = await bTask;
        bDecision.Lease.Should().BeNull("B was overtaken by C while it was parked");
        bDecision.Outcome.Should().Be(WorkflowAdmissionOutcomes.Skipped);
        bDecision.Reason.Should().Be("restart_mode_superseded_by_a_newer_trigger");
        bTask.IsFaulted.Should().BeFalse("standing aside is an answer, not a fault");
        bTask.IsCanceled.Should().BeFalse("B's caller token is never signalled by the newer trigger");

        var cDecision = await cTask;
        cDecision.Lease.Should().NotBeNull("the newest trigger is the one that takes the permit");
        cDecision.Outcome.Should().Be(WorkflowAdmissionOutcomes.Restarted);

        cDecision.Lease!.Dispose();
    }
}

public sealed class WorkflowRunCoordinatorQueuedModeTests
{
    private readonly TestWorkflowMetrics _metrics;

    public WorkflowRunCoordinatorQueuedModeTests()
    {
        _metrics = TestDomainMetrics.CreateWorkflowMetrics();
    }

    [Fact]
    public async Task AcquireAsync_Queued_first_run_starts_immediately()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Queued, 1, 2, WorkflowOverflowBehavior.Drop,
            _metrics);

        var decision = await coordinator.AcquireAsync(CancellationToken.None);

        decision.Lease.Should().NotBeNull();
        decision.Outcome.Should().Be(WorkflowAdmissionOutcomes.Started);
    }

    [Fact]
    public async Task AcquireAsync_Queued_second_run_queued_then_runs_after_release()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Queued, 1, 2, WorkflowOverflowBehavior.Drop,
            _metrics);

        var first = await coordinator.AcquireAsync(CancellationToken.None);
        first.Lease.Should().NotBeNull();

        var secondTask = coordinator.AcquireAsync(CancellationToken.None);

        await Spin.UntilAsync(() => coordinator.QueueDepth >= 1);
        secondTask.IsCompleted.Should().BeFalse("queued acquisition must wait for an available permit");

        first.Lease!.Dispose();

        var second = await secondTask;
        second.Lease.Should().NotBeNull();
        second.Outcome.Should().Be(WorkflowAdmissionOutcomes.Queued);
    }

    [Fact]
    public async Task AcquireAsync_Queued_exceeds_maxqueued_drops()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Queued, 1, 2, WorkflowOverflowBehavior.Drop,
            _metrics);

        var first = await coordinator.AcquireAsync(CancellationToken.None);
        first.Lease.Should().NotBeNull();

        var secondTask = coordinator.AcquireAsync(CancellationToken.None);
        var thirdTask = coordinator.AcquireAsync(CancellationToken.None);

        await Spin.UntilAsync(() => coordinator.QueueDepth >= 2);

        var fourth = await coordinator.AcquireAsync(CancellationToken.None);
        fourth.Lease.Should().BeNull();
        fourth.Outcome.Should().Be(WorkflowAdmissionOutcomes.Dropped);

        first.Lease!.Dispose();
        var second = await secondTask;
        second.Lease!.Dispose();
        var third = await thirdTask;
        third.Lease!.Dispose();
    }

    [Fact]
    public async Task AcquireAsync_Queued_overflow_behavior_error_throws()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Queued, 1, 1, WorkflowOverflowBehavior.Error,
            _metrics);

        var first = await coordinator.AcquireAsync(CancellationToken.None);
        first.Lease.Should().NotBeNull();

        var secondTask = coordinator.AcquireAsync(CancellationToken.None);

        await Spin.UntilAsync(() => coordinator.QueueDepth >= 1);

        await Assert.ThrowsAsync<WorkflowConcurrencyException>(
            () => coordinator.AcquireAsync(CancellationToken.None));

        first.Lease!.Dispose();
        var second = await secondTask;
        second.Lease!.Dispose();
    }

    [Fact]
    public async Task AcquireAsync_Queued_queued_run_progresses_after_first_release()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Queued, 1, 2, WorkflowOverflowBehavior.Drop,
            _metrics);

        var first = await coordinator.AcquireAsync(CancellationToken.None);
        first.Lease.Should().NotBeNull();

        var secondTask = coordinator.AcquireAsync(CancellationToken.None);

        await Spin.UntilAsync(() => coordinator.QueueDepth >= 1);
        secondTask.IsCompleted.Should().BeFalse();

        first.Lease!.Dispose();

        var second = await secondTask;
        second.Lease.Should().NotBeNull();
        second.Outcome.Should().Be(WorkflowAdmissionOutcomes.Queued);

        coordinator.QueueDepth.Should().BeLessThanOrEqualTo(1);

        second.Lease!.Dispose();
    }

    [Fact]
    public async Task AcquireAsync_Queued_with_maxqueued_zero_everything_drops()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Queued, 1, 0, WorkflowOverflowBehavior.Drop,
            _metrics);

        var first = await coordinator.AcquireAsync(CancellationToken.None);
        first.Lease.Should().NotBeNull();

        var second = await coordinator.AcquireAsync(CancellationToken.None);
        second.Lease.Should().BeNull();
        second.Outcome.Should().Be(WorkflowAdmissionOutcomes.Dropped);
    }

    [Fact]
    public async Task Reconfigure_Queued_grows_channel_capacity_and_serves_existing_waiters()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Queued, 1, 2, WorkflowOverflowBehavior.Drop,
            _metrics);

        var active = await coordinator.AcquireAsync(CancellationToken.None);
        active.Lease.Should().NotBeNull();

        var waiterA = coordinator.AcquireAsync(CancellationToken.None);
        var waiterB = coordinator.AcquireAsync(CancellationToken.None);

        await Spin.UntilAsync(() => coordinator.QueueDepth >= 2);

        var overflowBefore = await coordinator.AcquireAsync(CancellationToken.None);
        overflowBefore.Lease.Should().BeNull();
        overflowBefore.Outcome.Should().Be(WorkflowAdmissionOutcomes.Dropped);

        coordinator.Reconfigure(WorkflowMode.Queued, 1, 5, WorkflowOverflowBehavior.Drop);

        coordinator.QueueDepth.Should().Be(2);

        var waiterC = coordinator.AcquireAsync(CancellationToken.None);
        var waiterD = coordinator.AcquireAsync(CancellationToken.None);
        var waiterE = coordinator.AcquireAsync(CancellationToken.None);

        await Spin.UntilAsync(() => coordinator.QueueDepth >= 5);

        var overflowAfter = await coordinator.AcquireAsync(CancellationToken.None);
        overflowAfter.Lease.Should().BeNull();
        overflowAfter.Outcome.Should().Be(WorkflowAdmissionOutcomes.Dropped);

        active.Lease!.Dispose();
        var leaseA = (await waiterA).Lease;
        leaseA.Should().NotBeNull();
        leaseA!.Dispose();

        var leaseB = (await waiterB).Lease;
        leaseB.Should().NotBeNull();
        leaseB!.Dispose();

        var leaseC = (await waiterC).Lease;
        leaseC.Should().NotBeNull();
        leaseC!.Dispose();

        var leaseD = (await waiterD).Lease;
        leaseD.Should().NotBeNull();
        leaseD!.Dispose();

        var leaseE = (await waiterE).Lease;
        leaseE.Should().NotBeNull();
        leaseE!.Dispose();

        coordinator.QueueDepth.Should().Be(0);
        var fresh = await coordinator.AcquireAsync(CancellationToken.None);
        fresh.Lease.Should().NotBeNull();
        fresh.Outcome.Should().Be(WorkflowAdmissionOutcomes.Started);
        fresh.Lease!.Dispose();
    }

    [Fact]
    public async Task Reconfigure_Queued_same_capacity_keeps_existing_channel()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Queued, 1, 3, WorkflowOverflowBehavior.Drop,
            _metrics);

        var active = await coordinator.AcquireAsync(CancellationToken.None);
        active.Lease.Should().NotBeNull();

        var waiterA = coordinator.AcquireAsync(CancellationToken.None);
        var waiterB = coordinator.AcquireAsync(CancellationToken.None);

        await Spin.UntilAsync(() => coordinator.QueueDepth >= 2);

        coordinator.Reconfigure(WorkflowMode.Queued, 1, 3, WorkflowOverflowBehavior.Drop);
        coordinator.QueueDepth.Should().Be(2);

        active.Lease!.Dispose();
        (await waiterA).Lease!.Dispose();
        (await waiterB).Lease!.Dispose();
    }
}

public sealed class WorkflowRunCoordinatorParallelModeTests
{
    private readonly TestWorkflowMetrics _metrics;

    public WorkflowRunCoordinatorParallelModeTests()
    {
        _metrics = TestDomainMetrics.CreateWorkflowMetrics();
    }

    [Fact]
    public async Task AcquireAsync_Parallel_up_to_max_concurrent_runs()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Parallel, 3, 0, WorkflowOverflowBehavior.Drop,
            _metrics);

        var first = await coordinator.AcquireAsync(CancellationToken.None);
        var second = await coordinator.AcquireAsync(CancellationToken.None);
        var third = await coordinator.AcquireAsync(CancellationToken.None);

        first.Lease.Should().NotBeNull();
        first.Outcome.Should().Be(WorkflowAdmissionOutcomes.Started);

        second.Lease.Should().NotBeNull();
        second.Outcome.Should().Be(WorkflowAdmissionOutcomes.Started);

        third.Lease.Should().NotBeNull();
        third.Outcome.Should().Be(WorkflowAdmissionOutcomes.Started);
    }

    [Fact]
    public async Task AcquireAsync_Parallel_exceeds_max_drops()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Parallel, 2, 0, WorkflowOverflowBehavior.Drop,
            _metrics);

        var first = await coordinator.AcquireAsync(CancellationToken.None);
        var second = await coordinator.AcquireAsync(CancellationToken.None);
        var third = await coordinator.AcquireAsync(CancellationToken.None);

        third.Lease.Should().BeNull();
        third.Outcome.Should().Be(WorkflowAdmissionOutcomes.Dropped);
    }

    [Fact]
    public async Task AcquireAsync_Parallel_overflow_behavior_error_throws()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Parallel, 1, 0, WorkflowOverflowBehavior.Error,
            _metrics);

        var first = await coordinator.AcquireAsync(CancellationToken.None);

        await Assert.ThrowsAsync<WorkflowConcurrencyException>(
            () => coordinator.AcquireAsync(CancellationToken.None));
    }

    [Fact]
    public async Task AcquireAsync_Parallel_permits_released_on_dispose()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Parallel, 2, 0, WorkflowOverflowBehavior.Drop,
            _metrics);

        var first = await coordinator.AcquireAsync(CancellationToken.None);
        var second = await coordinator.AcquireAsync(CancellationToken.None);
        var third = await coordinator.AcquireAsync(CancellationToken.None);

        third.Lease.Should().BeNull();

        first.Lease!.Dispose();

        var fourth = await coordinator.AcquireAsync(CancellationToken.None);
        fourth.Lease.Should().NotBeNull();
        fourth.Outcome.Should().Be(WorkflowAdmissionOutcomes.Started);
    }
}

public sealed class WorkflowRunCoordinatorNonFunctionalTests
{
    private readonly TestWorkflowMetrics _metrics;

    public WorkflowRunCoordinatorNonFunctionalTests()
    {
        _metrics = TestDomainMetrics.CreateWorkflowMetrics();
    }

    [Fact]
    public async Task Dispose_releases_all_resources()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Queued, 1, 5, WorkflowOverflowBehavior.Drop,
            _metrics);

        var lease = await coordinator.AcquireAsync(CancellationToken.None);
        lease.Lease.Should().NotBeNull();

        coordinator.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => coordinator.AcquireAsync(CancellationToken.None));
    }

    [Fact]
    public async Task AcquireAsync_semaphore_released_on_exception()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Parallel, 1, 0, WorkflowOverflowBehavior.Drop,
            _metrics);

        var first = await coordinator.AcquireAsync(CancellationToken.None);
        first.Lease.Should().NotBeNull();

        var cts = new CancellationTokenSource();
        cts.CancelAfter(10);

        try
        {
            var _ = await coordinator.AcquireAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
        }

        first.Lease!.Dispose();

        var second = await coordinator.AcquireAsync(CancellationToken.None);
        second.Lease.Should().NotBeNull();
    }

    [Fact]
    public async Task Lease_dispose_idempotent()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Single, 1, 0, WorkflowOverflowBehavior.Drop,
            _metrics);

        var decision = await coordinator.AcquireAsync(CancellationToken.None);
        var lease = decision.Lease!;

        lease.Dispose();
        lease.Dispose();

        var second = await coordinator.AcquireAsync(CancellationToken.None);
        second.Lease.Should().NotBeNull();
    }

    [Fact]
    public async Task ActiveRunCount_tracks_current_leases()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Parallel, 3, 0, WorkflowOverflowBehavior.Drop,
            _metrics);

        coordinator.ActiveRunCount.Should().Be(0);

        var first = await coordinator.AcquireAsync(CancellationToken.None);
        coordinator.ActiveRunCount.Should().Be(1);

        var second = await coordinator.AcquireAsync(CancellationToken.None);
        coordinator.ActiveRunCount.Should().Be(2);

        first.Lease!.Dispose();
        coordinator.ActiveRunCount.Should().Be(1);

        second.Lease!.Dispose();
        coordinator.ActiveRunCount.Should().Be(0);
    }

    [Fact]
    public async Task Reconfigure_mode_change_applies_to_new_acquisitions()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Single, 1, 0, WorkflowOverflowBehavior.Drop,
            _metrics);

        var first = await coordinator.AcquireAsync(CancellationToken.None);
        var second = await coordinator.AcquireAsync(CancellationToken.None);

        second.Lease.Should().BeNull();

        coordinator.Reconfigure(WorkflowMode.Parallel, 3, 0, WorkflowOverflowBehavior.Drop);

        if (first.Lease != null)
        {
            first.Lease.Dispose();
        }

        var third = await coordinator.AcquireAsync(CancellationToken.None);
        var fourth = await coordinator.AcquireAsync(CancellationToken.None);

        third.Lease.Should().NotBeNull();
        fourth.Lease.Should().NotBeNull();
    }
}

public sealed class WorkflowRunCoordinatorCrossReplicaBudgetTests : IDisposable
{
    private readonly TestWorkflowMetrics _metrics = TestDomainMetrics.CreateWorkflowMetrics();

    private sealed class FakeClusterLockProvider : IWorkflowRunLockProvider
    {
        private readonly HashSet<string> _held = new();
        private readonly object _gate = new();
        private readonly TaskCompletionSource _firstContended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _contended;

        public Task FirstContended => _firstContended.Task;

        public Action<int>? OnContended { get; set; }

        public Task<IWorkflowRunLock?> TryAcquireAsync(string lockKey, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                if (_held.Add(lockKey))
                    return Task.FromResult<IWorkflowRunLock?>(new Handle(this, lockKey));
            }

            _firstContended.TrySetResult();
            OnContended?.Invoke(Interlocked.Increment(ref _contended));
            return Task.FromResult<IWorkflowRunLock?>(null);
        }

        private void Release(string lockKey)
        {
            lock (_gate) { _held.Remove(lockKey); }
        }

        public bool IsHeld(string lockKey)
        {
            lock (_gate) { return _held.Contains(lockKey); }
        }

        private sealed class Handle(FakeClusterLockProvider owner, string lockKey) : IWorkflowRunLock
        {
            private int _disposed;
            public Task<bool> IsValidAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
            public ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                    owner.Release(lockKey);
                return ValueTask.CompletedTask;
            }
        }
    }

    [Fact]
    public async Task Single_mode_is_capped_cluster_wide_across_two_replicas()
    {
        var workflowId = Guid.NewGuid();
        var lockProvider = new FakeClusterLockProvider();

        var replicaA = new WorkflowRunCoordinator(
            workflowId, WorkflowMode.Single, 1, 0, WorkflowOverflowBehavior.Drop,
            _metrics, logger: null, lockProvider: lockProvider);
        var replicaB = new WorkflowRunCoordinator(
            workflowId, WorkflowMode.Single, 1, 0, WorkflowOverflowBehavior.Drop,
            _metrics, logger: null, lockProvider: lockProvider);

        var onA = await replicaA.AcquireAsync(CancellationToken.None);
        onA.Lease.Should().NotBeNull("the first replica acquires both its local permit and the cluster slot");
        onA.Outcome.Should().Be(WorkflowAdmissionOutcomes.Started);

        var onB = await replicaB.AcquireAsync(CancellationToken.None);
        onB.Lease.Should().BeNull(
            "Single must not run a second time on another replica while the cluster slot is held");
        onB.Outcome.Should().Be(WorkflowAdmissionOutcomes.Skipped);
        onB.Reason.Should().Be("single_mode_already_running_on_another_replica");

        replicaB.ActiveRunCount.Should().Be(0, "the cross-replica skip must release the local permit it briefly took");

        var lockKey = $"WorkflowRunBudget_{workflowId:N}";
        await onA.Lease!.DisposeAsync();
        lockProvider.IsHeld(lockKey).Should().BeFalse(
            "DisposeAsync must release the cluster run-budget lock deterministically before returning — no poll needed");

        var onBAfter = await replicaB.AcquireAsync(CancellationToken.None);
        onBAfter.Lease.Should().NotBeNull("once the cluster slot frees, the other replica may run");
        onBAfter.Outcome.Should().Be(WorkflowAdmissionOutcomes.Started);

        await onBAfter.Lease!.DisposeAsync();
        replicaA.Dispose();
        replicaB.Dispose();
    }

    private sealed class SlowReleaseClusterLockProvider : IWorkflowRunLockProvider
    {
        private readonly HashSet<string> _held = new();
        private readonly object _gate = new();
        private readonly TaskCompletionSource _unlockStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _unlockLands = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task UnlockStarted => _unlockStarted.Task;

        public void LandUnlock() => _unlockLands.TrySetResult();

        public Task<IWorkflowRunLock?> TryAcquireAsync(string lockKey, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                if (!_held.Add(lockKey))
                    return Task.FromResult<IWorkflowRunLock?>(null);
                return Task.FromResult<IWorkflowRunLock?>(new Handle(this, lockKey));
            }
        }

        private async Task ReleaseAsync(string lockKey)
        {
            _unlockStarted.TrySetResult();
            await _unlockLands.Task.ConfigureAwait(false);
            lock (_gate) { _held.Remove(lockKey); }
        }

        public bool IsHeld(string lockKey)
        {
            lock (_gate) { return _held.Contains(lockKey); }
        }

        private sealed class Handle(SlowReleaseClusterLockProvider owner, string lockKey) : IWorkflowRunLock
        {
            private int _disposed;
            public Task<bool> IsValidAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
            public async ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                    await owner.ReleaseAsync(lockKey).ConfigureAwait(false);
            }
        }
    }

    [Fact]
    public async Task Single_back_to_back_same_replica_after_DisposeAsync_re_acquires_without_phantom_contention()
    {
        var workflowId = Guid.NewGuid();
        var lockProvider = new SlowReleaseClusterLockProvider();
        var lockKey = $"WorkflowRunBudget_{workflowId:N}";

        var replica = new WorkflowRunCoordinator(
            workflowId, WorkflowMode.Single, 1, 0, WorkflowOverflowBehavior.Drop,
            _metrics, logger: null, lockProvider: lockProvider);

        var first = await replica.AcquireAsync(CancellationToken.None);
        first.Lease.Should().NotBeNull("the first Single run takes the cluster slot");

        var disposing = first.Lease!.DisposeAsync().AsTask();
        await lockProvider.UnlockStarted.WaitAsync(TimeSpan.FromSeconds(10));
        disposing.IsCompleted.Should().BeFalse("DisposeAsync must wait for the cluster unlock rather than fire and forget");
        lockProvider.LandUnlock();
        await disposing.WaitAsync(TimeSpan.FromSeconds(10));
        lockProvider.IsHeld(lockKey).Should().BeFalse(
            "DisposeAsync must not return until the cluster unlock has landed");

        var second = await replica.AcquireAsync(CancellationToken.None);
        second.Lease.Should().NotBeNull(
            "a back-to-back same-replica Single run must not be lost to an in-flight unlock");
        second.Outcome.Should().Be(WorkflowAdmissionOutcomes.Started);
        second.Reason.Should().BeNull();

        await second.Lease!.DisposeAsync();
        replica.Dispose();
    }

    [Fact]
    public async Task Restart_budget_acquire_retries_within_bound_and_starts_once_peer_releases()
    {
        var workflowId = Guid.NewGuid();
        var lockProvider = new FakeClusterLockProvider();
        var lockKey = $"WorkflowRunBudget_{workflowId:N}";

        var replicaA = new WorkflowRunCoordinator(
            workflowId, WorkflowMode.Restart, 1, 0, WorkflowOverflowBehavior.Drop,
            _metrics, logger: null, lockProvider: lockProvider);
        var onA = await replicaA.AcquireAsync(CancellationToken.None);
        onA.Lease.Should().NotBeNull("replica A takes the cluster budget for its in-flight run");
        lockProvider.IsHeld(lockKey).Should().BeTrue();

        var replicaB = new WorkflowRunCoordinator(
            workflowId, WorkflowMode.Restart, 1, 0, WorkflowOverflowBehavior.Drop,
            _metrics, logger: null, lockProvider: lockProvider);

        var releaseTask = Task.Run(async () =>
        {
            await lockProvider.FirstContended.WaitAsync(TimeSpan.FromSeconds(10));
            await onA.Lease!.DisposeAsync();
        });

        var onB = await replicaB.AcquireAsync(CancellationToken.None);
        await releaseTask;

        onB.Lease.Should().NotBeNull(
            "the bounded retry must let the new Restart run start once the peer releases the budget — not Skip and lose the trigger");
        onB.Reason.Should().NotBe("restart_mode_already_running_on_another_replica");
        lockProvider.IsHeld(lockKey).Should().BeTrue("replica B now holds the cluster budget for its run");

        await onB.Lease!.DisposeAsync();
        replicaA.Dispose();
        replicaB.Dispose();
    }

    [Fact]
    public async Task Restart_budget_waits_for_the_peer_until_its_own_caller_gives_up()
    {
        var workflowId = Guid.NewGuid();
        var lockProvider = new FakeClusterLockProvider();

        var replicaA = new WorkflowRunCoordinator(
            workflowId, WorkflowMode.Restart, 1, 0, WorkflowOverflowBehavior.Drop,
            _metrics, logger: null, lockProvider: lockProvider);
        var onA = await replicaA.AcquireAsync(CancellationToken.None);
        onA.Lease.Should().NotBeNull();

        var replicaB = new WorkflowRunCoordinator(
            workflowId, WorkflowMode.Restart, 1, 0, WorkflowOverflowBehavior.Drop,
            _metrics, logger: null, lockProvider: lockProvider);

        using var givesUp = new CancellationTokenSource();
        lockProvider.OnContended = refusals => { if (refusals >= 2) givesUp.Cancel(); };
        var onB = async () => await replicaB.AcquireAsync(givesUp.Token);

        await onB.Should().ThrowAsync<OperationCanceledException>(
            "a Restart trigger waits for the budget until its own caller gives up");
        onA.Lease!.Token.IsCancellationRequested.Should().BeFalse(
            "a trigger that never ran supersedes nobody");
        lockProvider.IsHeld($"WorkflowRunBudget_{workflowId:N}").Should().BeTrue("the peer still holds the budget");

        onA.Lease!.Dispose();
        replicaA.Dispose();
        replicaB.Dispose();
    }

    [Fact]
    public async Task Single_mode_without_lock_provider_is_per_replica_only()
    {
        var workflowId = Guid.NewGuid();

        var replicaA = new WorkflowRunCoordinator(
            workflowId, WorkflowMode.Single, 1, 0, WorkflowOverflowBehavior.Drop, _metrics);
        var replicaB = new WorkflowRunCoordinator(
            workflowId, WorkflowMode.Single, 1, 0, WorkflowOverflowBehavior.Drop, _metrics);

        var onA = await replicaA.AcquireAsync(CancellationToken.None);
        var onB = await replicaB.AcquireAsync(CancellationToken.None);

        onA.Lease.Should().NotBeNull();
        onB.Lease.Should().NotBeNull(
            "without a shared lock provider each replica's in-process semaphore is independent");

        onA.Lease!.Dispose();
        onB.Lease!.Dispose();
        replicaA.Dispose();
        replicaB.Dispose();
    }

    public void Dispose() => _metrics?.Dispose();
}

public sealed class WorkflowRunCoordinatorClusterNPermitTests : IDisposable
{
    private readonly TestWorkflowMetrics _metrics = TestDomainMetrics.CreateWorkflowMetrics();

    private sealed class FakeSlotGate : IWorkflowRunSlotGate
    {
        private readonly Dictionary<Guid, HashSet<string>> _held = new();
        private readonly object _gate = new();

        public Func<Exception?>? OnAcquire { get; set; }

        private int _forceRejectNext;
        public void ForceRejectNextAcquire() => Interlocked.Exchange(ref _forceRejectNext, 1);

        public int HeldCount(Guid workflowId)
        {
            lock (_gate) { return _held.TryGetValue(workflowId, out var s) ? s.Count : 0; }
        }

        public Task<bool> TryAcquireAsync(Guid workflowId, string slotToken, int maxConcurrent, CancellationToken ct)
        {
            var ex = OnAcquire?.Invoke();
            if (ex != null)
                return Task.FromException<bool>(ex);

            ct.ThrowIfCancellationRequested();

            if (Interlocked.Exchange(ref _forceRejectNext, 0) == 1)
                return Task.FromResult(false);

            lock (_gate)
            {
                if (!_held.TryGetValue(workflowId, out var set))
                {
                    set = new HashSet<string>();
                    _held[workflowId] = set;
                }
                if (set.Count >= maxConcurrent)
                    return Task.FromResult(false);
                set.Add(slotToken);
                return Task.FromResult(true);
            }
        }

        public Task ReleaseAsync(Guid workflowId, string slotToken)
        {
            lock (_gate)
            {
                if (_held.TryGetValue(workflowId, out var set))
                    set.Remove(slotToken);
            }
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Parallel_cap_is_enforced_cluster_wide_via_slot_gate()
    {
        var workflowId = Guid.NewGuid();
        var gate = new FakeSlotGate();

        var replicaA = new WorkflowRunCoordinator(
            workflowId, WorkflowMode.Parallel, maxConcurrentRuns: 2, maxQueuedRuns: 0,
            WorkflowOverflowBehavior.Drop, _metrics, logger: null,
            slotGate: gate, isMultiReplica: true);
        var replicaB = new WorkflowRunCoordinator(
            workflowId, WorkflowMode.Parallel, maxConcurrentRuns: 2, maxQueuedRuns: 0,
            WorkflowOverflowBehavior.Drop, _metrics, logger: null,
            slotGate: gate, isMultiReplica: true);

        var d1 = await replicaA.AcquireAsync(CancellationToken.None);
        var d2 = await replicaB.AcquireAsync(CancellationToken.None);
        var d3 = await replicaA.AcquireAsync(CancellationToken.None);
        var d4 = await replicaB.AcquireAsync(CancellationToken.None);

        var all = new[] { d1, d2, d3, d4 };
        all.Count(d => d.Lease != null).Should().Be(2,
            "the cluster-wide held-slot semaphore must admit exactly MaxConcurrentRuns (2) across BOTH replicas");
        all.Count(d => d.Lease == null).Should().Be(2,
            "the other 2 of the 4 acquisitions must be rejected cluster-wide");
        all.Where(d => d.Lease == null)
            .Should().NotBeEmpty().And.OnlyContain(d => d.Outcome == WorkflowAdmissionOutcomes.Dropped,
                "Parallel-mode cluster overflow follows the configured OverflowBehavior (Drop)");
        gate.HeldCount(workflowId).Should().Be(2, "exactly two execution slots are held cluster-wide");

        replicaA.ActiveRunCount.Should().BeLessThanOrEqualTo(2);
        replicaB.ActiveRunCount.Should().BeLessThanOrEqualTo(2);

        var started = all.First(d => d.Lease != null);
        started.Lease!.Dispose();
        await WaitForHeldCountAsync(gate, workflowId, 1);

        var afterRelease = await replicaA.AcquireAsync(CancellationToken.None);
        afterRelease.Lease.Should().NotBeNull(
            "once an in-flight run completes and releases its slot, a new run is admitted into the freed budget");
        afterRelease.Outcome.Should().Be(WorkflowAdmissionOutcomes.Started);
        gate.HeldCount(workflowId).Should().Be(2);

        afterRelease.Lease!.Dispose();
        foreach (var d in all.Where(d => d.Lease != null && d != started))
            d.Lease!.Dispose();
        replicaA.Dispose();
        replicaB.Dispose();
    }

    [Fact]
    public async Task Suspended_run_releases_its_slot_so_a_new_run_admits()
    {
        var workflowId = Guid.NewGuid();
        var gate = new FakeSlotGate();

        var replica = new WorkflowRunCoordinator(
            workflowId, WorkflowMode.Parallel, maxConcurrentRuns: 1, maxQueuedRuns: 0,
            WorkflowOverflowBehavior.Drop, _metrics, logger: null,
            slotGate: gate, isMultiReplica: true);

        var first = await replica.AcquireAsync(CancellationToken.None);
        first.Lease.Should().NotBeNull("the first run takes the only cluster slot");
        gate.HeldCount(workflowId).Should().Be(1);

        first.Lease!.Dispose();
        await WaitForHeldCountAsync(gate, workflowId, 0);
        gate.HeldCount(workflowId).Should().Be(0,
            "a released-permit run must release its cluster slot — it occupies no execution slot while suspended/done");

        var second = await replica.AcquireAsync(CancellationToken.None);
        second.Lease.Should().NotBeNull(
            "after the slot is released a new run admits — no phantom occupancy from the prior run");
        second.Outcome.Should().Be(WorkflowAdmissionOutcomes.Started);

        second.Lease!.Dispose();
        replica.Dispose();
    }

    [Fact]
    public async Task Queued_promotion_consults_slot_gate_and_does_not_run_when_cluster_is_full()
    {
        var workflowId = Guid.NewGuid();
        var gate = new FakeSlotGate();

        var replica = new WorkflowRunCoordinator(
            workflowId, WorkflowMode.Queued, maxConcurrentRuns: 1, maxQueuedRuns: 2,
            WorkflowOverflowBehavior.Drop, _metrics, logger: null,
            slotGate: gate, isMultiReplica: true);

        var active = await replica.AcquireAsync(CancellationToken.None);
        active.Lease.Should().NotBeNull();
        gate.HeldCount(workflowId).Should().Be(1);

        var waiterTask = replica.AcquireAsync(CancellationToken.None);
        await Spin.UntilAsync(() => replica.QueueDepth >= 1);

        gate.ForceRejectNextAcquire();

        active.Lease!.Dispose();

        var waiter = await waiterTask;
        waiter.Lease.Should().BeNull(
            "the promoted waiter must be gated by the cluster slot set — it must NOT run when the cluster is full");
        waiter.Outcome.Should().Be(WorkflowAdmissionOutcomes.Dropped,
            "a promotion that cannot take a cluster slot applies the configured overflow (Drop), not an un-gated run");

        var afterFree = await replica.AcquireAsync(CancellationToken.None);
        afterFree.Lease.Should().NotBeNull(
            "the rejected promotion must release its local permit so a subsequent admit can take it");

        afterFree.Lease!.Dispose();
        replica.Dispose();
    }

    [Fact]
    public async Task Permit_is_not_leaked_when_admission_is_cancelled()
    {
        var workflowId = Guid.NewGuid();
        var threwOnce = false;
        var gate = new FakeSlotGate
        {
            OnAcquire = () =>
            {
                if (threwOnce) return null;
                threwOnce = true;
                return new OperationCanceledException("admission cancelled");
            }
        };

        var replica = new WorkflowRunCoordinator(
            workflowId, WorkflowMode.Parallel, maxConcurrentRuns: 1, maxQueuedRuns: 0,
            WorkflowOverflowBehavior.Drop, _metrics, logger: null,
            slotGate: gate, isMultiReplica: true);

        var act = () => replica.AcquireAsync(CancellationToken.None);
        await act.Should().ThrowAsync<OperationCanceledException>();

        replica.ActiveRunCount.Should().Be(0, "the cancelled admission must not have created a lease");

        var second = await replica.AcquireAsync(CancellationToken.None);
        second.Lease.Should().NotBeNull(
            "the in-process permit must be returned on a cancelled admission so the next run can take it");
        second.Outcome.Should().Be(WorkflowAdmissionOutcomes.Started);

        second.Lease!.Dispose();
        replica.Dispose();
    }

    [Fact]
    public async Task Single_replica_bypasses_the_slot_gate()
    {
        var workflowId = Guid.NewGuid();
        var gate = new FakeSlotGate();

        var replicaA = new WorkflowRunCoordinator(
            workflowId, WorkflowMode.Parallel, maxConcurrentRuns: 1, maxQueuedRuns: 0,
            WorkflowOverflowBehavior.Drop, _metrics, logger: null,
            slotGate: gate, isMultiReplica: false);
        var replicaB = new WorkflowRunCoordinator(
            workflowId, WorkflowMode.Parallel, maxConcurrentRuns: 1, maxQueuedRuns: 0,
            WorkflowOverflowBehavior.Drop, _metrics, logger: null,
            slotGate: gate, isMultiReplica: false);

        var onA = await replicaA.AcquireAsync(CancellationToken.None);
        var onB = await replicaB.AcquireAsync(CancellationToken.None);

        onA.Lease.Should().NotBeNull("single-replica: each coordinator admits up to its local max");
        onB.Lease.Should().NotBeNull(
            "the slot gate must be bypassed on single-replica, so the second coordinator's local permit alone admits");
        gate.HeldCount(workflowId).Should().Be(0, "the slot gate must not be consulted when single-replica");

        onA.Lease!.Dispose();
        onB.Lease!.Dispose();
        replicaA.Dispose();
        replicaB.Dispose();
    }

    private static Task WaitForHeldCountAsync(FakeSlotGate gate, Guid workflowId, int expected) =>
        Spin.UntilAsync(() => gate.HeldCount(workflowId) == expected);

    private sealed class RecordingClusterSignal : IWorkflowClusterSignal
    {
        public List<(string Channel, Guid Id, string? Payload)> Published { get; } = [];

        public Task PublishAsync(
            string channel, Guid id, string? payload = null, CancellationToken cancellationToken = default)
        {
            Published.Add((channel, id, payload));
            return Task.CompletedTask;
        }

        public IDisposable Subscribe(string channel, Func<Guid, string?, CancellationToken, Task> handler) =>
            new NoSubscription();

        private sealed class NoSubscription : IDisposable
        {
            public void Dispose() { }
        }
    }

    [Fact]
    public async Task Restart_supersession_publishes_a_cross_replica_cancel()
    {
        var workflowId = Guid.NewGuid();
        var bus = new RecordingClusterSignal();

        var coordinator = new WorkflowRunCoordinator(
            workflowId, WorkflowMode.Restart, 1, 0, WorkflowOverflowBehavior.Drop, _metrics,
            logger: null, lockProvider: null,
            clusterSignal: bus,
            restartChannel: ClusterChannels.WorkflowRestartCancel);

        var first = await coordinator.AcquireAsync(CancellationToken.None);
        first.Lease.Should().NotBeNull();

        var secondTask = coordinator.AcquireAsync(CancellationToken.None);
        first.Lease!.Dispose();
        var second = await secondTask;
        second.Lease.Should().NotBeNull();

        bus.Published.Should().Contain(p => p.Channel == ClusterChannels.WorkflowRestartCancel);
        var published = bus.Published
            .Last(p => p.Channel == ClusterChannels.WorkflowRestartCancel);
        published.Id.Should().Be(workflowId, "the channel is keyed by the workflow whose runs are superseded");
        long.TryParse(published.Payload, out var generation).Should().BeTrue(
            "a cancel names the generation of the trigger that said it");
        generation.Should().BeGreaterThan(0);

        second.Lease!.Dispose();
        coordinator.Dispose();
    }

    [Fact]
    public async Task Received_peer_restart_cancel_cancels_the_local_active_run()
    {
        var workflowId = Guid.NewGuid();

        var coordinator = new WorkflowRunCoordinator(
            workflowId, WorkflowMode.Parallel, 1, 0, WorkflowOverflowBehavior.Drop, _metrics,
            logger: null);

        var run = await coordinator.AcquireAsync(CancellationToken.None);
        run.Lease.Should().NotBeNull();
        var runToken = run.Lease!.Token;
        runToken.IsCancellationRequested.Should().BeFalse("the local run starts un-cancelled");

        var cancelled = coordinator.ApplyRestartCancel(
            workflowId);

        cancelled.Should().Be(1, "the one local in-flight run must be cancelled on a peer's Restart signal");
        runToken.IsCancellationRequested.Should().BeTrue(
            "the local run's token must flip so the engine tears the run down for the peer's takeover");

        run.Lease!.Dispose();
        coordinator.Dispose();
    }

    [Fact]
    public void Restart_cancel_for_a_different_workflow_is_ignored()
    {
        var workflowId = Guid.NewGuid();
        var coordinator = new WorkflowRunCoordinator(
            workflowId, WorkflowMode.Restart, 1, 0, WorkflowOverflowBehavior.Drop, _metrics,
            logger: null);

        coordinator.ApplyRestartCancel(Guid.NewGuid())
            .Should().Be(0, "a signal for another workflow must not touch this coordinator's runs");

        coordinator.Dispose();
    }

    public void Dispose() => _metrics?.Dispose();
}
