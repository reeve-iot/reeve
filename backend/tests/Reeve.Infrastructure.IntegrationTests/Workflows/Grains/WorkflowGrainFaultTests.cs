using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Workflows.Grains;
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

        (await placed.WaitAsync(Generous)).Should().BeOfType<WorkflowStartAnswer.Started>();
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
    public async Task A_start_the_store_could_not_take_is_answered_as_not_stored_and_logged()
    {
        var workflowId = await world.CreateWorkflowAsync(WorkflowMode.Queued);
        store.FailBeforeDecision = true;
        var start = await world.NewRunAsync(workflowId);

        var answer = await world.Workflow(workflowId).Start(start);

        answer.Should().BeOfType<WorkflowStartAnswer.NotStored>();
        (await world.RowAsync(start.ExecutionId)).Should().BeNull();
        world.Logs.Entries.Should().ContainSingle(entry =>
            entry.Level == LogLevel.Error && entry.Message.Contains(start.ExecutionId.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_start_after_one_the_store_could_not_take_is_stored_and_granted()
    {
        var workflowId = await world.CreateWorkflowAsync(WorkflowMode.Queued);
        var earlier = await world.NewRunAsync(workflowId);
        await world.Workflow(workflowId).Start(earlier);
        await world.FinishAsync(earlier.ExecutionId);
        store.FailBeforeDecision = true;
        await world.Workflow(workflowId).Start(await world.NewRunAsync(workflowId));
        store.FailBeforeDecision = false;
        var start = await world.NewRunAsync(workflowId);

        var answer = await world.Workflow(workflowId).Start(start);

        answer.Should().BeOfType<WorkflowStartAnswer.Started>();
        (await world.RowAsync(start.ExecutionId))!.State.Should().Be(MachineRunState.Running);
    }

    [Fact]
    public async Task A_start_whose_commit_lost_its_answer_fails_the_call_and_the_backstop_tells_the_stored_run_to_run()
    {
        var workflowId = await world.CreateWorkflowAsync(WorkflowMode.Queued);
        store.LoseStartAnswer = true;
        var start = await world.NewRunAsync(workflowId);

        var call = () => world.Workflow(workflowId).Start(start);

        await call.Should().ThrowAsync<Exception>();
        (await world.ReminderCountAsync()).Should().Be(1);
        await world.TickAsync(workflowId);
        await world.Signals.NextRunAsync(start.ExecutionId);
    }

    [Fact]
    public async Task A_start_whose_commit_lost_its_answer_fails_the_call_that_waits_for_the_run_it_displaced()
    {
        var workflowId = await world.CreateWorkflowAsync(WorkflowMode.Restart);
        await world.Workflow(workflowId).Start(await world.NewRunAsync(workflowId));
        var displaced = await world.NewRunAsync(workflowId);
        await world.Workflow(workflowId).Start(displaced);
        var placed = await WaitingForPlaceAsync(workflowId, displaced.ExecutionId);
        store.LoseStartAnswer = true;
        var start = await world.NewRunAsync(workflowId);

        var call = () => world.Workflow(workflowId).Start(start);

        await call.Should().ThrowAsync<Exception>();
        await placed.Awaiting(waiting => waiting.WaitAsync(Generous)).Should().ThrowAsync<Exception>()
            .WithMessage("*The answer was lost.*");
        (await world.RowAsync(displaced.ExecutionId)).Should().BeNull();
    }

    [Fact]
    public async Task A_start_that_has_to_wait_promotes_no_run_that_waits_already()
    {
        var (workflowId, first, second) = await OneRunningOneQueuedAsync();
        await world.FinishAsync(first);

        var answer = await world.Workflow(workflowId).Start(await world.NewRunAsync(workflowId));

        answer.Should().BeOfType<WorkflowStartAnswer.Queued>();
        (await world.RowAsync(second))!.State.Should().Be(MachineRunState.Queued);
    }

    [Fact]
    public async Task A_reconcile_whose_listing_fails_throws_and_fails_the_waiting_call()
    {
        var (workflowId, _, second) = await OneRunningOneQueuedAsync();
        var placed = await WaitingForPlaceAsync(workflowId, second);
        await world.AdmitAsync(workflowId);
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
        var first = await world.NewRunAsync(workflowId);
        await world.Workflow(workflowId).Start(first);
        var second = await world.NewRunAsync(workflowId);
        (await world.Workflow(workflowId).Start(second)).Should().BeOfType<WorkflowStartAnswer.Queued>();
        return (workflowId, first.ExecutionId, second.ExecutionId);
    }

    private async Task<Task<WorkflowStartAnswer>> WaitingForPlaceAsync(Guid workflowId, Guid executionId)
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

        public bool LoseStartAnswer { get; set; }

        public Task NextReadOf(Guid executionId)
        {
            watched = executionId;
            return read.Task;
        }

        public Task<MachineRunDecision> StartAsync(
            MachineRunAdmission admission,
            DateTimeOffset now,
            Func<MachineRunSnapshot, MachineRunHistory> opening,
            CancellationToken cancellationToken = default) =>
            StartAsync(admission, now, opening, null, cancellationToken);

        public async Task<MachineRunDecision> StartAsync(
            MachineRunAdmission admission,
            DateTimeOffset now,
            Func<MachineRunSnapshot, MachineRunHistory> opening,
            MachineWorkflowBook? book,
            CancellationToken cancellationToken)
        {
            if (FailBeforeDecision)
            {
                throw Lost();
            }

            var decision = await inner.StartAsync(admission, now, opening, book, cancellationToken);
            return LoseStartAnswer
                ? throw new MachineRunStoreException(MachineRunStoreRules.StartUnconfirmed, "The answer was lost.")
                : decision;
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
