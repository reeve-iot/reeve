using AwesomeAssertions;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Xunit;

namespace Reeve.Adapters.Protocol.Tests.Session;

public class SessionDataKindExtensibilityTests
{
    [Fact]
    public void CreateData_Generic_StampsAnArbitraryDataKind_OnTheWire()
    {
        var payload = new DiscoveredDeviceMessage("ext-1", "acme");
        var env = SessionProtocol.CreateData(payload, "matterThreadStatus");

        env.Type.Should().Be(SessionFrameType.Data);
        env.DataKind.Should().Be("matterThreadStatus");

        var json = SessionProtocol.Serialize(env);
        json.Should().Contain("\"dataKind\":\"matterThreadStatus\"");
        json.Should().Contain("\"type\":\"data\"");
    }

    [Fact]
    public void Parse_RetainsAnUnknownDataKind_Verbatim_SoDownstreamCanRouteIt()
    {
        const string json =
            """{"messageId":"11111111-1111-1111-1111-111111111111","type":"data","dataKind":"matterBridgeFabricEvent","payload":{"externalId":"e"}}""";

        var result = SessionProtocol.Parse(json);

        result.IsSuccess.Should().BeTrue();
        result.Envelope!.Type.Should().Be(SessionFrameType.Data);
        result.Envelope.DataKind.Should().Be("matterBridgeFabricEvent");
    }

    [Fact]
    public void TryReadData_Generic_ReadsPayload_WhenDataKindMatches()
    {
        var payload = new DiscoveredDeviceMessage("ext-2", "acme", FriendlyName: "Lamp");
        var env = SessionProtocol.CreateData(payload, "matterThreadStatus");
        var round = SessionProtocol.Parse(SessionProtocol.Serialize(env)).Envelope!;

        var read = SessionProtocol.TryReadData<DiscoveredDeviceMessage>(round, "matterThreadStatus");

        read.IsSuccess.Should().BeTrue();
        read.Payload!.ExternalId.Should().Be("ext-2");
        read.Payload.FriendlyName.Should().Be("Lamp");
    }

    [Fact]
    public void TryReadData_MismatchedDataKind_ReturnsDefinedError_NeverThrows()
    {
        var env = SessionProtocol.CreateData(new DiscoveredDeviceMessage("e", "v"), "matterThreadStatus");

        var act = () => SessionProtocol.TryReadData<DiscoveredDeviceMessage>(env, "matterBridgeFabricEvent");
        act.Should().NotThrow();

        var read = SessionProtocol.TryReadData<DiscoveredDeviceMessage>(env, "matterBridgeFabricEvent");
        read.IsSuccess.Should().BeFalse();
        read.Error.Should().Be(SessionParseError.PayloadTypeMismatch);
    }

    [Fact]
    public void TryReadData_OnNonDataFrame_ReturnsDefinedError_NeverThrows()
    {
        var env = SessionProtocol.CreateCommand(new AdapterCommand("k", Guid.NewGuid()));

        var read = SessionProtocol.TryReadData<DeviceStateMessage>(env, SessionDataKinds.State);
        read.IsSuccess.Should().BeFalse();
        read.Error.Should().Be(SessionParseError.PayloadTypeMismatch);
    }

    [Fact]
    public void TryReadData_PayloadThatCannotBind_ReturnsDefinedError_NeverThrows()
    {
        const string json =
            """{"messageId":"11111111-1111-1111-1111-111111111111","type":"data","dataKind":"matterThreadStatus","payload":"not-an-object"}""";
        var env = SessionProtocol.Parse(json).Envelope!;

        var act = () => SessionProtocol.TryReadData<DiscoveredDeviceMessage>(env, "matterThreadStatus");
        act.Should().NotThrow();

        var read = SessionProtocol.TryReadData<DiscoveredDeviceMessage>(env, "matterThreadStatus");
        read.IsSuccess.Should().BeFalse();
        read.Error.Should().Be(SessionParseError.PayloadTypeMismatch);
    }

    [Fact]
    public void WellKnownOverloads_StillStampTheirCanonicalDataKinds()
    {
        SessionProtocol.CreateData(new DeviceStateMessage("e", new Dictionary<string, object> { ["on"] = true }))
            .DataKind.Should().Be(SessionDataKinds.State);
        SessionProtocol.CreateData(new DiscoveredDeviceMessage("e", "v"))
            .DataKind.Should().Be(SessionDataKinds.Discovered);
        SessionProtocol.CreateData(new AdapterHealthMessage("echo", "i", AdapterStatus.Online, "1", ["echo"]))
            .DataKind.Should().Be(SessionDataKinds.Health);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("+3")]
    public void Parse_NumericLeadingDataKind_IsRejected_SoTheDiscriminatorIsAlwaysAName(string numericKind)
    {
        var json =
            "{\"messageId\":\"11111111-1111-1111-1111-111111111111\",\"type\":\"data\",\"dataKind\":\"" + numericKind +
            "\",\"payload\":{\"externalId\":\"e\"}}";

        var result = SessionProtocol.Parse(json);
        result.IsSuccess.Should().BeTrue();
        result.Envelope!.DataKind.Should().BeNull();
    }

    [Fact]
    public void FrameTypeSet_IsUnchanged_RegressionTripwire()
    {
        var names = Enum.GetNames<SessionFrameType>();

        names.Should().BeEquivalentTo(new[]
        {
            "Hello", "HelloAck", "Heartbeat", "Ack", "Snapshot",
            "Data", "Command", "CommandResponse", "Reauth", "Close", "Error"
        }, options => options.WithStrictOrdering());
    }
}
