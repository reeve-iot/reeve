using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.BackendCluster.Link;
using Reeve.Workloads.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cluster;

public sealed class WorkloadClusterBusWireKeyFreezeTests
{
    private static readonly Guid Instance = Guid.Parse("11111111-1111-1111-1111-111111111111");

    public static TheoryData<string, object, string[]> WorkloadPayloads() => new()
    {
        {
            ClusterChannels.WorkloadReconcileRequest,
            new WorkloadReconcileRequestMessage(Instance, "parameter-edit"),
            ["instanceId", "reason"]
        },
    };

    [Theory]
    [MemberData(nameof(WorkloadPayloads))]
    public void A_workload_hint_is_published_under_exactly_the_frozen_keys(
        string channel, object payload, string[] frozenPayloadKeys)
    {
        channel.Should().BeOneOf(ClusterChannels.All.ToArray());

        using var document = JsonSerializer.SerializeToDocument(payload, payload.GetType(), ClusterBus.JsonOptions);

        document.RootElement.EnumerateObject().Select(p => p.Name)
            .Should().BeEquivalentTo(frozenPayloadKeys);
    }

    [Fact]
    public void Every_workload_channel_has_a_frozen_payload_key_set()
    {
        var covered = WorkloadPayloads()
            .Select(row => row.Data.Item1)
            .ToHashSet(StringComparer.Ordinal);

        var workloadChannels = ClusterChannels.All
            .Where(name => name.StartsWith("workload_", StringComparison.Ordinal))
            .ToArray();

        workloadChannels.Should().BeSubsetOf(covered);
    }
}
