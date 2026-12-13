using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Telemetry;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Cluster;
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
            ClusterChannels.PooledFeedStates,
            Reeve.Infrastructure.Plugins.Cluster.Feeds.PooledFeedStateMessage.OfTyped(
                new Reeve.PluginAbstractions.TypedDeviceSnapshot(
                    Instance, "source-1", "Light", true, new Dictionary<string, JsonElement>(), At),
                new Reeve.Infrastructure.Plugins.Cluster.Feeds.PooledFeedStamp(Instance, 1)),
            ["kind", "logicalDeviceId", "sourceId", "capturedAtUtc", "stateJson", "sourceTimestampUtc", "canonicalState", "deviceType", "online", "properties", "stamp"]
        },
        {
            ClusterChannels.PluginInstall,
            new Reeve.Infrastructure.Plugins.PluginInstallEvent(
                "repo", "com.example.sink", "1.4.0", "NotificationSink", "replica-A", "replica-B", Instance),
            ["repositoryId", "pluginTypeId", "version", "kind", "originReplicaId", "targetReplicaId", "intentId"]
        },
    };

    [Theory]
    [MemberData(nameof(WorkloadPayloads))]
    public void A_workload_hint_is_published_under_exactly_the_frozen_keys(
        string channel, object payload, string[] frozenPayloadKeys)
    {
        channel.Should().BeOneOf(ClusterChannels.All.ToArray());

        var json = SerializeThroughTheBus(payload);

        using var document = JsonDocument.Parse(json);
        var envelope = document.RootElement;

        envelope.EnumerateObject().Select(p => p.Name)
            .Should().BeEquivalentTo(["schemaVersion", "originReplicaId", "payload"]);

        envelope.GetProperty("payload").EnumerateObject().Select(p => p.Name)
            .Should().BeEquivalentTo(frozenPayloadKeys);
    }

    [Fact]
    public void A_terminate_nudge_without_the_superseded_key_reads_as_a_plain_terminate()
    {
        var json = $$"""{"instanceId":"{{Instance}}","reason":"token-revoked"}""";

        var nudge = JsonSerializer.Deserialize<WorkloadSessionTerminateNudge>(json, RedisClusterBus.JsonOptions)!;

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

    private static string SerializeThroughTheBus(object payload)
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("replica-under-test");
        using var meterFactory = new TestMeterFactory();
        using var metrics = new DomainMetrics(meterFactory);
        var bus = new RedisClusterBus(Substitute.For<StackExchange.Redis.IConnectionMultiplexer>(), identity, metrics, NullLogger<RedisClusterBus>.Instance);

        var method = typeof(RedisClusterBus)
            .GetMethod(nameof(RedisClusterBus.SerializeEnvelope), System.Reflection.BindingFlags.Instance
                | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!
            .MakeGenericMethod(payload.GetType());

        return (string)method.Invoke(bus, [payload])!;
    }

    private sealed class TestMeterFactory : IMeterFactory
    {
        private readonly List<Meter> _meters = [];

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options.Name, options.Version);
            _meters.Add(meter);
            return meter;
        }

        public void Dispose()
        {
            foreach (var meter in _meters)
            {
                meter.Dispose();
            }
        }
    }
}
