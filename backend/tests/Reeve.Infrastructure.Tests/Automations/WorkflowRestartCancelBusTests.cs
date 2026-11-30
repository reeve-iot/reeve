using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Application.Telemetry;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Tests.Cluster;
using Xunit;

using Reeve.Infrastructure.Automations.Seams;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowRestartCancelBusTests
{
    private static readonly IWorkflowMetrics Metrics = new ReeveWorkflowMetrics(new DomainMetrics(new NoOpMeterFactory()));

    private static WorkflowRunCoordinator BuildCoordinator(
        Guid workflowId,
        WorkflowMode mode,
        RecordingClusterSignal? bus = null)
        => new(
            workflowId, mode, 1, 0, WorkflowOverflowBehavior.Drop,
            Metrics,
            logger: null,
            clusterSignal: bus,
            restartChannel: ClusterChannels.WorkflowRestartCancel);

    private sealed class RecordingClusterSignal : IWorkflowClusterSignal
    {
        public System.Collections.Generic.List<(string Channel, Guid Id, string? Payload)> Published { get; } = [];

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
    public async Task Restart_supersession_publishes_on_workflow_restart_cancel_channel()
    {
        var workflowId = Guid.NewGuid();
        var bus = new RecordingClusterSignal();
        var coordinator = BuildCoordinator(workflowId, WorkflowMode.Restart, bus);

        var first = await coordinator.AcquireAsync(CancellationToken.None);
        first.Lease.Should().NotBeNull();

        var secondTask = coordinator.AcquireAsync(CancellationToken.None);
        first.Lease!.Dispose();
        var second = await secondTask;
        second.Lease.Should().NotBeNull();

        bus.Published.Should().Contain(p => p.Channel == ClusterChannels.WorkflowRestartCancel);
        var published = bus.Published.Last(p => p.Channel == ClusterChannels.WorkflowRestartCancel);
        published.Id.Should().Be(workflowId, "the channel is keyed by the workflow whose runs are superseded");
        long.TryParse(published.Payload, out var generation).Should().BeTrue(
            "a cancel names the generation of the trigger that said it");
        generation.Should().BeGreaterThan(0);

        second.Lease!.Dispose();
        coordinator.Dispose();
    }

    [Fact]
    public async Task Peer_cancel_message_for_matching_workflow_cancels_local_active_run()
    {
        var workflowId = Guid.NewGuid();
        var bus = new RecordingClusterSignal();
        var coordinator = BuildCoordinator(workflowId, WorkflowMode.Parallel, bus);

        var run = await coordinator.AcquireAsync(CancellationToken.None);
        run.Lease.Should().NotBeNull();
        coordinator.ActiveRunCount.Should().Be(1);

        var cancelled = coordinator.ApplyRestartCancel(workflowId);

        cancelled.Should().Be(1, "the local in-flight run must be cancelled");

        run.Lease!.Dispose();
        coordinator.Dispose();
    }

    [Fact]
    public async Task Peer_cancel_message_for_different_workflow_is_ignored()
    {
        var workflowId = Guid.NewGuid();
        var coordinator = BuildCoordinator(workflowId, WorkflowMode.Parallel, bus: null);

        var run = await coordinator.AcquireAsync(CancellationToken.None);
        run.Lease.Should().NotBeNull();

        var cancelled = coordinator.ApplyRestartCancel(Guid.NewGuid());

        cancelled.Should().Be(0, "a cancel signal for a different workflow must be ignored");

        run.Lease!.Dispose();
        coordinator.Dispose();
    }

    private sealed class NoOpMeterFactory : System.Diagnostics.Metrics.IMeterFactory
    {
        private readonly System.Collections.Generic.List<System.Diagnostics.Metrics.Meter> _meters = [];
        public System.Diagnostics.Metrics.Meter Create(System.Diagnostics.Metrics.MeterOptions options)
        {
            var m = new System.Diagnostics.Metrics.Meter(options.Name, options.Version);
            _meters.Add(m);
            return m;
        }
        public void Dispose() { foreach (var m in _meters) m.Dispose(); }
    }
}
