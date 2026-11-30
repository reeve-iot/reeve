using AwesomeAssertions;
using Reeve.Application.Automations;
using Reeve.Application.Telemetry;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Xunit;

using Reeve.Infrastructure.Automations.Seams;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowRunCoordinatorSnapshotTests : IDisposable
{
    private readonly TestWorkflowMetrics _metrics = TestDomainMetrics.CreateWorkflowMetrics();

    [Fact]
    public void SnapshotActiveRunIds_returns_empty_when_no_runs_in_flight()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Parallel, 4, 0, WorkflowOverflowBehavior.Drop, _metrics);

        var snapshot = coordinator.SnapshotActiveRunIds();

        snapshot.Should().NotBeNull();
        snapshot.Should().BeEmpty(
            "no runs have been acquired yet — accessor must return an empty (not null) collection");
    }

    [Fact]
    public async Task SnapshotActiveRunIds_reflects_current_lease_holders()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Parallel, 3, 0, WorkflowOverflowBehavior.Drop, _metrics);

        var a = await coordinator.AcquireAsync(CancellationToken.None);
        var b = await coordinator.AcquireAsync(CancellationToken.None);
        var c = await coordinator.AcquireAsync(CancellationToken.None);

        a.Lease.Should().NotBeNull();
        b.Lease.Should().NotBeNull();
        c.Lease.Should().NotBeNull();

        var snapshot = coordinator.SnapshotActiveRunIds();
        snapshot.Should().HaveCount(3);
        snapshot.Should().Contain(new[] { a.Lease!.RunId, b.Lease!.RunId, c.Lease!.RunId });

        b.Lease.Dispose();
        var snapshotAfterRelease = coordinator.SnapshotActiveRunIds();
        snapshotAfterRelease.Should().HaveCount(2);
        snapshotAfterRelease.Should().NotContain(b.Lease.RunId);
        snapshot.Should().HaveCount(3, "the earlier snapshot is an immutable copy and must not mutate");
    }

    [Fact]
    public async Task SnapshotActiveRunIds_is_safe_to_iterate_while_other_threads_mutate_active_runs()
    {
        var coordinator = new WorkflowRunCoordinator(
            Guid.NewGuid(), WorkflowMode.Parallel, 16, 0, WorkflowOverflowBehavior.Drop, _metrics);

        var preseed = new List<WorkflowRunLease>();
        for (var i = 0; i < 8; i++)
        {
            var d = await coordinator.AcquireAsync(CancellationToken.None);
            d.Lease.Should().NotBeNull();
            preseed.Add(d.Lease!);
        }

        using var stop = new CancellationTokenSource();
        var token = stop.Token;

        var mutator = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                var decision = await coordinator.AcquireAsync(CancellationToken.None);
                decision.Lease?.Dispose();
            }
        }, token);

        var iterations = 0;
        var iteratorEx = (Exception?)null;
        try
        {
            for (var i = 0; i < 200; i++)
            {
                var snap = coordinator.SnapshotActiveRunIds();
                foreach (var id in snap)
                {
                    id.Should().NotBe(Guid.Empty);
                }
                iterations++;
            }
        }
        catch (Exception ex)
        {
            iteratorEx = ex;
        }
        finally
        {
            stop.Cancel();
            try { await mutator; } catch (OperationCanceledException) { }
            foreach (var lease in preseed)
            {
                lease.Dispose();
            }
        }

        iteratorEx.Should().BeNull(
            "the snapshot must be an immutable copy — concurrent acquire/release must not " +
            "be observable during enumeration");
        iterations.Should().Be(200);
    }

    public void Dispose()
    {
        _metrics?.Dispose();
    }
}
