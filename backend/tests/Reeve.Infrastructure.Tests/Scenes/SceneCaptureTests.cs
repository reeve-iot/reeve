using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Scenes;
using Reeve.PluginAbstractions.Devices;
using Xunit;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;
using IDeviceService = Reeve.Application.Devices.IDeviceService;

namespace Reeve.Infrastructure.Tests.Scenes;

public sealed class SceneCaptureTests
{
    private static readonly Guid UserId = Guid.NewGuid();
    private static readonly Guid DeviceId = Guid.NewGuid();

    [Fact]
    public async Task A_captured_value_names_its_kind_as_the_string_the_editor_parses()
    {
        var definition = await CaptureThermostat();

        var action = definition.Actions.Single(a => a.CapabilityKey == "climate.targetTemperature");
        using var json = JsonDocument.Parse(action.TargetValueJson);

        json.RootElement.GetProperty("kind").GetString().Should().Be(nameof(CapabilityKind.Number));
        json.RootElement.GetProperty("numberValue").GetDouble().Should().Be(21.5);
    }

    [Fact]
    public async Task Configuration_and_diagnostic_capabilities_are_left_out_of_a_capture()
    {
        var definition = await CaptureThermostat();

        definition.Actions.Select(a => a.CapabilityKey).Should().Equal("climate.targetTemperature");
    }

    [Fact]
    public async Task A_cover_is_captured_by_its_position_and_tilt_not_by_the_command_it_last_ran()
    {
        var definition = await Capture(Detail("Cover", DeviceType.Cover,
            [
                new("cover.position", CapabilityKind.Number, Controllable: true, Label: "Position"),
                new("cover.state", CapabilityKind.Enum, Controllable: true, Label: "State"),
                new("cover.moving", CapabilityKind.Toggle, Controllable: true, Label: "Moving"),
                new("cover.tiltAngle", CapabilityKind.Number, Controllable: true, Label: "Tilt"),
            ],
            new()
            {
                ["cover.position"] = new(CapabilityKind.Number, Number: 75),
                ["cover.state"] = new(CapabilityKind.Enum, Text: "stop"),
                ["cover.moving"] = new(CapabilityKind.Toggle, Toggle: false),
                ["cover.tiltAngle"] = new(CapabilityKind.Number, Number: 30),
            }));

        definition.Actions.Select(a => a.CapabilityKey).Should().Equal("cover.position", "cover.tiltAngle");
    }

    [Fact]
    public async Task A_cover_with_a_position_is_not_also_captured_as_open()
    {
        var definition = await Capture(Detail("Cover", DeviceType.Cover,
            [
                new("cover.position", CapabilityKind.Number, Controllable: true, Label: "Position"),
                new("cover.state", CapabilityKind.Enum, Controllable: true, Label: "State"),
            ],
            new()
            {
                ["cover.position"] = new(CapabilityKind.Number, Number: 75),
                ["cover.state"] = new(CapabilityKind.Enum, Text: "open"),
            }));

        definition.Actions.Select(a => a.CapabilityKey).Should().Equal("cover.position");
    }

    [Theory]
    [InlineData("close", true)]
    [InlineData("open", true)]
    [InlineData("stop", false)]
    [InlineData("opening", false)]
    [InlineData("closing", false)]
    public async Task A_cover_without_a_position_is_captured_by_its_resting_state_only(string token, bool captured)
    {
        var definition = await Capture(Detail("Cover", DeviceType.Cover,
            [
                new("cover.position", CapabilityKind.Number, Controllable: true, Label: "Position"),
                new("cover.state", CapabilityKind.Enum, Controllable: true, Label: "State"),
            ],
            new()
            {
                ["cover.position"] = null,
                ["cover.state"] = new(CapabilityKind.Enum, Text: token),
            }));

        definition.Actions.Select(a => a.CapabilityKey).Should().Equal(captured ? ["cover.state"] : []);
    }

    [Theory]
    [InlineData("Vacuum", DeviceType.Vacuum, "vacuum.command", "start")]
    [InlineData("MediaPlayer", DeviceType.MediaPlayer, "mediaplayer.command", "play")]
    [InlineData("Valve", DeviceType.Valve, "valve.state", "stopped")]
    [InlineData("Chime", DeviceType.Chime, "chime.command", "play")]
    [InlineData("Appliance", DeviceType.Appliance, "appliance.command", "start")]
    [InlineData("AirPurifier", DeviceType.AirPurifier, "airpurifier.command", "reset_hepa_filter")]
    public async Task A_command_with_no_resting_token_is_never_captured(
        string deviceType, DeviceType canonicalType, string key, string token)
    {
        var definition = await Capture(Detail(deviceType, canonicalType,
            [new(key, CapabilityKind.Enum, Controllable: true, Label: "Command")],
            new() { [key] = new(CapabilityKind.Enum, Text: token) }));

        definition.Actions.Should().BeEmpty();
    }

