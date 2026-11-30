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

public sealed class RestartPendingRaceTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(10);

    private readonly TestWorkflowMetrics _metrics;

    public RestartPendingRaceTests()
    {
        _metrics = TestDomainMetrics.CreateWorkflowMetrics();
    }

    [Fact]
    public async Task BCallerToken_is_not_cancelled_by_C_arrival_while_B_is_parked()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Restart, 1, 0, WorkflowOverflowBehavior.Drop,
            _metrics);

        var a = await coordinator.AcquireAsync(CancellationToken.None);
        a.Lease.Should().NotBeNull();
        var aCts = a.Lease!.RunCancellationSource;

        using var bCallerCts = new CancellationTokenSource();
        var bTask = coordinator.AcquireAsync(bCallerCts.Token);

        await Spin.UntilAsync(() => aCts.IsCancellationRequested);

        bTask.IsCompleted.Should().BeFalse("B must still be parked");

        bCallerCts.IsCancellationRequested.Should().BeFalse("baseline: B's caller token is not cancelled");

        using var cCallerCts = new CancellationTokenSource();
        var cTask = coordinator.AcquireAsync(cCallerCts.Token);

        cTask.IsCompleted.Should().BeFalse("C must still be parked");

        bCallerCts.IsCancellationRequested.Should().BeFalse(
            "C's arrival must not touch B's caller-provided cancellation token (B is not yet in _activeRuns)");
        cCallerCts.IsCancellationRequested.Should().BeFalse(
            "C's own caller token should also be untouched");

        a.Lease!.Dispose();

        var cDecision = await cTask.WaitAsync(Soon);
        cDecision.Lease.Should().NotBeNull("the newest trigger runs");
        cDecision.Lease!.Dispose();
        var bDecision = await bTask.WaitAsync(Soon);
        bDecision.Lease.Should().BeNull("C queued behind B, so B is the superseded one");

        bCallerCts.IsCancellationRequested.Should().BeFalse();
        cCallerCts.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task After_pending_restart_dance_completes_coordinator_returns_to_clean_state()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Restart, 1, 0, WorkflowOverflowBehavior.Drop,
            _metrics);

        var a = await coordinator.AcquireAsync(CancellationToken.None);
        a.Lease.Should().NotBeNull();
        var aCts = a.Lease!.RunCancellationSource;

        var bTask = coordinator.AcquireAsync(CancellationToken.None);

        await Spin.UntilAsync(() => aCts.IsCancellationRequested);

        var cTask = coordinator.AcquireAsync(CancellationToken.None);

        bTask.IsCompleted.Should().BeFalse();
        cTask.IsCompleted.Should().BeFalse();

        a.Lease!.Dispose();

        var cDecision = await cTask.WaitAsync(Soon);
        cDecision.Lease.Should().NotBeNull();
        cDecision.Outcome.Should().Be(WorkflowAdmissionOutcomes.Restarted);

        coordinator.ActiveRunCount.Should().Be(1, "only C is in _activeRuns");

        cDecision.Lease!.Dispose();

        var bDecision = await bTask.WaitAsync(Soon);
        bDecision.Lease.Should().BeNull();
        bDecision.Outcome.Should().Be(WorkflowAdmissionOutcomes.Skipped);

        coordinator.ActiveRunCount.Should().Be(0, "all runs released — coordinator must be back to zero");
        coordinator.QueueDepth.Should().Be(0, "Restart mode does not queue; depth must be 0");

        var fresh = await coordinator.AcquireAsync(CancellationToken.None);
        fresh.Lease.Should().NotBeNull("fresh acquisition must succeed — no permit was leaked");
        fresh.Outcome.Should().Be(WorkflowAdmissionOutcomes.Started,
            "Outcome must be Started, not Restarted — _activeRuns was empty before this call");
        coordinator.ActiveRunCount.Should().Be(1);

        fresh.Lease!.Dispose();
        coordinator.ActiveRunCount.Should().Be(0);
    }

    [Fact]
    public async Task Assertion_strength_probe_cancelling_B_while_parked_changes_observable_state()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Restart, 1, 0, WorkflowOverflowBehavior.Drop,
            _metrics);

        var a = await coordinator.AcquireAsync(CancellationToken.None);
        a.Lease.Should().NotBeNull();
        var aCts = a.Lease!.RunCancellationSource;

        using var bCallerCts = new CancellationTokenSource();
        var bTask = coordinator.AcquireAsync(bCallerCts.Token);

        await Spin.UntilAsync(() => aCts.IsCancellationRequested);
        bTask.IsCompleted.Should().BeFalse();

        bCallerCts.Cancel();

        OperationCanceledException? observed = null;
        try
        {
            await bTask.WaitAsync(Soon);
        }
        catch (OperationCanceledException ex)
        {
            observed = ex;
        }

        bTask.IsCanceled.Should().BeTrue(
            "the broken-fix observable would surface as bTask.IsCanceled == true — this is exactly what the implementer's `loserTask.IsCanceled.Should().BeFalse()` assertion guards against");
        observed.Should().NotBeNull("cancelling B's caller token while parked must surface as OCE");

        bTask.IsCompleted.Should().BeTrue(
            "broken-fix B is completed (cancelled) — the contrapositive of the parked-loser assertion, confirming that assertion is load-bearing");

        a.Lease!.Dispose();
    }
}
