using System;
using System.Diagnostics.Metrics;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Telemetry;
using Reeve.Contracts.Serialization;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Mqtt;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.Tests.Serialization;

public sealed class CanonicalWireRoundTripTests
{
    private enum Mood { Calm, Excited, Anxious }

    private sealed record SamplePayload(string InstanceId, bool Enabled, Mood Mood, int? Rank);

    private sealed class TestMeterFactory : IMeterFactory
    {
        private readonly System.Collections.Generic.List<Meter> _meters = new();
        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options.Name, options.Version);
            _meters.Add(meter);
            return meter;
        }
        public void Dispose() { foreach (var m in _meters) m.Dispose(); }
    }

    private static RedisClusterBus Build(string replicaId = "replica-A")
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns(replicaId);
        var metrics = new DomainMetrics(new TestMeterFactory());
        return new RedisClusterBus(
            redis: Substitute.For<StackExchange.Redis.IConnectionMultiplexer>(),
            replicaIdentity: identity,
            metrics: metrics,
            logger: NullLogger<RedisClusterBus>.Instance);
    }

    [Fact]
    public void Bus_wire_options_are_the_shared_canonical_wire_instance()
    {
        RedisClusterBus.JsonOptions.Should().BeSameAs(
            JsonSerializerOptionsDefaults.CanonicalWire,
            "the cluster bus must serialise/deserialise through the single blessed CanonicalWire instance");
    }

    [Fact]
    public async Task Payload_round_trips_through_the_canonical_wire_serializer()
    {
        var bus = Build(replicaId: "replica-A");
        var payload = new SamplePayload("instance-7", Enabled: true, Mood: Mood.Anxious, Rank: 42);
        var json = bus.SerializeEnvelopeAs("replica-B", payload);

        json.Should().Contain("\"schemaVersion\":" + RedisClusterBus.CurrentSchemaVersion);
        json.Should().Contain("replica-B", "the origin replica id must be stamped on the envelope");

        SamplePayload? received = null;
        await bus.DispatchEnvelopeJsonAsync<SamplePayload>(
            "test-channel", json,
            (p, _) => { received = p; return Task.CompletedTask; },
            CancellationToken.None);

        received.Should().NotBeNull("a peer-origin envelope must reach the handler");
        received!.InstanceId.Should().Be("instance-7");
        received.Enabled.Should().BeTrue();
        received.Mood.Should().Be(Mood.Anxious, "the enum value must survive the CanonicalWire round-trip");
        received.Rank.Should().Be(42);
    }

    [Fact]
    public void Canonical_wire_serialization_matches_the_previous_web_defaults_encoding()
    {
        var bus = Build(replicaId: "replica-A");
        var payload = new SamplePayload("instance-7", Enabled: false, Mood: Mood.Excited, Rank: null);

        var viaBus = bus.SerializeEnvelopeAs("replica-B", payload);

        var envelope = new ClusterEnvelope<SamplePayload>(
            RedisClusterBus.CurrentSchemaVersion, "replica-B", payload);
        var webOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var viaWeb = JsonSerializer.Serialize(envelope, webOptions);

        viaBus.Should().Be(viaWeb,
            "CanonicalWire codifies the Web defaults the bus used before, so the wire encoding is unchanged");
    }
}
