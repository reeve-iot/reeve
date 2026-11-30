using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Reeve.Application.Automations;
using Reeve.Application.Telemetry;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Xunit;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowRunCoordinatorMetricGapTests
{
    private sealed class SupersessionCapture : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly List<(Guid wf, string outcome)> _records = new();

        public SupersessionCapture()
        {
            _listener.InstrumentPublished = (inst, lst) =>
            {
                if (inst.Meter.Name == DomainMetrics.MeterName &&
                    inst.Name == "reeve_workflow_supersession_total")
                    lst.EnableMeasurementEvents(inst);
            };
            _listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
            {
                Guid wf = Guid.Empty;
                string outcome = "";
                foreach (var t in tags)
                {
                    if (t.Key == "workflow_id" && t.Value is string s && Guid.TryParse(s, out var g)) wf = g;
                    else if (t.Key == "outcome" && t.Value is string o) outcome = o;
                }
                lock (_records) _records.Add((wf, outcome));
            });
            _listener.Start();
        }

        public IReadOnlyList<string> OutcomesFor(Guid wf)
        {
            lock (_records) return _records.Where(r => r.wf == wf).Select(r => r.outcome).ToList();
        }

        public void Dispose() => _listener.Dispose();
    }

    private static WorkflowRunCoordinator Coord(
        Guid wf, WorkflowMode mode, int maxConc = 1, int maxQueued = 0,
        WorkflowOverflowBehavior overflow = WorkflowOverflowBehavior.Drop)
        => new(wf, mode, maxConc, maxQueued, overflow, TestDomainMetrics.CreateWorkflowMetrics());

    [Fact]
    public async Task Single_uses_one_permit_regardless_of_maxConcurrentRuns()
    {
        var wf = Guid.NewGuid();
        using var cap = new SupersessionCapture();
        using var c = Coord(wf, WorkflowMode.Single, maxConc: 5);

        var d1 = await c.AcquireAsync(CancellationToken.None);
        var d2 = await c.AcquireAsync(CancellationToken.None);

        d1.Lease.Should().NotBeNull();
        d2.Lease.Should().BeNull("Single mode must skip while a run is active, even with MaxConcurrentRuns=5");
        d2.Outcome.Should().Be("skipped");
        d2.Reason.Should().Be("single_mode_already_running");
        cap.OutcomesFor(wf).Should().Equal("started", "skipped");
    }

    [Fact]
    public async Task Parallel_uses_maxConcurrentRuns_permits_then_drops()
    {
        var wf = Guid.NewGuid();
        using var cap = new SupersessionCapture();
        using var c = Coord(wf, WorkflowMode.Parallel, maxConc: 2, overflow: WorkflowOverflowBehavior.Drop);

        var d1 = await c.AcquireAsync(CancellationToken.None);
        var d2 = await c.AcquireAsync(CancellationToken.None);
        var d3 = await c.AcquireAsync(CancellationToken.None);

        d1.Lease.Should().NotBeNull();
        d2.Lease.Should().NotBeNull("two permits are available in Parallel with MaxConcurrentRuns=2");
        d3.Lease.Should().BeNull();
        d3.Outcome.Should().Be("dropped");
        d3.Reason.Should().Be("concurrency_limit_reached");
        cap.OutcomesFor(wf).Should().Equal("started", "started", "dropped");
    }

    [Fact]
    public async Task Restart_with_no_active_run_starts_and_records_started_only()
    {
        var wf = Guid.NewGuid();
        using var cap = new SupersessionCapture();
        using var c = Coord(wf, WorkflowMode.Restart);

        var d1 = await c.AcquireAsync(CancellationToken.None);

        d1.Lease.Should().NotBeNull();
        d1.Outcome.Should().Be("started");
        cap.OutcomesFor(wf).Should().Equal("started");
    }

    [Fact]
    public async Task Restart_with_active_run_supersedes_and_records_restarted()
    {
        var wf = Guid.NewGuid();
        using var cap = new SupersessionCapture();
        using var c = Coord(wf, WorkflowMode.Restart);

        var d1 = await c.AcquireAsync(CancellationToken.None);
        var t2 = c.AcquireAsync(CancellationToken.None);
        d1.Lease!.Dispose();
        var d2 = await t2;

        d2.Lease.Should().NotBeNull();
        d2.Outcome.Should().Be("restarted");
        cap.OutcomesFor(wf).Should().Equal("started", "restarted", "started");
    }

    [Fact]
    public async Task Queued_with_zero_capacity_reports_queue_disabled()
    {
        var wf = Guid.NewGuid();
        using var cap = new SupersessionCapture();
        using var c = Coord(wf, WorkflowMode.Queued, maxConc: 1, maxQueued: 0, overflow: WorkflowOverflowBehavior.Drop);

        var d1 = await c.AcquireAsync(CancellationToken.None);
        var d2 = await c.AcquireAsync(CancellationToken.None);

        d1.Lease.Should().NotBeNull();
        d2.Lease.Should().BeNull();
        d2.Reason.Should().Be("queue_disabled");
        d2.Outcome.Should().Be("dropped");
        cap.OutcomesFor(wf).Should().Equal("started", "dropped");
    }

    [Fact]
    public async Task Dispose_cancels_active_run_tokens()
    {
        var c = Coord(Guid.NewGuid(), WorkflowMode.Parallel, maxConc: 2);
        var d1 = await c.AcquireAsync(CancellationToken.None);
        d1.Lease.Should().NotBeNull();
        var token = d1.Lease!.Token;
        token.IsCancellationRequested.Should().BeFalse();

        c.Dispose();

        token.IsCancellationRequested.Should().BeTrue("Dispose must cancel in-flight run tokens");
    }

    [Fact]
    public void Dispose_is_idempotent()
    {
        var c = Coord(Guid.NewGuid(), WorkflowMode.Single);
        c.Dispose();

        var act = () => c.Dispose();

        act.Should().NotThrow();
    }

    [Fact]
    public async Task Reconfigure_from_single_to_parallel_raises_concurrency()
    {
        using var c = Coord(Guid.NewGuid(), WorkflowMode.Single, maxConc: 1);
        var d1 = await c.AcquireAsync(CancellationToken.None);
        d1.Lease.Should().NotBeNull();

        c.Reconfigure(WorkflowMode.Parallel, maxConcurrentRuns: 3, maxQueuedRuns: 0, WorkflowOverflowBehavior.Drop);

        var d2 = await c.AcquireAsync(CancellationToken.None);
        var d3 = await c.AcquireAsync(CancellationToken.None);
        var d4 = await c.AcquireAsync(CancellationToken.None);

        d2.Lease.Should().NotBeNull();
        d3.Lease.Should().NotBeNull();
        d4.Lease.Should().BeNull("d1 still holds one of the three permits");
        d4.Outcome.Should().Be("dropped");
    }

    [Fact]
    public async Task Reconfigure_to_single_lowers_concurrency_to_one()
    {
        using var c = Coord(Guid.NewGuid(), WorkflowMode.Parallel, maxConc: 3);

        c.Reconfigure(WorkflowMode.Single, maxConcurrentRuns: 1, maxQueuedRuns: 0, WorkflowOverflowBehavior.Drop);

        var d1 = await c.AcquireAsync(CancellationToken.None);
        var d2 = await c.AcquireAsync(CancellationToken.None);

        d1.Lease.Should().NotBeNull();
        d2.Lease.Should().BeNull("Single mode permits exactly one concurrent run after reconfigure");
        d2.Outcome.Should().Be("skipped");
    }

    [Fact]
    public async Task Queued_full_reports_queue_full_and_records_queued()
    {
        var wf = Guid.NewGuid();
        using var cap = new SupersessionCapture();
        using var c = Coord(wf, WorkflowMode.Queued, maxConc: 1, maxQueued: 1, overflow: WorkflowOverflowBehavior.Drop);

        var d1 = await c.AcquireAsync(CancellationToken.None);
        var t2 = c.AcquireAsync(CancellationToken.None);
        var d3 = await c.AcquireAsync(CancellationToken.None);

        d3.Lease.Should().BeNull();
        d3.Outcome.Should().Be("dropped");
        d3.Reason.Should().Be("queue_full");

        d1.Lease!.Dispose();
        var d2 = await t2;
        d2.Lease.Should().NotBeNull();
        cap.OutcomesFor(wf).Should().Contain("queued");
    }

    [Fact]
    public async Task Overflow_Error_throws_and_records_errored()
    {
        var wf = Guid.NewGuid();
        using var cap = new SupersessionCapture();
        using var c = Coord(wf, WorkflowMode.Parallel, maxConc: 1, overflow: WorkflowOverflowBehavior.Error);

        var d1 = await c.AcquireAsync(CancellationToken.None);
        d1.Lease.Should().NotBeNull();

        var act = async () => await c.AcquireAsync(CancellationToken.None);

        await act.Should().ThrowAsync<WorkflowConcurrencyException>();
        cap.OutcomesFor(wf).Should().Contain("errored");
    }

}
