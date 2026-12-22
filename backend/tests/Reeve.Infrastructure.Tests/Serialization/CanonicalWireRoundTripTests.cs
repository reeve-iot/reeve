using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts.Serialization;
using Reeve.Infrastructure.BackendCluster.Link;
using Xunit;

namespace Reeve.Infrastructure.Tests.Serialization;

public sealed class CanonicalWireRoundTripTests
{
    private enum Mood { Calm, Excited, Anxious }

    private sealed record SamplePayload(string InstanceId, bool Enabled, Mood Mood, int? Rank);

    [Fact]
    public void Bus_wire_options_are_the_shared_canonical_wire_instance()
    {
        ClusterBus.JsonOptions.Should().BeSameAs(
            JsonSerializerOptionsDefaults.CanonicalWire,
            "the cluster bus must serialise/deserialise through the single blessed CanonicalWire instance");
    }

    [Fact]
    public void Payload_round_trips_through_the_canonical_wire_serializer()
    {
        var payload = new SamplePayload("instance-7", Enabled: true, Mood: Mood.Anxious, Rank: 42);

        var json = JsonSerializer.Serialize(payload, ClusterBus.JsonOptions);

        JsonSerializer.Deserialize<SamplePayload>(json, ClusterBus.JsonOptions).Should().Be(payload);
    }

    [Fact]
    public void Canonical_wire_serialization_matches_the_web_defaults_encoding()
    {
        var payload = new SamplePayload("instance-7", Enabled: false, Mood: Mood.Excited, Rank: null);

        JsonSerializer.Serialize(payload, ClusterBus.JsonOptions)
            .Should().Be(JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }
}
