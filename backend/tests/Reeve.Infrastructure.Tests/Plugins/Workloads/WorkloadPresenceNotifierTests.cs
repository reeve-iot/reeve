using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;

namespace Reeve.Infrastructure.Tests.Plugins.Workloads;

public sealed class WorkloadPresenceNotifierTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid InstanceA = new("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

    private readonly FakeClusterBus bus = new();

    private WorkloadPresenceNotifier NewNotifier()
        => new(bus, Substitute.For<ILogger<WorkloadPresenceNotifier>>());

    private static WorkloadPresenceEvent Event(WorkloadPresenceEventKind kind = WorkloadPresenceEventKind.SessionEstablished)
        => new(kind, InstanceA, Guid.NewGuid(), "replica-1", "spec", "1.0.0", Now);

    [Fact]
    public async Task Emit_reaches_in_process_observers()
    {
        var notifier = NewNotifier();
        var seen = new List<WorkloadPresenceEvent>();
        using var _ = notifier.Subscribe((e, _) => { seen.Add(e); return Task.CompletedTask; });

        var evt = Event();
        await notifier.EmitAsync(evt);

        seen.Should().ContainSingle().Which.Should().Be(evt);
    }

    [Fact]
    public async Task Emit_publishes_to_the_cluster_bus_for_a_cluster_of_one()
    {
        var notifier = NewNotifier();
        using var _ = notifier.Subscribe((_, _) => Task.CompletedTask);

        await notifier.EmitAsync(Event());

        bus.Published.Should().ContainSingle(p => p.Channel == ClusterChannels.GatewayPresenceEvents);
    }

    [Fact]
    public async Task A_peer_event_delivered_over_the_bus_reaches_in_process_observers()
    {
        var notifier = NewNotifier();
        var seen = new List<WorkloadPresenceEvent>();
        using var _ = notifier.Subscribe((e, _) => { seen.Add(e); return Task.CompletedTask; });

        var peerEvent = Event(WorkloadPresenceEventKind.HeartbeatTimeout);
        await bus.DeliverAsync(ClusterChannels.GatewayPresenceEvents, peerEvent);

        seen.Should().ContainSingle().Which.Kind.Should().Be(WorkloadPresenceEventKind.HeartbeatTimeout);
    }
}
