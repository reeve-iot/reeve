using AwesomeAssertions;
using Reeve.Application.Automations;
using Reeve.Application.Telemetry;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Tests.Plugins;
using Xunit;

using Reeve.Infrastructure.Automations.Seams;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowQueuedResizeTests
{
    private readonly TestWorkflowMetrics _metrics = TestDomainMetrics.CreateWorkflowMetrics();

    [Fact]
    public async Task Shrink_capacity_does_not_cancel_parked_waiters_and_they_still_acquire()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Queued, 1, 5, WorkflowOverflowBehavior.Drop,
            _metrics);

        var active = await coordinator.AcquireAsync(CancellationToken.None);
        active.Lease.Should().NotBeNull();

        var waiterA = coordinator.AcquireAsync(CancellationToken.None);
        var waiterB = coordinator.AcquireAsync(CancellationToken.None);
        var waiterC = coordinator.AcquireAsync(CancellationToken.None);
        var waiterD = coordinator.AcquireAsync(CancellationToken.None);
        var waiterE = coordinator.AcquireAsync(CancellationToken.None);

        await Spin.UntilAsync(() => coordinator.QueueDepth >= 5);

        coordinator.Reconfigure(WorkflowMode.Queued, 1, 2, WorkflowOverflowBehavior.Drop);

        coordinator.QueueDepth.Should().Be(5, "a lowered limit keeps the waiters it has, and counts them");

        var refused = await coordinator.AcquireAsync(CancellationToken.None);
        refused.Lease.Should().BeNull("the queue is over the new limit");
        refused.Outcome.Should().Be(WorkflowAdmissionOutcomes.Dropped);

        waiterA.IsFaulted.Should().BeFalse();
        waiterA.IsCanceled.Should().BeFalse();
        waiterB.IsFaulted.Should().BeFalse();
        waiterB.IsCanceled.Should().BeFalse();
        waiterC.IsFaulted.Should().BeFalse();
        waiterC.IsCanceled.Should().BeFalse();
        waiterD.IsFaulted.Should().BeFalse();
        waiterD.IsCanceled.Should().BeFalse();
        waiterE.IsFaulted.Should().BeFalse();
        waiterE.IsCanceled.Should().BeFalse();

        active.Lease!.Dispose();

        var leaseA = (await waiterA).Lease;
        leaseA.Should().NotBeNull("shrink must not drop the acquirer even when its token is surplused");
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
        fresh.Lease!.Dispose();
    }

    [Fact]
    public async Task Concurrent_Reconfigure_during_parked_acquisitions_does_not_deadlock()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Queued, 1, 3, WorkflowOverflowBehavior.Drop,
            _metrics);

        var active = await coordinator.AcquireAsync(CancellationToken.None);
        active.Lease.Should().NotBeNull();

        var waiterA = coordinator.AcquireAsync(CancellationToken.None);
        var waiterB = coordinator.AcquireAsync(CancellationToken.None);
        var waiterC = coordinator.AcquireAsync(CancellationToken.None);

        await Spin.UntilAsync(() => coordinator.QueueDepth >= 3);

        var reconfigureTask = Task.Run(() =>
            coordinator.Reconfigure(WorkflowMode.Queued, 1, 6, WorkflowOverflowBehavior.Drop));
        active.Lease!.Dispose();
        await reconfigureTask;

        async Task DrainOne(Task<WorkflowRunDecision> task, string label)
        {
            var hit = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(5)));
            hit.Should().BeSameAs(task, $"{label} waiter must complete after the concurrent Reconfigure");
            var d = await task;
            d.Lease.Should().NotBeNull($"{label} waiter must surface a non-null lease");
            d.Lease!.Dispose();
        }

        await DrainOne(waiterA, "A");
        await DrainOne(waiterB, "B");
        await DrainOne(waiterC, "C");
    }

    [Fact]
    public async Task Reconfigure_Queued_to_Parallel_drops_channel_and_admits_new_acquirers()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Queued, 1, 3, WorkflowOverflowBehavior.Drop,
            _metrics);

        var active = await coordinator.AcquireAsync(CancellationToken.None);
        active.Lease.Should().NotBeNull();

        coordinator.Reconfigure(WorkflowMode.Parallel, 3, 0, WorkflowOverflowBehavior.Drop);

        coordinator.QueueDepth.Should().Be(0, "a mode with no queue counts no waiters");

        active.Lease!.Dispose();

        var p1 = await coordinator.AcquireAsync(CancellationToken.None);
        var p2 = await coordinator.AcquireAsync(CancellationToken.None);
        var p3 = await coordinator.AcquireAsync(CancellationToken.None);
        p1.Lease.Should().NotBeNull();
        p2.Lease.Should().NotBeNull();
        p3.Lease.Should().NotBeNull();

        var p4 = await coordinator.AcquireAsync(CancellationToken.None);
        p4.Lease.Should().BeNull();
        p4.Outcome.Should().Be(WorkflowAdmissionOutcomes.Dropped);

        p1.Lease!.Dispose();
        p2.Lease!.Dispose();
        p3.Lease!.Dispose();
    }

    [Fact]
    public async Task Reconfigure_Parallel_to_Queued_builds_channel_with_requested_capacity()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Parallel, 2, 0, WorkflowOverflowBehavior.Drop,
            _metrics);

        coordinator.Reconfigure(WorkflowMode.Queued, 1, 3, WorkflowOverflowBehavior.Drop);

        var active = await coordinator.AcquireAsync(CancellationToken.None);
        active.Lease.Should().NotBeNull();

        var w1 = coordinator.AcquireAsync(CancellationToken.None);
        var w2 = coordinator.AcquireAsync(CancellationToken.None);
        var w3 = coordinator.AcquireAsync(CancellationToken.None);

        await Spin.UntilAsync(() => coordinator.QueueDepth >= 3);

        var overflow = await coordinator.AcquireAsync(CancellationToken.None);
        overflow.Lease.Should().BeNull();
        overflow.Outcome.Should().Be(WorkflowAdmissionOutcomes.Dropped);

        active.Lease!.Dispose();
        (await w1).Lease!.Dispose();
        (await w2).Lease!.Dispose();
        (await w3).Lease!.Dispose();
    }

    [Fact]
    public async Task Concurrent_Reconfigures_are_serialised_and_yield_deterministic_state()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Queued, 1, 2, WorkflowOverflowBehavior.Drop,
            _metrics);

        var active = await coordinator.AcquireAsync(CancellationToken.None);
        active.Lease.Should().NotBeNull();

        var waiter = coordinator.AcquireAsync(CancellationToken.None);
        await Spin.UntilAsync(() => coordinator.QueueDepth >= 1);

        var rcfs = new List<Task>();
        for (int i = 0; i < 20; i++)
        {
            int cap = (i % 2 == 0) ? 4 : 7;
            rcfs.Add(Task.Run(() =>
                coordinator.Reconfigure(WorkflowMode.Queued, 1, cap, WorkflowOverflowBehavior.Drop)));
        }

        var awaitAll = Task.WhenAll(rcfs);
        var done = await Task.WhenAny(awaitAll, Task.Delay(TimeSpan.FromSeconds(5)));
        done.Should().BeSameAs(awaitAll, "racing reconfigures must not deadlock");
        await awaitAll;

        coordinator.Reconfigure(WorkflowMode.Queued, 1, 6, WorkflowOverflowBehavior.Drop);
        coordinator.QueueDepth.Should().BeLessThanOrEqualTo(6);

        active.Lease!.Dispose();
        (await waiter).Lease!.Dispose();
    }

    [Fact]
    public async Task Cancelled_waiter_during_resize_observes_cancellation()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Queued, 1, 3, WorkflowOverflowBehavior.Drop,
            _metrics);

        var active = await coordinator.AcquireAsync(CancellationToken.None);
        active.Lease.Should().NotBeNull();

        using var cts = new CancellationTokenSource();
        var cancellable = coordinator.AcquireAsync(cts.Token);

        await Spin.UntilAsync(() => coordinator.QueueDepth >= 1);

        coordinator.Reconfigure(WorkflowMode.Queued, 1, 5, WorkflowOverflowBehavior.Drop);
        cts.Cancel();

        var hit = await Task.WhenAny(cancellable, Task.Delay(TimeSpan.FromSeconds(5)));
        hit.Should().BeSameAs(cancellable, "cancelled waiter must not hang after a resize");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await cancellable);

        active.Lease!.Dispose();
    }
}
