using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts.Devices;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Feeds;
using Reeve.PluginHost.Native.Tests.Suite;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginNative;
using Xunit;
using DeviceListResponse = Reeve.PluginHost.Protocol.Plugins.DeviceListResponse;
using DeviceMetadataAllResponse = Reeve.PluginHost.Protocol.Plugins.DeviceMetadataAllResponse;
using DeviceMetadataResponse = Reeve.PluginHost.Protocol.Plugins.DeviceMetadataResponse;

namespace Reeve.PluginHost.Native.Tests;

public sealed class DeviceTests(NativeBuild build) : BehaviourTests(build)
{
    private const string Device = "44444444-4444-4444-4444-444444444444";
    private const string Other = "66666666-6666-6666-6666-666666666666";
    private const string User = "55555555-5555-5555-5555-555555555555";
    private const string OneDevice = $$"""{"deviceId":"{{Device}}"}""";

    private const string Lamp = $$"""
        {
          "id": "{{Device}}", "sourceId": "lamp-7", "friendlyName": "Flurlampe", "deviceType": "Light", "availability": "Online",
          "freshness": "Fresh", "isControllable": true, "replacementRemoved": false, "excludeFromAverageTemperature": false, "silent": false,
          "capabilities": [], "recentCommands": [],
          "effectiveAccess": { "deviceId": "{{Device}}", "canView": true, "canControl": true, "resolutionSource": "Room", "isTimeRestricted": false, "isWithinAllowedWindow": true },
          "unmappedProperties": [
            { "key": "rssi", "displayName": "Signal", "valueType": "Number", "currentValue": -61, "isReadOnly": true },
            { "key": "power", "displayName": "Power", "valueType": "Number", "currentValue": 1.5, "isReadOnly": true },
            { "key": "led", "displayName": "LED", "valueType": "Enum", "currentValue": "on", "isReadOnly": false },
            { "key": "lock", "displayName": "Lock", "valueType": "Boolean", "currentValue": true, "isReadOnly": false },
            { "key": "times", "displayName": "Times", "valueType": "String", "currentValue": [1, { "at": "7" }], "isReadOnly": true }
          ]
        }
        """;

    private const string Command = """{"deviceType":"Light","values":[{"key":"light.isOn","kind":"Toggle","boolValue":true}]}""";

    private const string Result = $$"""
        { "commandLogId": "{{Other}}", "deviceId": "{{Device}}", "commandName": "light.isOn", "status": "Failed", "failureReason": "The lamp is offline.", "createdAtUtc": "2026-01-02T03:04:05+00:00" }
        """;

    [Fact]
    public async Task An_instance_reads_who_it_is_and_what_it_may_use() =>
        (await SameAsync(async plugin =>
        {
            plugin.Facades = [HostFacades.DevicesRead, HostFacades.ConnectionOwnership];
            plugin.Permissions = [PluginPermissions.DevicesRead];
            await plugin.StartAsync();
            await plugin.HostAsync("host.info");
        })).Should().Contain(line => line.Contains("connection.ownership") && line.Contains(Side.InstanceId.ToString()));

    [Theory]
    [InlineData("devices.list", "{}")]
    [InlineData("devices.list_for_user", $$"""{"userId":"{{User}}"}""")]
    public Task Devices_are_listed_with_everything_known_about_them(string operation, string request) =>
        AnsweredAsync(operation, request, DeviceTargets.Visible, ListOf<DeviceSummary>(), "Flurlampe");

    [Fact]
    public Task Devices_a_user_may_see_are_read_in_detail() =>
        AnsweredAsync(
            "devices.get_for_user",
            $$"""{"userId":"{{User}}","deviceIds":["{{Device}}","{{Other}}"]}""",
            DeviceTargets.Details,
            ListOf<DeviceDetail>(),
            "Flurlampe");

    [Fact]
    public Task A_device_is_read_in_detail() =>
        AnsweredAsync("devices.get", OneDevice, DeviceTargets.Get, new DeviceResponse(PoolContractJson.ToElement(NativeJson.Read<DeviceDetail>(Lamp))), "Flurlampe");

    [Fact]
    public Task A_device_that_does_not_exist_is_left_out_of_the_answer() =>
        AnsweredAsync("devices.get", OneDevice, DeviceTargets.Get, new DeviceResponse(null), "{}");

