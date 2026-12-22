using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.BackendCluster.Link;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.Infrastructure.Workloads.ModuleSwap;
using Reeve.Workloads.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cluster;

public sealed class WorkloadClusterBusWireKeyFreezeTests
{
    private static readonly DateTimeOffset At = new(2026, 7, 6, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Instance = Guid.Parse("11111111-1111-1111-1111-111111111111");

    public static TheoryData<string, object, string[]> WorkloadPayloads() => new()
    {
        {
            ClusterChannels.GatewayPresenceEvents,
            new WorkloadPresenceEvent(
                WorkloadPresenceEventKind.SessionEstablished, Instance, Guid.Empty, "replica-A", "abc123", "1.2.3", At),
            ["kind", "instanceId", "sessionId", "replicaId", "specHash", "appVersion", "occurredAtUtc"]
        },
        {
            ClusterChannels.GatewayCommandNudge,
            new WorkloadCommandNudge(Instance, Guid.Empty, Guid.Empty),
            ["instanceId", "commandId", "correlationId"]
        },
        {
            ClusterChannels.GatewayCommandCompleted,
            new WorkloadCommandCompletedNudge(Instance, Guid.Empty, Guid.Empty),
            ["instanceId", "commandId", "correlationId"]
        },
        {
            ClusterChannels.GatewaySessionTerminate,
            new WorkloadSessionTerminateNudge(Instance, "token-revoked"),
            ["instanceId", "reason", "superseded"]
        },
        {
            ClusterChannels.GatewayFrameNudge,
            new WorkloadFrameNudge(Instance, "{}"),
            ["instanceId", "frameJson"]
        },
        {
            ClusterChannels.WorkloadReconcileRequest,
            new WorkloadReconcileRequestMessage(Instance, "parameter-edit"),
            ["instanceId", "reason"]
        },
        {
            ClusterChannels.ModuleSwapAck,
            new ModuleSwapAck("replica-A", "zwave", "2.6.0", At)
            {
                State = "loadedAt",
                SafeMode = "off",
                Occurrences = [],
                Incarnation = Guid.Empty,
                Sequence = 1,
            },
            ["replicaId", "pluginTypeId", "loadedVersion", "atUtc", "isAnnounceNudge", "state", "safeMode", "occurrences", "incarnation", "sequence", "blocks", "alertSubscribers", "retirement"]
        },
        {
            ClusterChannels.ObservationAppended,
            new ObservationAppendedHint(Instance),
            ["instanceId"]
        },
        {
            ClusterChannels.PluginInstall,
            new Reeve.Infrastructure.Plugins.PluginInstallEvent(
                "repo", "com.example.sink", "1.4.0", "replica-A", "replica-B", Instance),
            ["repositoryId", "pluginTypeId", "version", "originReplicaId", "targetReplicaId", "intentId"]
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
    public void A_terminate_nudge_without_the_superseded_key_reads_as_a_plain_terminate()
    {
        var json = $$"""{"instanceId":"{{Instance}}","reason":"token-revoked"}""";

        var nudge = JsonSerializer.Deserialize<WorkloadSessionTerminateNudge>(json, ClusterBus.JsonOptions)!;

        nudge.Should().Be(new WorkloadSessionTerminateNudge(Instance, "token-revoked", Superseded: false));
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
