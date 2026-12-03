using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

public sealed class PoolContractJsonTests
{
    private static readonly Guid Id = Guid.Parse("0b9f6c34-8e1a-4d52-a7c3-5e2d9b1f4a68");
    private static readonly Guid UserId = Guid.Parse("7c1d2e3f-4a5b-4c6d-8e7f-9a0b1c2d3e4f");
    private static readonly DateTimeOffset At = new(2026, 12, 2, 9, 15, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions HttpApi = new(JsonSerializerDefaults.Web);

    [Fact]
    public void A_device_summary_survives_the_wire_with_the_json_the_http_api_gives()
    {
        var summary = new TypedDeviceSummaryResponse(
            Id, "src-1", "Lamp", "Light", "Online", UserId, "Hall", Id, "lighting", "Lighting", At, At, "Fresh", true,
            new EffectiveDeviceAccessResponse(Id, true, true, "role", null),
            [
                new UnmappedPropertyResponse("a", "A", "string", "text", null, null, null, false, null, null),
                new UnmappedPropertyResponse("b", "B", "number", 4.5, null, 0, 10, true, "W", "watts"),
                new UnmappedPropertyResponse("c", "C", "boolean", true, ["x"], null, null, false, null, null),
            ],
            [new DeviceCapabilityResponse("isOn", "On", "Lamp", true, null, null)],
            new CapabilityAvailabilityDescriptor(DeviceType.Light, [new CapabilityAvailability("isOn", CapabilityKind.Toggle, true, "On")]),
            new Dictionary<string, CanonicalCapabilityStateValue?>
            {
                ["isOn"] = new(CapabilityKind.Toggle, Toggle: true),
                ["tokens"] = new(CapabilityKind.TokenSet) { Tokens = ["a", "b"] },
                ["none"] = null,
            },
            "reeve.demo", "Demo")
        {
            LocationSubject = new DeviceLocationSubject(UserId, default, "Phone"),
            LastEvent = new DeviceLastEventResponse(At, 2),
            BasicTilePreferences = new BasicTilePreferencesDto("isOn", BasicTileStateLineDto.FromKeys(["isOn"]), BasicTileVisibility.Hidden),
        };

        AssertSurvives(summary);
    }

    [Fact]
    public void A_device_detail_survives_the_wire_with_the_json_the_http_api_gives()
    {
        var detail = new TypedDeviceDetailResponse(
            Id, "src-1", "Lamp", "Light", "Online", null, null, null, null, null, At, null, "Fresh",
            JsonDocument.Parse("""{"isOn":true}""").RootElement.Clone(), true,
            [new DeviceCapabilityResponse("isOn", "On", null, true, null, ["a"])],
            new EffectiveDeviceAccessResponse(Id, true, false, "role", "view", true, false),
            [new UnmappedPropertyResponse("n", "N", "number", 3, null, null, null, false, null, null)],
            [new DeviceCommandLogResponse(Id, "set", "Completed", "{}", null, At, At)])
        {
            FreshnessTtlSecondsOverride = 30,
            ReplacedByDeviceId = UserId,
        };

        AssertSurvives(detail);
    }

    [Fact]
    public void A_device_command_response_survives_the_wire_with_the_json_the_http_api_gives()
    {
        AssertSurvives(new DeviceCommandResponse(Id, UserId, "set", "Failed", "offline", At, null));
    }

    [Fact]
    public void A_canonical_command_request_with_every_value_shape_survives_the_wire_with_the_json_the_http_api_gives()
    {
        var request = new CanonicalDeviceCommandRequest(
            DeviceType.Light,
            [
                DeviceCommandValue.Toggle("isOn", true),
                DeviceCommandValue.Enum("mode", "heat"),
                DeviceCommandValue.Number("brightness", 42.5),
                DeviceCommandValue.Text("label", "hello"),
                DeviceCommandValue.OpenEnum("effect", "rainbow"),
                DeviceCommandValue.TokenSet("areas", ["kitchen", "hall"]),
                DeviceCommandValue.Color("color", new ColorValue(10, 20, 30)),
            ]);

        AssertSurvives(request);
    }

    [Fact]
    public void A_scene_summary_survives_the_wire_with_the_json_the_http_api_gives()
    {
        var scene = new SceneSummaryResponse(Id, "Evening", "Dim", "moon", "#fff", true, 3, At, At, At)
        {
            ModelFindingCount = 1,
            MissingDeviceActionCount = 2,
        };

        AssertSurvives(scene);
    }

    [Fact]
    public void Json_that_does_not_bind_is_refused_with_value_not_carried_and_the_type_name()
    {
        var notAScene = JsonDocument.Parse("""{"id":"not-a-guid"}""").RootElement;

        var bind = () => PoolContractJson.FromElement<SceneSummaryResponse>(notAScene);

        bind.Should().Throw<PoolCallException>()
            .Where(error => error.Code == PluginCallCodes.ValueNotCarried && error.Message.Contains(nameof(SceneSummaryResponse)));
    }

    [Fact]
    public void Json_null_is_refused_with_value_not_carried_and_the_type_name()
    {
        var bind = () => PoolContractJson.FromElement<SceneSummaryResponse>(JsonDocument.Parse("null").RootElement);

        bind.Should().Throw<PoolCallException>()
            .Where(error => error.Code == PluginCallCodes.ValueNotCarried && error.Message.Contains(nameof(SceneSummaryResponse)));
    }

    [Fact]
    public void An_undefined_element_is_refused_with_value_not_carried_and_the_type_name()
    {
        var bind = () => PoolContractJson.FromElement<SceneSummaryResponse>(default);

        bind.Should().Throw<PoolCallException>()
            .Where(error => error.Code == PluginCallCodes.ValueNotCarried && error.Message.Contains(nameof(SceneSummaryResponse)));
    }

    [Fact]
    public void A_type_the_contract_does_not_carry_is_refused_with_its_name()
    {
        var write = () => PoolContractJson.ToElement(new Version(1, 2));
        var read = () => PoolContractJson.FromElement<SceneResponse>(JsonDocument.Parse("{}").RootElement);

        write.Should().Throw<InvalidOperationException>().Where(error => error.Message.Contains(nameof(Version)));
        read.Should().Throw<InvalidOperationException>().Where(error => error.Message.Contains(nameof(SceneResponse)));
    }

    [Fact]
    public void The_collections_the_facades_carry_survive_the_wire_with_the_json_the_http_api_gives()
    {
        var summary = new TypedDeviceSummaryResponse(
            Id, "src-1", "Lamp", "Light", "Online", null, null, null, null, null, null, null, "Fresh", false,
            new EffectiveDeviceAccessResponse(Id, true, true, "role", null), [])
        {
            LastEvent = new DeviceLastEventResponse(At, null),
        };
        var detail = new TypedDeviceDetailResponse(
            Id, "src-1", "Lamp", "Light", "Online", null, null, null, null, null, null, null, "Fresh", null, false, [],
            new EffectiveDeviceAccessResponse(Id, true, true, "role", null), [], []);
        var scene = new SceneSummaryResponse(Id, "Evening", null, null, null, false, 0, null, At, At);

        AssertSurvives<IReadOnlyCollection<TypedDeviceSummaryResponse>>([summary, summary]);
        AssertSurvives<IReadOnlyCollection<TypedDeviceDetailResponse>>([detail]);
        AssertSurvives<IReadOnlyCollection<SceneSummaryResponse>>([scene]);
        AssertSurvives<IReadOnlyCollection<SceneSummaryResponse>>([]);
    }

    private static void AssertSurvives<T>(T value)
    {
        var expected = JsonSerializer.Serialize(value, HttpApi);

        var element = PoolContractJson.ToElement(value);
        var read = PoolContractJson.FromElement<T>(element);

        element.GetRawText().Should().Be(expected);
        PoolContractJson.ToElement(read).GetRawText().Should().Be(expected);
    }
}