    [Fact]
    public Task Metadata_that_was_never_stored_is_left_out_of_the_answer() =>
        AnsweredAsync("devices.metadata.get", OneDevice, DeviceTargets.MetadataGet, new DeviceMetadataResponse(null), "{}");

    [Theory]
    [InlineData("devices.command", $$"""{"deviceId":"{{Device}}","command":{{Command}} }""", DeviceTargets.Command)]
    [InlineData("devices.command_for_user", $$"""{"userId":"{{User}}","deviceId":"{{Device}}","command":{{Command}} }""", DeviceTargets.Command)]
    [InlineData("devices.raw_properties", $$"""{"deviceId":"{{Device}}","properties":{"led":"off","levels":[1,2]} }""", DeviceTargets.RawProperties)]
    public Task A_command_answers_with_its_outcome(string operation, string request, string target) =>
        AnsweredAsync(operation, request, target, new DeviceCommandAnswer(PoolContractJson.ToElement(NativeJson.Read<DeviceCommandResult>(Result))), "The lamp is offline.");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task An_event_for_a_foreign_device_is_accepted_or_not(bool accepted) =>
        AnsweredAsync(
            "devices.contribute_event",
            $$"""{"deviceId":"{{Device}}","event":{"eventType":"button","payload":{"buttonIndex":2},"occurredAtUtc":"2026-01-02T03:04:05+00:00"},"observedAtUtc":"2026-01-02T03:04:06+00:00"}""",
            DeviceTargets.ContributeEvent,
            new ContributeEventResponse(accepted),
            accepted ? "true" : "false");

    [Fact]
    public Task Metadata_is_read_as_it_was_stored() =>
        AnsweredAsync("devices.metadata.get", OneDevice, DeviceTargets.MetadataGet, new DeviceMetadataResponse(JsonElement.Parse("""{"zone":[1,null,"Küche"]}""")), "Küche");

    [Fact]
    public Task Metadata_of_all_devices_is_read() =>
        AnsweredAsync(
            "devices.metadata.all",
            "{}",
            DeviceTargets.MetadataAll,
            new DeviceMetadataAllResponse(new Dictionary<Guid, JsonElement?> { [Guid.Parse(Device)] = JsonElement.Parse("""{"zone":"Küche"}"""), [Guid.Parse(Other)] = null }),
            "Küche");

    [Theory]
    [InlineData("devices.metadata.set", $$"""{"deviceId":"{{Device}}","metadata":{"zone":"attic"} }""", DeviceTargets.MetadataSet)]
    [InlineData("devices.metadata.set", OneDevice, DeviceTargets.MetadataSet)]
    [InlineData("devices.metadata.delete", OneDevice, DeviceTargets.MetadataDelete)]
    public Task Metadata_is_written(string operation, string request, string target) =>
        AnsweredAsync(operation, request, target, new { }, "{}");

    [Theory]
    [InlineData("devices.list", "{}", "devices.read")]
    [InlineData("devices.metadata.all", "{}", "devices.read")]
    [InlineData("devices.feed.subscribe", """{"feed":"State"}""", "devices.read")]
    [InlineData("devices.command", $$"""{"deviceId":"{{Device}}","command":{{Command}} }""", "devices.control")]
    [InlineData("devices.contribute_event", $$"""{"deviceId":"{{Device}}","event":{"eventType":"button","payload":{},"occurredAtUtc":"2026-01-02T03:04:05+00:00"} }""", "devices.events")]
    public async Task A_service_the_plugin_was_not_given_does_not_exist(string operation, string request, string service) =>
        (await SameAsync(async plugin =>
        {
            await plugin.StartAsync();
            await plugin.HostAsync(operation, request);
        })).Should().Contain(line => line.Contains($"SERVICE_UNAVAILABLE: The service '{service}'"));

