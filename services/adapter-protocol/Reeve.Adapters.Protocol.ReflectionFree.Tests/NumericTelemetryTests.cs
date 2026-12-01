using System.Text.Json;
using AwesomeAssertions;
using Reeve.Adapters.Protocol.Session;

namespace Reeve.Adapters.Protocol.ReflectionFree.Tests;

public class NumericTelemetryTests
{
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
    public void A_numeric_telemetry_value_is_published_and_read_back_exactly(object value, string json)
    {
        var state = new DeviceStateMessage("dev-1", new Dictionary<string, object> { ["v"] = value });

        var frame = SessionProtocol.SerializeToUtf8Bytes(SessionProtocol.CreateData(state));
        var read = SessionProtocol.TryReadPayload<DeviceStateMessage>(SessionProtocol.Parse(frame).Envelope!);

        var element = (JsonElement)read.Payload!.Telemetry["v"];
        element.GetRawText().Should().Be(json);
        JsonSerializer.Deserialize(element, AdapterProtocolJsonContext.Default.GetTypeInfo(value.GetType())!).Should().Be(value);
    }

    [Theory]
    [MemberData(nameof(NumericTelemetry))]
    public void A_numeric_value_in_discovered_metadata_and_in_a_snapshot_is_published_exactly(object value, string json)
    {
        var discovered = new DiscoveredDeviceMessage("dev-1", "acme", Metadata: new Dictionary<string, object> { ["v"] = value });
        var state = new DeviceStateMessage("dev-1", new Dictionary<string, object> { ["v"] = value });

        var frames = SessionProtocol.CreateSnapshotFrames(new SnapshotPayload([discovered], [state]));

        frames.Should().ContainSingle().Which.Payload!.Value.GetRawText().Should().Be(
            $$$"""{"devices":[{"externalId":"dev-1","vendor":"acme","metadata":{"v":{{{json}}}}}],"states":[{"externalId":"dev-1","telemetry":{"v":{{{json}}}}}]}""");
    }

    [Fact]
    public void A_telemetry_value_type_the_package_does_not_list_is_refused_as_in_a_trimmed_or_native_aot_adapter()
    {
        var state = new DeviceStateMessage("dev-1", new Dictionary<string, object> { ["since"] = TimeSpan.FromMinutes(5) });

        var publish = () => SessionProtocol.CreateData(state);

        publish.Should().Throw<NotSupportedException>().WithMessage("*'System.TimeSpan'*");
    }
}