    [Fact]
    public async Task On_off_and_mode_state_is_still_captured()
    {
        var definition = await Capture(Detail("Fan", DeviceType.Fan,
            [
                new("fan.isOn", CapabilityKind.Toggle, Controllable: true, Label: "Power"),
                new("fan.fanMode", CapabilityKind.Enum, Controllable: true, Label: "Mode"),
            ],
            new()
            {
                ["fan.isOn"] = new(CapabilityKind.Toggle, Toggle: true),
                ["fan.fanMode"] = new(CapabilityKind.Enum, Text: "high"),
            }));

        definition.Actions.Select(a => a.CapabilityKey).Should().Equal("fan.isOn", "fan.fanMode");
    }

    [Fact]
    public async Task Controllable_channel_members_are_captured_per_channel_and_readings_are_not()
    {
        var definition = await Capture(Detail("Appliance", DeviceType.Appliance,
            [
                new("appliance.channels", CapabilityKind.Channel, Controllable: true, Label: "Channels")
                {
                    Channels =
                    [
                        new ChannelDeclaration(0, "f", "Fridge")
                        {
                            Members =
                            [
                                new("targetTemperature", true, 2, 8, 1), new("currentTemperature", false), new("isOn", true),
                            ],
                        },
                        new ChannelDeclaration(1, "z", "Freezer") { Members = [new("targetTemperature", false)] },
                    ],
                },
            ],
            new()
            {
                ["appliance.channels[0].targetTemperature"] = new(CapabilityKind.Number, Number: 4),
                ["appliance.channels[0].currentTemperature"] = new(CapabilityKind.Number, Number: 5),
                ["appliance.channels[0].isOn"] = new(CapabilityKind.Toggle, Toggle: true),
                ["appliance.channels[1].targetTemperature"] = new(CapabilityKind.Number, Number: -18),
            }));

        definition.Actions.Select(a => a.CapabilityKey).Should().BeEquivalentTo(
            ["appliance.channels[0].targetTemperature", "appliance.channels[0].isOn"]);
    }

    [Fact]
    public async Task An_outlet_channel_is_captured_with_its_brightness()
    {
        var definition = await Capture(Detail("Outlet", DeviceType.Outlet,
            [
                new("outlet.channels", CapabilityKind.Channel, Controllable: true, Label: "Channels")
                {
                    Channels = [new ChannelDeclaration(0, "p", "Plug") { Members = [new("isOn", true), new("brightness", true, 0, 100, 1)] }],
                },
            ],
            new()
            {
                ["outlet.channels[0].isOn"] = new(CapabilityKind.Toggle, Toggle: true),
                ["outlet.channels[0].brightness"] = new(CapabilityKind.Number, Number: 40),
            }));

        definition.Actions.Select(a => a.CapabilityKey).Should().BeEquivalentTo(
            ["outlet.channels[0].isOn", "outlet.channels[0].brightness"]);
    }

    [Fact]
    public async Task An_EV_charger_is_captured_by_its_charging_switch_and_mode_not_by_its_limit_or_readings()
    {
        var definition = await Capture(Detail("EvCharger", DeviceType.EvCharger,
            [
                new("evcharger.chargingEnabled", CapabilityKind.Toggle, Controllable: true, Label: "Charging"),
                new("evcharger.maximumChargeCurrent", CapabilityKind.Number, Controllable: true, Label: "Limit"),
                new("evcharger.power", CapabilityKind.Number, Controllable: false, Label: "Power"),
                new("evcharger.mode", CapabilityKind.OpenEnum, Controllable: true, Label: "Mode"),
            ],
            new()
            {
                ["evcharger.chargingEnabled"] = new(CapabilityKind.Toggle, Toggle: true),
                ["evcharger.maximumChargeCurrent"] = new(CapabilityKind.Number, Number: 16),
                ["evcharger.power"] = new(CapabilityKind.Number, Number: 7400),
                ["evcharger.mode"] = new(CapabilityKind.OpenEnum, Text: "Manual"),
            }));

        definition.Actions.Select(a => a.CapabilityKey).Should().BeEquivalentTo("evcharger.chargingEnabled", "evcharger.mode");
    }