    [Fact]
    public async Task A_refused_permission_is_named() =>
        (await SameAsync(async plugin =>
        {
            await StartAsync(plugin);
            plugin.Host.Answer(DeviceTargets.Command, _ => throw new PoolCallException(
                HostFaultCodes.PermissionDenied, "Denied.", new Dictionary<string, string> { [HostFaultData.Permission] = PluginPermissions.DevicesControl }));
            plugin.Host.Answer(DeviceTargets.MetadataSet, _ => throw new PoolCallException(HostFaultCodes.InvalidOperation, "The device belongs to another instance."));
            await plugin.HostAsync("devices.command", $$"""{"deviceId":"{{Device}}","command":{{Command}} }""");
            await plugin.HostAsync("devices.metadata.set", OneDevice);
        })).Should().Contain(line => line.Contains("PERMISSION_DENIED"))
            .And.Contain(line => line.Contains("INVALID_OPERATION: The device belongs to another instance."));

    [Fact]
    public async Task A_subscribed_feed_brings_the_states_once_until_it_is_ended() =>
        (await SameAsync(async plugin =>
        {
            await StartAsync(plugin);
            await plugin.HostAsync("devices.feed.subscribe", """{"feed":"State"}""");
            await plugin.HostAsync("devices.feed.subscribe", """{"feed":"State"}""");
            FeedState(plugin, 1, "first");
            await plugin.WaitForAsync("State of first");
            FeedState(plugin, 2, "second");
            await plugin.WaitForAsync("State of second");

            await plugin.HostAsync("devices.feed.unsubscribe", """{"feed":"State"}""");
            await plugin.HostAsync("devices.feed.subscribe", """{"feed":"Typed"}""");
            FeedState(plugin, 3, "third");
            FeedTyped(plugin, 1);
            await plugin.WaitForAsync("Light lamp-7");
            await plugin.HostAsync("devices.feed.unsubscribe", """{"feed":"Typed"}""");
        })).Where(line => line.StartsWith("log Information", StringComparison.Ordinal)).Skip(1).Should().Equal(
            """log Information State of first: {"on":true}""",
            """log Information State of second: {"on":true}""",
            """log Information Light lamp-7: {"brightness":40.5,"isOn":true}""");

    [Fact]
    public async Task A_state_the_plugin_fails_on_does_not_end_the_feed()
    {
        await using var plugin = await StartNativeAsync();
        await StartAsync(plugin);
        await plugin.HostAsync("devices.feed.subscribe", """{"feed":"State"}""");

        FeedState(plugin, 1, "broken");
        FeedState(plugin, 2, "next");

        await plugin.WaitForAsync("State of next");
        plugin.Lines.Should().Contain(line => line.StartsWith("log Warning") && line.Contains("The state is refused."));
    }

    private static DeviceListResponse ListOf<T>()
        where T : class =>
        new(PoolContractJson.ToElement<IReadOnlyCollection<T>>([NativeJson.Read<T>(Lamp)]));

    private static Task StartAsync(Side plugin)
    {
        plugin.Facades = [HostFacades.DevicesRead, HostFacades.DevicesControl, HostFacades.DeviceEvents];
        return plugin.StartAsync();
    }

    private static void FeedState(Side plugin, long sequence, string source) =>
        plugin.Feed(new FeedFrame(
            PoolFeedChannel.State,
            JsonSerializer.SerializeToUtf8Bytes(
                new StateSnapshotWire(Guid.Parse(Device), source, """{"on":true}""", DateTimeOffset.UnixEpoch, null, null),
                PoolFeedJson.Default.StateSnapshotWire),
            Side.BindingId,
            sequence));

    private static void FeedTyped(Side plugin, long version) =>
        plugin.Feed(new FeedFrame(
            PoolFeedChannel.Typed,
            JsonSerializer.SerializeToUtf8Bytes(
                new TypedSnapshotWire(
                    Guid.Parse(Device),
                    "lamp-7",
                    "Light",
                    true,
                    new Dictionary<string, JsonElement> { ["brightness"] = JsonElement.Parse("40.5"), ["isOn"] = JsonElement.Parse("true") },
                    DateTimeOffset.UnixEpoch,
                    Guid.Parse(Other),
                    version),
                PoolFeedJson.Default.TypedSnapshotWire),
            Side.BindingId,
            version));

    private async Task AnsweredAsync(string operation, string request, string target, object answer, string expected)
    {
        var lines = await SameAsync(async plugin =>
        {
            await StartAsync(plugin);
            plugin.Host.Answer(target, _ => answer);
            await plugin.HostAsync(operation, request);
        });
        lines.Should().Contain(line => line.StartsWith($"host {target} "));
        lines[^1].Should().Contain("\"status\":200").And.Contain(expected);
    }
}
