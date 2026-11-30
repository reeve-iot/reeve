using AwesomeAssertions;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Workloads.ModuleSwap;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cluster;

public sealed class WorkloadModuleSwapAckWireContractTests
{
    [Fact]
    public async Task A_module_swap_ack_round_trips_publish_to_subscribe_on_its_channel()
    {
        var bus = new FakeClusterBus();
        var received = new List<ModuleSwapAck>();
        using var _ = bus.Subscribe<ModuleSwapAck>(
            ClusterChannels.ModuleSwapAck,
            (ack, _) => { received.Add(ack); return Task.CompletedTask; });

        var sent = new ModuleSwapAck(
            ReplicaId: "replica-A",
            ModuleId: "zwave",
            LoadedVersion: "2.6.0",
            AtUtc: new DateTimeOffset(2026, 7, 6, 12, 0, 0, TimeSpan.Zero));

        await bus.PublishAsync(ClusterChannels.ModuleSwapAck, sent);
        await bus.DeliverAsync(ClusterChannels.ModuleSwapAck, sent);

        bus.Published.Should().ContainSingle(p => p.Channel == ClusterChannels.ModuleSwapAck);
        received.Should().ContainSingle().Which.Should().Be(sent, "the ack payload round-trips intact on its channel");
    }

    [Fact]
    public void An_announce_nudge_is_recognised_by_a_blank_loaded_version()
    {
        var nudge = new ModuleSwapAck("leader", ModuleSwapAck.AnnounceNudgePluginType, string.Empty,
            new DateTimeOffset(2026, 7, 6, 12, 0, 0, TimeSpan.Zero));
        var realAck = new ModuleSwapAck("replica-A", "zwave", "2.6.0",
            new DateTimeOffset(2026, 7, 6, 12, 0, 0, TimeSpan.Zero));

        nudge.IsAnnounceNudge.Should().BeTrue("a blank loaded version marks the coordinator's re-announce nudge");
        realAck.IsAnnounceNudge.Should().BeFalse("a real ack carries a concrete loaded version");
    }
}
