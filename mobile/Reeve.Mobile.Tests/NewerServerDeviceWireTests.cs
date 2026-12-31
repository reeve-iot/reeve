using System.Net;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class NewerServerDeviceWireTests
{
    private sealed class StubHttpMessageHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
    }

    private static string Device(string id, string descriptorType, string capabilities, string state) => $$"""
        {
          "id": "{{id}}", "sourceId": "src-{{id[..4]}}", "friendlyName": "Device {{id[..4]}}",
          "deviceType": "{{descriptorType}}", "availability": "Online", "freshness": "fresh", "isControllable": true,
          "effectiveAccess": { "deviceId": "{{id}}", "canView": true, "canControl": true,
            "resolutionSource": "RolePermissions", "isTimeRestricted": false, "isWithinAllowedWindow": true },
          "unmappedProperties": [],
          "availabilityDescriptor": { "deviceType": "{{descriptorType}}", "capabilities": [{{capabilities}}] },
          "canonicalState": { {{state}} }
        }
        """;

    private const string IsOnCapability = """{ "key": "light.isOn", "kind": "Toggle", "controllable": true, "label": "Is on" }""";
    private const string IsOnState = """ "light.isOn": { "kind": "Toggle", "toggle": true } """;

    private static async Task<IReadOnlyCollection<TypedDeviceSummaryResponse>> ReadListAsync(params string[] devices)
    {
        using var httpClient = new HttpClient(new StubHttpMessageHandler($"[{string.Join(",", devices)}]"));
        return await new ReeveApiClient(httpClient, new FakeSessionManager()).GetDevicesAsync();
    }

    [Fact]
    public async Task A_capability_kind_this_build_does_not_know_drops_only_that_capability_and_its_value()
    {
        var newer = Device("11111111-1111-1111-1111-111111111111", "Light",
            IsOnCapability + """, { "key": "light.aura", "kind": "AuraField", "controllable": true, "label": "Aura" }""",
            IsOnState + """, "light.aura": { "kind": "AuraField", "text": "calm" } """);
        var plain = Device("22222222-2222-2222-2222-222222222222", "Light", IsOnCapability, IsOnState);

        var devices = await ReadListAsync(newer, plain);

        devices.Should().HaveCount(2);
        var first = devices.First();
        first.AvailabilityDescriptor!.Capabilities.Select(c => c.Key).Should().Equal("light.isOn");
        first.CanonicalState!.Keys.Should().Equal("light.isOn");
        first.CanonicalState["light.isOn"]!.Toggle.Should().BeTrue();
        devices.Last().AvailabilityDescriptor!.Capabilities.Should().ContainSingle();
    }

    [Fact]
    public async Task A_device_type_this_build_does_not_know_reads_as_unknown_and_keeps_the_rest_of_the_list()
    {
        var newer = Device("33333333-3333-3333-3333-333333333333", "Hologram", IsOnCapability, IsOnState);
        var plain = Device("44444444-4444-4444-4444-444444444444", "Light", IsOnCapability, IsOnState);

        var devices = await ReadListAsync(newer, plain);

        devices.Select(d => d.AvailabilityDescriptor!.DeviceType).Should().Equal(DeviceType.Unknown, DeviceType.Light);
        devices.First().AvailabilityDescriptor!.Capabilities.Should().ContainSingle();
    }

    [Fact]
    public async Task A_tile_visibility_this_build_does_not_know_reads_as_auto_and_keeps_the_rest_of_the_list()
    {
        static string WithTile(string device, string visibility) => device.TrimEnd().TrimEnd('}')
            + $$""", "basicTilePreferences": { "quickAction": "auto", "stateLine": "auto", "visibility": "{{visibility}}" } }""";
        var newer = WithTile(Device("66666666-6666-6666-6666-666666666666", "Light", IsOnCapability, IsOnState), "pinnedToTop");
        var plain = WithTile(Device("77777777-7777-7777-7777-777777777777", "Light", IsOnCapability, IsOnState), "hidden");

        var devices = await ReadListAsync(newer, plain);

        devices.Select(d => d.BasicTilePreferences!.Visibility).Should().Equal(BasicTileVisibility.Auto, BasicTileVisibility.Hidden);
    }

    [Fact]
    public void A_state_frame_with_a_newer_kind_keeps_the_values_this_build_knows()
    {
        var options = TolerantDeviceWire.Apply(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        const string frame = """
            { "deviceId": "55555555-5555-5555-5555-555555555555", "state": null,
              "capturedAtUtc": "2026-11-19T10:00:00Z", "lastSeenAtUtc": "2026-11-19T10:00:00Z", "freshness": "fresh",
              "deviceType": "Light",
              "canonicalState": { "light.isOn": { "kind": "Toggle", "toggle": false }, "light.aura": { "kind": "AuraField" } },
              "sourceCanonicalState": { "light.aura": { "kind": "AuraField" } } }
            """;

        var change = JsonSerializer.Deserialize<DeviceStateChangedEvent>(frame, options)!;

        change.CanonicalState!.Keys.Should().Equal("light.isOn");
        change.SourceCanonicalState.Should().BeEmpty();
    }

    [Fact]
    public void A_definition_frame_with_a_newer_kind_keeps_the_frame()
    {
        var options = TolerantDeviceWire.Apply(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        const string frame = """
            { "deviceId": "55555555-5555-5555-5555-555555555555", "deviceType": "Light",
              "availabilityDescriptor": { "deviceType": "Hologram", "capabilities": [
                { "key": "light.aura", "kind": "AuraField", "controllable": false, "label": "Aura" } ] },
              "sources": [] }
            """;

        var change = JsonSerializer.Deserialize<DeviceDefinitionChangedEvent>(frame, options)!;

        change.AvailabilityDescriptor!.DeviceType.Should().Be(DeviceType.Unknown);
        change.AvailabilityDescriptor.Capabilities.Should().BeEmpty();
    }

    [Fact]
    public void A_descriptor_and_state_written_with_the_tolerant_options_read_back_unchanged()
    {
        var options = TolerantDeviceWire.Apply(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
            [new CapabilityAvailability("light.brightness", CapabilityKind.Number, true, "Brightness", Unit: "%", Min: 0, Max: 100)]);
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> state = new Dictionary<string, CanonicalCapabilityStateValue?>
        {
            ["light.brightness"] = new(CapabilityKind.Number, Number: 40),
            ["light.isOn"] = null,
        };

        var descriptorBack = JsonSerializer.Deserialize<CapabilityAvailabilityDescriptor>(JsonSerializer.Serialize(descriptor, options), options)!;
        var stateBack = JsonSerializer.Deserialize<IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>>(JsonSerializer.Serialize(state, options), options)!;

        descriptorBack.DeviceType.Should().Be(DeviceType.Light);
        descriptorBack.Capabilities.Should().ContainSingle().Which.Should().BeEquivalentTo(descriptor.Capabilities[0]);
        stateBack.Should().BeEquivalentTo(state);
    }
}
