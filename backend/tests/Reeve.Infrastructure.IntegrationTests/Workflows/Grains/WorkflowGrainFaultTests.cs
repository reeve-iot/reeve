using AwesomeAssertions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Workflows.Grains;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowGrainFaultTests : IAsyncLifetime
{
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(2);

    private WorkflowGrainWorld world = null!;
    private FaultingStore store = null!;

    public async ValueTask InitializeAsync() =>
        world = await WorkflowGrainWorld.StartAsync(siloStore: inner => store = new FaultingStore(inner));

    public async ValueTask DisposeAsync() => await world.DisposeAsync();

    [Fact]
    public async Task A_promotion_that_fails_after_it_committed_answers_the_waiting_call_that_the_run_started()
    {
        var (workflowId, first, second) = await OneRunningOneQueuedAsync();
        var placed = await WaitingForPlaceAsync(workflowId, second);
        await world.FinishAsync(first);
        store.FailAfterCommit = true;

        await world.Workflow(workflowId).Reconcile();

        (await placed.WaitAsync(Generous)).Should().BeOfType<Infrastructure.Workflows.Grains.WorkflowStartAnswer.Started>();
        (await world.RowAsync(second))!.State.Should().Be(MachineRunState.Running);
    }

    [Fact]
    public async Task A_promotion_that_fails_before_it_committed_fails_the_waiting_call()
    {
        var (workflowId, first, second) = await OneRunningOneQueuedAsync();
        var placed = await WaitingForPlaceAsync(workflowId, second);
        await world.FinishAsync(first);
        store.FailBeforeDecision = true;

        await world.Workflow(workflowId).Reconcile();

        await placed.Awaiting(waiting => waiting.WaitAsync(Generous)).Should().ThrowAsync<TimeoutException>();
        (await world.RowAsync(second))!.State.Should().Be(MachineRunState.Queued);
    }

    [Fact]
    public async Task An_admit_of_a_run_that_could_not_be_decided_carries_the_failure()
    {
        var workflowId = await world.CreateWorkflowAsync(WorkflowMode.Queued);
        var running = await world.AdmitAsync(workflowId);
        await world.Workflow(workflowId).Admit(running);
        await world.Signals.NextRunAsync(running);
        var executionId = await world.AdmitAsync(workflowId);
        store.FailBeforeDecision = true;

        var admit = () => world.Workflow(workflowId).Admit(executionId);

        (await admit.Should().ThrowAsync<InvalidOperationException>()).WithInnerException<TimeoutException>();
        (await world.RowAsync(executionId))!.State.Should().Be(MachineRunState.Admitted);
        await world.Signals.NextRunAsync(running);
    }

    [Fact]
    public async Task A_reconcile_whose_listing_fails_throws_and_fails_the_waiting_call()
    {
        var (workflowId, _, second) = await OneRunningOneQueuedAsync();
        var placed = await WaitingForPlaceAsync(workflowId, second);
        store.FailListing = true;

        var reconcile = () => world.Workflow(workflowId).Reconcile();

        await reconcile.Should().ThrowAsync<TimeoutException>();
        await placed.Awaiting(waiting => waiting.WaitAsync(Generous)).Should().ThrowAsync<TimeoutException>()
            .WithMessage("The store could not be reached.");
    }

    [Fact]
    public async Task A_cancel_that_fails_after_it_committed_fails_the_waiting_call()
    {
        var (workflowId, _, second) = await OneRunningOneQueuedAsync();
        var placed = await WaitingForPlaceAsync(workflowId, second);
        store.FailAfterCommit = true;

        var cancel = () => world.Workflow(workflowId).Cancel(second);

        await cancel.Should().ThrowAsync<TimeoutException>();
        await placed.Awaiting(waiting => waiting.WaitAsync(Generous)).Should().ThrowAsync<TimeoutException>();
    }

    private async Task<(Guid WorkflowId, Guid Running, Guid Queued)> OneRunningOneQueuedAsync()
    {
        var workflowId = await world.CreateWorkflowAsync(WorkflowMode.Queued);
        var first = await world.AdmitAsync(workflowId);
        await world.Workflow(workflowId).Admit(first);
        var second = await world.AdmitAsync(workflowId);
        (await world.Workflow(workflowId).Admit(second)).Should().BeOfType<Infrastructure.Workflows.Grains.WorkflowStartAnswer.Queued>();
        return (workflowId, first, second);
    }

    private async Task<Task<Infrastructure.Workflows.Grains.WorkflowStartAnswer>> WaitingForPlaceAsync(Guid workflowId, Guid executionId)
    {
        var looked = store.NextReadOf(executionId);
        var placed = world.Workflow(workflowId).Placed(executionId, CancellationToken.None);
        await looked.WaitAsync(Generous);
        return placed;
    }

    private sealed class FaultingStore(IMachineRunStore inner) : IMachineRunStore
    {
        private readonly TaskCompletionSource read = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Guid watched;

        public bool FailAfterCommit { get; set; }

        public bool FailBeforeDecision { get; set; }

        public bool FailListing { get; set; }

        public Task NextReadOf(Guid executionId)
        {
            watched = executionId;
            return read.Task;
        }

        public Task AdmitAsync(MachineRunAdmission admission, CancellationToken cancellationToken = default) =>
            inner.AdmitAsync(admission, cancellationToken);

        public Task<MachineRunDecision> DecideAsync(
            Guid executionId,
            DateTimeOffset now,
            Func<MachineRunSnapshot, MachineRunHistory> opening,
            CancellationToken cancellationToken = default) =>
            FailBeforeDecision
                ? Task.FromException<MachineRunDecision>(Lost())
                : CommittedAsync(inner.DecideAsync(executionId, now, opening, cancellationToken));

        public Task<MachineRunPromotion> PromoteAsync(
            Guid workflowId,
            DateTimeOffset now,
            Func<MachineRunSnapshot, MachineRunHistory> opening,
            CancellationToken cancellationToken = default) =>
            FailBeforeDecision
                ? Task.FromException<MachineRunPromotion>(Lost())
                : CommittedAsync(inner.PromoteAsync(workflowId, now, opening, cancellationToken));

        public Task<MachineRunCommitResult> CommitAsync(MachineRunCommit commit, CancellationToken cancellationToken = default) =>
            CommittedAsync(inner.CommitAsync(commit, cancellationToken));

        public Task<MachineRunCancellation> CancelPendingAsync(
            Guid executionId, DateTimeOffset now, CancellationToken cancellationToken = default) =>
            CommittedAsync(inner.CancelPendingAsync(executionId, now, cancellationToken));

        public async Task<MachineRunSnapshot?> FindAsync(Guid executionId, CancellationToken cancellationToken = default)
        {
            var snapshot = await inner.FindAsync(executionId, cancellationToken);
            if (executionId == watched)
            {
                read.TrySetResult();
            }

            return snapshot;
        }

        public Task<IReadOnlyList<MachineRunRow>> ListUnfinishedAsync(Guid? workflowId, CancellationToken cancellationToken = default) =>
            FailListing
                ? Task.FromException<IReadOnlyList<MachineRunRow>>(Lost())
                : inner.ListUnfinishedAsync(workflowId, cancellationToken);

        public Task<IReadOnlyList<MachineRunPinned>> FindPinnedAsync(
            IReadOnlyCollection<Guid>? versionIds,
            IReadOnlyCollection<Guid>? workflowIds,
            CancellationToken cancellationToken = default) =>
            inner.FindPinnedAsync(versionIds, workflowIds, cancellationToken);

        public Task<IReadOnlyList<MachineRunWaiter>> FindWaitersAsync(
            IReadOnlyCollection<string> keys, CancellationToken cancellationToken = default) =>
            inner.FindWaitersAsync(keys, cancellationToken);

        private static TimeoutException Lost() => new("The store could not be reached.");

        private async Task<T> CommittedAsync<T>(Task<T> commit)
        {
            var result = await commit;
            return FailAfterCommit ? throw new TimeoutException("The store was lost after it committed.") : result;
        }
    }
}
