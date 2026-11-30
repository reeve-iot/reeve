using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Xunit;

namespace Reeve.Adapters.Protocol.Tests.Session;

public class SessionGeneratedMetadataTests
{
    [Fact]
    public void Telemetry_of_scalars_lists_and_nested_maps_writes_the_same_without_reflection()
    {
        var state = new DeviceStateMessage(
            "dev-1",
            new Dictionary<string, object>
            {
                ["on"] = true,
                ["level"] = 42,
                ["energy"] = 1234567890123L,
                ["temperature"] = 21.5,
                ["mode"] = "auto",
                ["seenAt"] = new DateTimeOffset(2026, 11, 8, 12, 0, 0, TimeSpan.Zero),
                ["zones"] = new[] { "kitchen", "hall" },
                ["nested"] = new Dictionary<string, object> { ["battery"] = 87, ["low"] = false }
            },
            SignalQuality: -61,
            SequenceNumber: 7);

        var contextOnly = JsonSerializer.Serialize(state, AdapterProtocolJsonContext.Default.DeviceStateMessage);

        contextOnly.Should().Be(JsonSerializer.Serialize(state, Reflection));
    }

    [Theory]
    [InlineData(AdapterStatus.Online)]
    [InlineData(AdapterStatus.Degraded)]
    public void Adapter_health_writes_its_status_as_reflection_did(AdapterStatus status)
    {
        var health = new AdapterHealthMessage(
            "zigbee", "adapter-1", status, "1.0.0", ["pairing"], Timestamp: DateTimeOffset.UnixEpoch,
            Metadata: new Dictionary<string, string> { ["radio"] = "ezsp" });

        var contextOnly = JsonSerializer.Serialize(health, AdapterProtocolJsonContext.Default.AdapterHealthMessage);

        contextOnly.Should().Be(JsonSerializer.Serialize(health, Reflection));
    }

    private static readonly JsonSerializerOptions Reflection = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    [Fact]
    public void A_JIT_process_still_writes_telemetry_values_the_context_does_not_list_as_reflection_did()
    {
        var state = new DeviceStateMessage(
            "dev-1",
            new Dictionary<string, object>
            {
                ["battery"] = (byte)87,
                ["uptime"] = TimeSpan.FromMinutes(90),
                ["day"] = new DateOnly(2026, 11, 8),
                ["tags"] = new List<string> { "a", "b" },
                ["flags"] = new[] { true, false },
                ["anon"] = new { Rssi = -60, Lqi = 200 },
                ["node"] = System.Text.Json.Nodes.JsonNode.Parse("""{"x":1}""")!,
                ["listed"] = new UnlistedValue(3)
            });

        var sessionPlane = SessionProtocol.CreateData(state).Payload!.Value.GetRawText();

        sessionPlane.Should().Be(JsonSerializer.Serialize(state, Reflection));
    }

    [Fact]
    public void Every_payload_record_the_session_plane_admits_resolves_without_reflection()
    {
        Type[] admitted =
        [
            typeof(SessionEnvelope), typeof(HelloFrame), typeof(HelloAckFrame), typeof(AckFrame), typeof(SnapshotPayload),
            typeof(AdapterCommand), typeof(AdapterCommandResponse), typeof(ReauthFrame), typeof(CloseFrame),
            typeof(ErrorFrame), typeof(DeviceStateMessage), typeof(DiscoveredDeviceMessage), typeof(AdapterHealthMessage)
        ];

        admitted.Where(t => AdapterProtocolJsonContext.Default.GetTypeInfo(t) is null).Should().BeEmpty();
    }

    [Fact]
    public void A_telemetry_value_type_the_context_does_not_list_is_refused_without_reflection()
    {
        var state = new DeviceStateMessage("dev-1", new Dictionary<string, object> { ["custom"] = new UnlistedValue(1) });

        var write = () => JsonSerializer.Serialize(state, AdapterProtocolJsonContext.Default.DeviceStateMessage);

        write.Should().Throw<NotSupportedException>();
    }

    [Fact]
    public void A_downstream_kind_round_trips_through_its_own_generated_metadata()
    {
        var env = SessionProtocol.CreateData(new DownstreamPing("p-1", 3), "downstreamPing", DownstreamJson.Default.DownstreamPing);

        var parsed = SessionProtocol.Parse(SessionProtocol.Serialize(env));
        var read = SessionProtocol.TryReadData(parsed.Envelope!, "downstreamPing", DownstreamJson.Default.DownstreamPing);

        read.IsSuccess.Should().BeTrue();
        read.Payload.Should().Be(new DownstreamPing("p-1", 3));
        parsed.Envelope!.Payload!.Value.GetRawText().Should().Be("""{"pingId":"p-1","hops":3}""");
    }

    [Fact]
    public void A_downstream_kind_is_not_read_off_a_frame_of_another_kind()
    {
        var env = SessionProtocol.CreateData(new DownstreamPing("p-1", 3), "downstreamPing", DownstreamJson.Default.DownstreamPing);

        var read = SessionProtocol.TryReadData(env, "somethingElse", DownstreamJson.Default.DownstreamPing);

        read.IsSuccess.Should().BeFalse();
        read.Error.Should().Be(SessionParseError.PayloadTypeMismatch);
    }

    private sealed record UnlistedValue(int Value);
}

public sealed record DownstreamPing(string PingId, int Hops, string? Note = null);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(DownstreamPing))]
internal sealed partial class DownstreamJson : JsonSerializerContext
{
}
