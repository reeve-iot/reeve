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

    public static TheoryData<object, string> NumericTelemetry => new()
    {
        { byte.MaxValue, "255" },
        { sbyte.MinValue, "-128" },
        { short.MinValue, "-32768" },
        { ushort.MaxValue, "65535" },
        { int.MinValue, "-2147483648" },
        { uint.MaxValue, "4294967295" },
        { long.MinValue, "-9223372036854775808" },
        { ulong.MaxValue, "18446744073709551615" },
        { 9007199254740993UL, "9007199254740993" },
        { Int128.MinValue, "-170141183460469231731687303715884105728" },
        { UInt128.MaxValue, "340282366920938463463374607431768211455" },
        { Half.MaxValue, "65500" },
        { 0.1f, "0.1" },
        { float.MaxValue, "3.4028235E+38" },
        { 0.1d, "0.1" },
        { double.MinValue, "-1.7976931348623157E+308" },
        { decimal.MaxValue, "79228162514264337593543950335" },
        { 0.1234567890123456789012345678m, "0.1234567890123456789012345678" }
    };

    [Theory]
    [MemberData(nameof(NumericTelemetry))]
    public void A_numeric_telemetry_value_writes_the_same_with_and_without_reflection_and_reads_back_exactly(object value, string json)
    {
        var state = new DeviceStateMessage("dev-1", new Dictionary<string, object> { ["v"] = value });

        var contextOnly = JsonSerializer.Serialize(state, AdapterProtocolJsonContext.Default.DeviceStateMessage);
        var read = SessionProtocol.TryReadPayload<DeviceStateMessage>(SessionProtocol.Parse(SessionProtocol.Serialize(SessionProtocol.CreateData(state))).Envelope!);

        contextOnly.Should().Be($$$"""{"externalId":"dev-1","telemetry":{"v":{{{json}}}}}""");
        JsonSerializer.Serialize(state, Reflection).Should().Be(contextOnly);
        var element = (JsonElement)read.Payload!.Telemetry["v"];
        element.GetRawText().Should().Be(json);
        JsonSerializer.Deserialize(element, AdapterProtocolJsonContext.Default.GetTypeInfo(value.GetType())!).Should().Be(value);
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
                ["grade"] = 'A',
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

        write.Should().Throw<NotSupportedException>().WithMessage("*UnlistedValue*");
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
