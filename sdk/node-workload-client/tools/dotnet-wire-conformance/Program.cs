using System.Text.Json;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Adapters.Protocol.MockGateway;

var mode = args.Length > 0 ? args[0] : "fixtures";

switch (mode)
{
    case "fixtures":
        EmitFixtures();
        return 0;
    case "gateway":
        await RunGatewayAsync();
        return 0;
    default:
        Console.Error.WriteLine($"unknown mode '{mode}' (expected 'fixtures' or 'gateway')");
        return 2;
}

static void EmitFixtures()
{
    var hello = SessionProtocol.CreateHello(new HelloFrame(
        InstanceId: "6f9619ff-8b86-d011-b42d-00cf4fc964ff",
        AppVersion: "1.2.3",
        SpecHash: "spec-hash",
        Protocol: new ProtocolRange("1", "1"),
        ApiSchema: "schema-v1"));

    var helloNoSchema = SessionProtocol.CreateHello(new HelloFrame(
        "6f9619ff-8b86-d011-b42d-00cf4fc964ff", "1.2.3", "spec-hash", new ProtocolRange("1", "1")));

    var dataState = SessionProtocol.CreateData(new DeviceStateMessage(
        ExternalId: "dev-1",
        Telemetry: new Dictionary<string, object> { ["level"] = 42, ["on"] = true }));

    var dataDiscovered = SessionProtocol.CreateData(new DiscoveredDeviceMessage(
        ExternalId: "dev-1", Vendor: "acme", FriendlyName: "Lamp"));

    var dataHealth = SessionProtocol.CreateData(new AdapterHealthMessage(
        AdapterType: "echo", InstanceId: "inst-1", Status: AdapterStatus.Online,
        Version: "1", Capabilities: new[] { "echo" }));

    var dataOpenKind = SessionProtocol.CreateData(
        new DiscoveredDeviceMessage(ExternalId: "thread-1", Vendor: "matter"),
        "matterThreadStatus");

    var dataMatterBridge = SessionProtocol.CreateData(
        new { correlationId = "88888888-8888-8888-8888-888888888888", sceneId = "99999999-9999-9999-9999-999999999999", fabricIndex = 1 },
        "matterBridgeSceneActivate");

    var ack = SessionProtocol.CreateAck("orig-123");
    var heartbeat = SessionProtocol.CreateHeartbeat();
    var snapshot = SessionProtocol.CreateSnapshot(new SnapshotPayload(
        new[] { new DiscoveredDeviceMessage("dev-1", "acme") },
        new[] { new DeviceStateMessage("dev-1", new Dictionary<string, object> { ["on"] = false }) }));
    var commandResponse = SessionProtocol.CreateCommandResponse(new AdapterCommandResponse(
        CorrelationId: Guid.Parse("11111111-2222-3333-4444-555555555555"), Success: true));

    var fixtures = new Dictionary<string, string>
    {
        ["hello"] = SessionProtocol.Serialize(hello),
        ["helloNoSchema"] = SessionProtocol.Serialize(helloNoSchema),
        ["dataState"] = SessionProtocol.Serialize(dataState),
        ["dataDiscovered"] = SessionProtocol.Serialize(dataDiscovered),
        ["dataHealth"] = SessionProtocol.Serialize(dataHealth),
        ["dataOpenKind"] = SessionProtocol.Serialize(dataOpenKind),
        ["dataMatterBridge"] = SessionProtocol.Serialize(dataMatterBridge),
        ["ack"] = SessionProtocol.Serialize(ack),
        ["heartbeat"] = SessionProtocol.Serialize(heartbeat),
        ["snapshot"] = SessionProtocol.Serialize(snapshot),
        ["commandResponse"] = SessionProtocol.Serialize(commandResponse),
    };

    Console.WriteLine(JsonSerializer.Serialize(fixtures));
}

static async Task RunGatewayAsync()
{
    await using var gateway = await KestrelMockGateway.StartAsync(new MockGatewayOptions
    {
        HeartbeatSeconds = 25,
    });

    Console.WriteLine($"GATEWAY_URL={gateway.GatewayUrl}");
    Console.Out.Flush();

    using var stdin = Console.OpenStandardInput();
    var buffer = new byte[16];
    try
    {
        while (await stdin.ReadAsync(buffer) > 0)
        {
        }
    }
    catch
    {
    }
}