    [Fact]
    public async Task A_boosting_water_heater_is_captured_without_its_boost_or_duration()
    {
        var definition = await Capture(Detail("WaterHeater", DeviceType.WaterHeater,
            [
                new("waterheater.boost", CapabilityKind.Toggle, Controllable: true, Label: "Boost"),
                new("waterheater.boostDuration", CapabilityKind.Number, Controllable: true, Label: "Boost duration"),
                new("waterheater.targetTemperature", CapabilityKind.Number, Controllable: true, Label: "Target"),
            ],
            new()
            {
                ["waterheater.boost"] = new(CapabilityKind.Toggle, Toggle: true),
                ["waterheater.boostDuration"] = new(CapabilityKind.Number, Number: 3600),
                ["waterheater.targetTemperature"] = new(CapabilityKind.Number, Number: 55),
            }));

        definition.Actions.Select(a => a.CapabilityKey).Should().Equal("waterheater.targetTemperature");
    }

    private static Task<SceneDefinitionResponse> CaptureThermostat() => Capture(ThermostatDetail());

    private static Task<SceneDefinitionResponse> Capture(TypedDeviceDetailResponse device) =>
        SceneServiceFor(device).GenerateSceneDefinitionFromCurrentStateAsync(
            UserId, new SceneDefinitionRequest(new[] { DeviceId }), CancellationToken.None);

    private static SceneService SceneServiceFor(TypedDeviceDetailResponse device)
    {
        var deviceService = Substitute.For<IDeviceService>();
        deviceService.GetTypedDeviceAsync(UserId, DeviceId, Arg.Any<CancellationToken>()).Returns(device);

        return new SceneService(
            CreateDb(), StoredViews.Devices(CreateDb()), StoredViews.HeldObjects(CreateDb()),
            NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), Substitute.For<ISystemClock>(), deviceService, Substitute.For<IAuditWriter>(),
            findings: Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(),
            modelFindingQuery: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingQuery>(),
            scopeFactory: Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>());
    }

    private static TypedDeviceDetailResponse ThermostatDetail() =>
        Detail("Climate", DeviceType.Climate,
            new[]
            {
                new CapabilityAvailability("climate.targetTemperature", CapabilityKind.Number, Controllable: true, Label: "Target"),
                new CapabilityAvailability("climate.localTemperatureCalibration", CapabilityKind.Number, Controllable: true, Label: "Calibration"),
                new CapabilityAvailability("climate.workdaysSchedule", CapabilityKind.Text, Controllable: true, Label: "Schedule"),
                new CapabilityAvailability("climate.batteryLevel", CapabilityKind.Number, Controllable: true, Label: "Battery"),
                new CapabilityAvailability("climate.currentTemperature", CapabilityKind.Number, Controllable: false, Label: "Current"),
            },
            new()
            {
                ["climate.targetTemperature"] = new(CapabilityKind.Number, Number: 21.5),
                ["climate.localTemperatureCalibration"] = new(CapabilityKind.Number, Number: -1),
                ["climate.workdaysSchedule"] = new(CapabilityKind.Text, Text: "06:00/21 22:00/17"),
                ["climate.batteryLevel"] = new(CapabilityKind.Number, Number: 80),
                ["climate.currentTemperature"] = new(CapabilityKind.Number, Number: 20),
            });

    private static TypedDeviceDetailResponse Detail(
        string deviceType, DeviceType canonicalType, IReadOnlyList<CapabilityAvailability> capabilities,
        Dictionary<string, CanonicalCapabilityStateValue?> state) =>
        new(DeviceId, "zigbee/0x01", "Device", deviceType, "Online",
            RoomId: null, RoomName: null, CategoryId: null, CategoryKey: null, CategoryName: null,
            CapturedAtUtc: null, LastSeenAtUtc: null, Freshness: "Fresh", State: null, IsControllable: true,
            Capabilities: [],
            EffectiveAccess: new EffectiveDeviceAccessResponse(
                DeviceId, CanView: true, CanControl: true, ResolutionSource: "test", OverrideMode: null),
            UnmappedProperties: [], RecentCommands: [],
            AvailabilityDescriptor: new CapabilityAvailabilityDescriptor(canonicalType, capabilities),
            CanonicalState: state);

    private static ReeveDbContext CreateDb() => new(
        new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);
}
