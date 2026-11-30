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

public sealed class WorkflowRunCoordinatorConcurrencyTests : IDisposable
{
    private readonly TestWorkflowMetrics _metrics = TestDomainMetrics.CreateWorkflowMetrics();

    [Fact]
    public async Task First_queued_run_below_bound_is_admitted_not_dropped()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Queued, 1, 3, WorkflowOverflowBehavior.Drop, _metrics);

        var active = await coordinator.AcquireAsync(CancellationToken.None);
        active.Lease.Should().NotBeNull();

        var waiterTask = coordinator.AcquireAsync(CancellationToken.None);

        await Spin.UntilAsync(() => coordinator.QueueDepth >= 1);

        waiterTask.IsCompleted.Should().BeFalse("an admitted waiter parks on the semaphore rather than returning a Drop decision");

        active.Lease!.Dispose();
        var promoted = await waiterTask;
        promoted.Lease.Should().NotBeNull("an admitted-and-promoted run holds a lease");
        promoted.Outcome.Should().Be(WorkflowAdmissionOutcomes.Queued);
        promoted.Lease!.Dispose();
    }

    [Fact]
    public async Task At_bound_next_trigger_overflows_and_drops()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Queued, 1, 3, WorkflowOverflowBehavior.Drop, _metrics);

        var active = await coordinator.AcquireAsync(CancellationToken.None);
        active.Lease.Should().NotBeNull();

        var w1 = coordinator.AcquireAsync(CancellationToken.None);
        var w2 = coordinator.AcquireAsync(CancellationToken.None);
        var w3 = coordinator.AcquireAsync(CancellationToken.None);

        await Spin.UntilAsync(() => coordinator.QueueDepth >= 3);

        var overflow = await coordinator.AcquireAsync(CancellationToken.None);
        overflow.Lease.Should().BeNull("at the bound the next trigger must be dropped");
        overflow.Outcome.Should().Be(WorkflowAdmissionOutcomes.Dropped);
        overflow.Reason.Should().Be("queue_full");

        active.Lease!.Dispose();
        (await w1).Lease!.Dispose();
        (await w2).Lease!.Dispose();
        (await w3).Lease!.Dispose();
    }

    [Fact]
    public async Task Reconfigure_into_single_uses_one_permit_despite_high_maxconcurrent()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Parallel, 5, 0, WorkflowOverflowBehavior.Drop, _metrics);

        coordinator.Reconfigure(WorkflowMode.Single, 5, 0, WorkflowOverflowBehavior.Drop);

        var first = await coordinator.AcquireAsync(CancellationToken.None);
        var second = await coordinator.AcquireAsync(CancellationToken.None);

        first.Lease.Should().NotBeNull();
        second.Lease.Should().BeNull(
            "Single resolves to exactly one permit even when MaxConcurrentRuns=5");
        second.Outcome.Should().Be(WorkflowAdmissionOutcomes.Skipped);

        first.Lease!.Dispose();
    }

    [Fact]
    public async Task Reconfigure_into_restart_uses_one_permit_despite_high_maxconcurrent()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Parallel, 4, 0, WorkflowOverflowBehavior.Drop, _metrics);

        coordinator.Reconfigure(WorkflowMode.Restart, 4, 0, WorkflowOverflowBehavior.Drop);

        var first = await coordinator.AcquireAsync(CancellationToken.None);
        first.Lease.Should().NotBeNull();

        var secondTask = coordinator.AcquireAsync(CancellationToken.None);
        secondTask.IsCompleted.Should().BeFalse(
            "Restart resolves to exactly one permit, so the second acquisition must block until the first releases");

        first.Lease!.Dispose();
        var second = await secondTask;
        second.Lease.Should().NotBeNull();
        second.Lease!.Dispose();
    }

    [Fact]
    public async Task Reconfigure_into_parallel_uses_maxconcurrent_permits()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Single, 1, 0, WorkflowOverflowBehavior.Drop, _metrics);

        coordinator.Reconfigure(WorkflowMode.Parallel, 2, 0, WorkflowOverflowBehavior.Drop);

        var first = await coordinator.AcquireAsync(CancellationToken.None);
        var second = await coordinator.AcquireAsync(CancellationToken.None);
        var third = await coordinator.AcquireAsync(CancellationToken.None);

        first.Lease.Should().NotBeNull();
        second.Lease.Should().NotBeNull(
            "Parallel resolves to MaxConcurrentRuns(2) permits, so two runs are concurrent");
        third.Lease.Should().BeNull("the 3rd exceeds the 2-permit budget and drops");
        third.Outcome.Should().Be(WorkflowAdmissionOutcomes.Dropped);

        first.Lease!.Dispose();
        second.Lease!.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Queued_mode_with_zero_capacity_does_not_create_queue(bool viaReconfigure)
    {
        var coordinator = viaReconfigure
            ? new WorkflowRunCoordinator(
                Guid.NewGuid(), WorkflowMode.Parallel, 2, 0, WorkflowOverflowBehavior.Drop, _metrics)
            : new WorkflowRunCoordinator(
                Guid.NewGuid(), WorkflowMode.Queued, 1, 0, WorkflowOverflowBehavior.Drop, _metrics);
        if (viaReconfigure)
        {
            coordinator.Reconfigure(WorkflowMode.Queued, 1, 0, WorkflowOverflowBehavior.Drop);
        }

        var first = await coordinator.AcquireAsync(CancellationToken.None);
        first.Lease.Should().NotBeNull();

        var overflow = await coordinator.AcquireAsync(CancellationToken.None);
        overflow.Lease.Should().BeNull();
        overflow.Outcome.Should().Be(WorkflowAdmissionOutcomes.Dropped);
        overflow.Reason.Should().Be("queue_disabled");
        coordinator.QueueDepth.Should().Be(0, "no channel exists, so QueueDepth is the no-channel default of 0");

        first.Lease!.Dispose();
    }

    [Fact]
    public async Task Queued_mode_with_positive_capacity_creates_working_queue()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Queued, 1, 2, WorkflowOverflowBehavior.Drop, _metrics);

        var active = await coordinator.AcquireAsync(CancellationToken.None);
        active.Lease.Should().NotBeNull();

        var waiter = coordinator.AcquireAsync(CancellationToken.None);
        await Spin.UntilAsync(() => coordinator.QueueDepth >= 1);

        active.Lease!.Dispose();
        var promoted = await waiter;
        promoted.Lease.Should().NotBeNull();
        promoted.Outcome.Should().Be(WorkflowAdmissionOutcomes.Queued);
        promoted.Lease!.Dispose();
    }

    [Fact]
    public async Task A_lowered_limit_keeps_the_waiters_it_has()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Queued, 1, 4, WorkflowOverflowBehavior.Drop, _metrics);

        var active = await coordinator.AcquireAsync(CancellationToken.None);
        active.Lease.Should().NotBeNull();

        var w1 = coordinator.AcquireAsync(CancellationToken.None);
        var w2 = coordinator.AcquireAsync(CancellationToken.None);
        var w3 = coordinator.AcquireAsync(CancellationToken.None);
        var w4 = coordinator.AcquireAsync(CancellationToken.None);

        await Spin.UntilAsync(() => coordinator.QueueDepth >= 4);

        coordinator.Reconfigure(WorkflowMode.Queued, 1, 2, WorkflowOverflowBehavior.Drop);

        coordinator.QueueDepth.Should().Be(4, "the waiters that are already queued keep their places, and count");

        var refused = await coordinator.AcquireAsync(CancellationToken.None);
        refused.Lease.Should().BeNull("the queue is over its new limit");
        refused.Outcome.Should().Be(WorkflowAdmissionOutcomes.Dropped);

        active.Lease!.Dispose();
        (await w1).Lease!.Dispose();
        (await w2).Lease!.Dispose();
        (await w3).Lease!.Dispose();
        (await w4).Lease!.Dispose();
    }

    [Fact]
    public async Task Grow_migrates_all_existing_tokens_and_admits_more()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Queued, 1, 2, WorkflowOverflowBehavior.Drop, _metrics);

        var active = await coordinator.AcquireAsync(CancellationToken.None);
        active.Lease.Should().NotBeNull();

        var w1 = coordinator.AcquireAsync(CancellationToken.None);
        var w2 = coordinator.AcquireAsync(CancellationToken.None);

        await Spin.UntilAsync(() => coordinator.QueueDepth >= 2);

        coordinator.Reconfigure(WorkflowMode.Queued, 1, 5, WorkflowOverflowBehavior.Drop);
        coordinator.QueueDepth.Should().Be(2,
            "growing the cap must migrate ALL existing tokens, not drop any");

        var w3 = coordinator.AcquireAsync(CancellationToken.None);
        var w4 = coordinator.AcquireAsync(CancellationToken.None);
        var w5 = coordinator.AcquireAsync(CancellationToken.None);

        await Spin.UntilAsync(() => coordinator.QueueDepth >= 5);

        var overflow = await coordinator.AcquireAsync(CancellationToken.None);
        overflow.Lease.Should().BeNull();
        overflow.Outcome.Should().Be(WorkflowAdmissionOutcomes.Dropped);

        active.Lease!.Dispose();
        (await w1).Lease!.Dispose();
        (await w2).Lease!.Dispose();
        (await w3).Lease!.Dispose();
        (await w4).Lease!.Dispose();
        (await w5).Lease!.Dispose();
    }

    public void Dispose() => _metrics.Dispose();
}
