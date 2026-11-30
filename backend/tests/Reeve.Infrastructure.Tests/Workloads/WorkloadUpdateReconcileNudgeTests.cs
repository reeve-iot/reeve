using AwesomeAssertions;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Infrastructure.Workloads;
using Reeve.Infrastructure.Workloads.Update;
using Reeve.Workloads.Core.Update;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class WorkloadUpdateReconcileNudgeTests
{
    [Fact]
    public async Task ReconcileNudge_publishes_a_full_reconcile_request_on_the_right_channel()
    {
        var bus = new FakeClusterBus();
        var nudge = new WorkloadUpdateReconcileNudge(bus);

        await nudge.NudgeAsync(Guid.NewGuid(), "workload-update-initiated");

        bus.Published.Should().ContainSingle();
        var (channel, _) = bus.Published[0];
        channel.Should().Be(ClusterChannels.WorkloadReconcileRequest, "the nudge fires on the reconcile channel.");
    }
}
