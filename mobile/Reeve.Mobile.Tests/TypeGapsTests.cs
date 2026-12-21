using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.Household;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.ViewModels;
using Reeve.Mobile.Core.ViewModels.Controls;
using Xunit;

namespace Reeve.Mobile.Tests;

public sealed class TypeGapsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    private static CanonicalCapabilityStateValue Toggle(bool on) => new(CapabilityKind.Toggle, Toggle: on);

    private static CanonicalCapabilityStateValue Number(double n) => new(CapabilityKind.Number, Number: n);

    private static CanonicalCapabilityStateValue Token(string text) => new(CapabilityKind.Enum, Text: text);

    private static TypedDeviceDetailResponse Detail(
        string deviceType,
        DeviceType descriptorType,
        CapabilityAvailability[] capabilities,
        params (string Key, CanonicalCapabilityStateValue Value)[] state)
    {
        var map = new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in state)
        {
            map[key] = value;
        }

        return TestData.CreateSwitchDeviceDetail(Guid.NewGuid(), gangCount: 0) with
        {
            DeviceType = deviceType,
            AvailabilityDescriptor = new CapabilityAvailabilityDescriptor(descriptorType, capabilities),
            CanonicalState = map,
        };
    }

    private static DeviceTileState Tile(TypedDeviceDetailResponse detail) => DeviceTileState.From(detail.ToSummary(), Now);

    private static CapabilityAvailability Cap(string key, CapabilityKind kind, bool controllable = false, string? unit = null, double? min = null, double? max = null) =>
        new(key, kind, controllable, key, Unit: unit, Min: min, Max: max);

    private static CapabilityAvailability Cabinets(params ChannelDeclaration[] channels) =>
        new("appliance.channels", CapabilityKind.Channel, true, "Channels") { Channels = channels };

    private static ChannelDeclaration Declared(int number, string label, bool controllable, params ChannelMemberDeclaration[] members) =>
        new(number, null, label, controllable) { Members = members };

    private static ChannelDeclaration Cabinet(int number, string label, double min, double max, double step) =>
        Declared(number, label, true,
            new ChannelMemberDeclaration("targetTemperature", true, min, max, step),
            new ChannelMemberDeclaration("currentTemperature", false));

    private static TypedDeviceDetailResponse Refrigerator() => Detail(
        "Appliance", DeviceType.Appliance,
        [Cabinets(Cabinet(1, "Fridge", 2, 8, 0.5), Cabinet(2, "Freezer", -24, -16, 1))],
        ("appliance.channels[1].targetTemperature", Number(4)),
        ("appliance.channels[1].currentTemperature", Number(3.8)),
        ("appliance.channels[2].targetTemperature", Number(-18)),
        ("appliance.channels[2].currentTemperature", Number(-18.4)));

    private static TypedDeviceDetailResponse Cooktop(int on) => Detail(
        "Appliance", DeviceType.Appliance,
        [
            Cap("appliance.isOn", CapabilityKind.Toggle),
            new CapabilityAvailability("appliance.channels", CapabilityKind.Channel, true, "Channels")
            {
                Channels = Enumerable.Range(1, 4)
                    .Select(n => Declared(n, $"Zone {n}", false, new ChannelMemberDeclaration("isOn", false)))
                    .ToArray(),
            },
        ],
        [("appliance.isOn", Toggle(true)), .. Enumerable.Range(1, 4).Select(n => ($"appliance.channels[{n}].isOn", Toggle(n <= on)))]);

    private static TypedDeviceDetailResponse DimmableOutlet(params int[] sockets) => Detail(
        "Outlet", DeviceType.Outlet,
        [
            new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, true, "Channels")
            {
                Channels = sockets
                    .Select(n => Declared(n, $"Socket {n}", true,
                        new ChannelMemberDeclaration("isOn", true),
                        new ChannelMemberDeclaration("brightness", true, 1, 100, 1)))
                    .ToArray(),
            },
        ],
        [.. sockets.SelectMany(n => new (string, CanonicalCapabilityStateValue)[]
        {
            ($"outlet.channels[{n}].isOn", Toggle(true)),
            ($"outlet.channels[{n}].brightness", Number(60)),
        })]);

    [Fact]
    public void A_single_dimmable_plug_tile_leads_with_its_level()
    {
        var tile = Tile(DimmableOutlet(1));

        tile.StatusLine.Should().Be("On · " + CanonicalValueFormatter.Number(60, "percent"));
        tile.Visual.Should().Be(DeviceTileVisualState.OnSettable);
    }

    [Fact]
    public void A_strip_of_dimmable_sockets_counts_sockets_not_levels()
    {
        var tile = Tile(DimmableOutlet(1, 2));

        tile.StatusLine.Should().Be("Both on");
        tile.GangCount.Should().Be(2);
    }

    [Fact]
    public void A_refrigerator_tile_states_each_compartment_reading()
    {
        var tile = Tile(Refrigerator());

        tile.StatusLine.Should().Be(
            $"Fridge {CanonicalValueFormatter.Number(3.8, "celsius")} · Freezer {CanonicalValueFormatter.Number(-18.4, "celsius")}");
    }

    [Fact]
    public void A_cooktop_tile_states_how_many_surfaces_are_on()
    {
        Tile(Cooktop(on: 2)).StatusLine.Should().Be("On · 2 of 4 on");
    }

    [Fact]
    public void A_camera_tile_names_the_last_ring_only_after_one_was_seen()
    {
        var camera = Detail("Camera", DeviceType.Camera, [Cap("camera.streamState", CapabilityKind.Enum)]);
        var summary = camera.ToSummary();

        DeviceTileState.From(summary, Now).StatusLine.Should().Be("Live");
        DeviceTileState.From(summary with { LastEvent = new DeviceLastEventResponse(Now.AddMinutes(-2), null) }, Now)
            .StatusLine.Should().Be("Live · Last ring · 2 min ago");
    }

    [Fact]
    public void A_boosting_water_heater_tile_leads_with_boost()
    {
        TypedDeviceDetailResponse Heater(bool boost) => Detail(
            "WaterHeater", DeviceType.WaterHeater,
            [Cap("waterheater.isOn", CapabilityKind.Toggle, controllable: true), Cap("waterheater.boost", CapabilityKind.Toggle, controllable: true)],
            ("waterheater.isOn", Toggle(true)), ("waterheater.boost", Toggle(boost)));

        Tile(Heater(boost: true)).StatusLine.Should().Be("Boost");
        Tile(Heater(boost: false)).StatusLine.Should().Be("On");
    }

    [Fact]
    public void An_ev_charger_tile_has_its_own_category_and_leads_with_the_state_and_power()
    {
        var charger = Detail(
            "EvCharger", DeviceType.EvCharger,
            [
                Cap("evcharger.state", CapabilityKind.Enum),
                Cap("evcharger.chargingEnabled", CapabilityKind.Toggle, controllable: true),
                Cap("evcharger.power", CapabilityKind.Number, unit: "watt"),
            ],
            ("evcharger.state", Token("plugged_in_charging")),
            ("evcharger.chargingEnabled", Toggle(true)),
            ("evcharger.power", Number(7200)));

        var tile = Tile(charger);

        tile.Category.Should().Be(DeviceCategory.EvCharger);
        tile.IconKey.Should().Be("IconEvCharger");
        tile.StatusLine.Should().Be("Charging · " + CanonicalValueFormatter.Number(7200, "watt"));
        tile.Tone.Should().Be(TileTone.Ok);
        tile.CanToggle.Should().BeTrue();
        TileToggle.Build(charger.ToSummary())!.Values.Single().Key.Should().Be("evcharger.chargingEnabled");
    }

    [Fact]
    public void An_idle_ev_charger_is_not_on()
    {
        var charger = Detail(
            "EvCharger", DeviceType.EvCharger,
            [Cap("evcharger.state", CapabilityKind.Enum)],
            ("evcharger.state", Token("not_plugged_in")));

        var tile = Tile(charger);

        tile.StatusLine.Should().Be("Not plugged in");
        tile.IsOn.Should().BeFalse();
    }

    [Fact]
    public void A_media_player_with_power_shows_off_or_its_playback_state()
    {
        TypedDeviceDetailResponse Player(bool on) => Detail(
            "MediaPlayer", DeviceType.MediaPlayer,
            [Cap("mediaplayer.isOn", CapabilityKind.Toggle, controllable: true), Cap("mediaplayer.state", CapabilityKind.Enum)],
            ("mediaplayer.isOn", Toggle(on)), ("mediaplayer.state", Token("playing")));

        Tile(Player(on: false)).StatusLine.Should().Be("Off");
        Tile(Player(on: true)).StatusLine.Should().Be("Playing");
        Tile(Player(on: true)).CanToggle.Should().BeTrue();
    }

    [Fact]
    public void Room_and_home_temperature_never_count_a_channel_member()
    {
        var sensor = Detail("Sensor", DeviceType.Sensor, [Cap("sensor.temperature", CapabilityKind.Number, unit: "celsius")], ("sensor.temperature", Number(20)));

        var stats = HomeSummary.From([sensor.ToSummary(), Refrigerator().ToSummary()]);

        stats.Single(stat => stat.Kind == HomeStatKind.Inside).Value.Should().Be(CanonicalValueFormatter.Number(20, "celsius"));
    }

    [Fact]
    public void The_generic_sheet_renders_a_channel_member_from_the_catalogue_and_the_declaration()
    {
        var result = DeviceControlRowBuilder.Build(Refrigerator(), canControl: true, _ => Task.CompletedTask);

        var targets = result.Controls.OfType<NumberControlRow>().ToList();
        targets.Select(row => (row.Key, row.Label, row.Minimum, row.Maximum, row.Step, row.Unit)).Should().Equal(
            ("appliance.channels[1].targetTemperature", "Fridge · Target temperature", 2d, 8d, 0.5, "celsius"),
            ("appliance.channels[2].targetTemperature", "Freezer · Target temperature", -24d, -16d, 1d, "celsius"));
        targets.Select(row => row.Value).Should().Equal(4d, -18d);
        result.Controls.OfType<ChannelControlRow>().Should().BeEmpty("a cabinet declares no isOn, so it has no switch");
        result.Readings.Select(row => row.Key).Should().Equal(
            "appliance.channels[1].currentTemperature", "appliance.channels[2].currentTemperature");
    }

    [Fact]
    public void A_channel_member_the_channel_does_not_declare_gets_no_row()
    {
        var detail = DimmableOutlet(1) with { CanonicalState = new Dictionary<string, CanonicalCapabilityStateValue?>() };
        var withoutBrightness = detail with
        {
            AvailabilityDescriptor = new CapabilityAvailabilityDescriptor(DeviceType.Outlet,
            [
                new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, true, "Channels")
                {
                    Channels = [Declared(1, "Socket", true, new ChannelMemberDeclaration("isOn", true))],
                },
            ]),
        };

        var result = DeviceControlRowBuilder.Build(withoutBrightness, canControl: true, _ => Task.CompletedTask);

        result.Controls.OfType<NumberControlRow>().Should().BeEmpty();
        result.Controls.OfType<ChannelControlRow>().Single().Gangs.Select(g => g.Key).Should().Equal("outlet.channels[1].isOn");
    }

    [Fact]
    public async Task A_device_with_channel_members_opens_the_generic_sheet_and_a_plain_strip_keeps_the_outlet_sheet()
    {
        async Task<DeviceSheetKind> KindOf(TypedDeviceDetailResponse detail)
        {
            var api = new FakeReeveApiClient
            {
                DeviceHandler = (_, _) => Task.FromResult(detail),
                HistoryHandler = (deviceId, _, _) => Task.FromResult(TestData.CreateHistory(deviceId)),
            };
            var sut = new DeviceDetailViewModel(api, new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(api));
            await sut.LoadAsync(detail.Id);
            return sut.SheetKind;
        }

        (await KindOf(DimmableOutlet(1))).Should().Be(DeviceSheetKind.Control);
        (await KindOf(Refrigerator())).Should().Be(DeviceSheetKind.Control);
        (await KindOf(TestData.CreateSwitchDeviceDetail(Guid.NewGuid(), gangCount: 2))).Should().Be(DeviceSheetKind.Outlet);
    }

    [Fact]
    public void The_control_sheet_lists_readings_and_the_gangs_of_a_dimmable_plug()
    {
        var detail = DimmableOutlet(1, 2);
        var result = DeviceControlRowBuilder.Build(detail, canControl: true, _ => Task.CompletedTask);

        var sheet = ControlSheetRows.From(result.Controls, result.Readings);

        sheet.Vessel!.Key.Should().Be("outlet.channels[1].brightness");
        sheet.Others.Select(row => row.Key).Should().Contain(
            ["outlet.channels[1].isOn", "outlet.channels[2].isOn", "outlet.channels[2].brightness"]);
    }

    private static async Task<(DeviceDetailViewModel Sut, List<DeviceCommand> Commands)> LoadHeater(bool declareDuration, bool boostOn)
    {
        var capabilities = new List<CapabilityAvailability>
        {
            Cap("waterheater.boost", CapabilityKind.Toggle, controllable: true),
        };
        var state = new List<(string, CanonicalCapabilityStateValue)> { ("waterheater.boost", Toggle(boostOn)) };
        if (declareDuration)
        {
            capabilities.Add(Cap("waterheater.boostDuration", CapabilityKind.Number, controllable: true, unit: "second", min: 60, max: 86400));
        }

        var detail = Detail("WaterHeater", DeviceType.WaterHeater, [.. capabilities], [.. state]);
        var commands = new List<DeviceCommand>();
        var api = new FakeReeveApiClient
        {
            DeviceHandler = (_, _) => Task.FromResult(detail),
            HistoryHandler = (deviceId, _, _) => Task.FromResult(TestData.CreateHistory(deviceId)),
            SendCanonicalCommandHandler = (deviceId, command, _) =>
            {
                commands.Add(command);
                return Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), deviceId, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            },
        };
        var sut = new DeviceDetailViewModel(api, new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(api));
        await sut.LoadAsync(detail.Id);
        return (sut, commands);
    }

    private static ToggleControlRow BoostRow(DeviceDetailViewModel sut) =>
        sut.ControlRows.OfType<ToggleControlRow>().Single(row => row.Key == "waterheater.boost");

    [Fact]
    public async Task Switching_boost_on_sends_the_duration_the_user_entered_in_the_same_command()
    {
        var (sut, commands) = await LoadHeater(declareDuration: true, boostOn: false);
        sut.ControlRows.OfType<NumberControlRow>().Single(row => row.Key == "waterheater.boostDuration").Draft = "1800";

        await sut.PressToggleAsync(BoostRow(sut));

        commands.Should().ContainSingle().Which.Values.Select(value => (value.Key, value.Kind)).Should().Equal(
            ("waterheater.boost", CapabilityKind.Toggle), ("waterheater.boostDuration", CapabilityKind.Number));
        commands[0].Values[1].NumberValue.Should().Be(1800);
    }

    [Theory]
    [InlineData("")]
    [InlineData("10")]
    [InlineData("100000")]
    [InlineData("soon")]
    public async Task Boost_on_without_a_valid_entered_duration_sends_nothing(string entered)
    {
        var (sut, commands) = await LoadHeater(declareDuration: true, boostOn: false);
        sut.ControlRows.OfType<NumberControlRow>().Single(row => row.Key == "waterheater.boostDuration").Draft = entered;

        await sut.PressToggleAsync(BoostRow(sut));

        commands.Should().BeEmpty();
    }

    [Fact]
    public async Task The_duration_is_never_shown_as_reported_and_never_sent_alone()
    {
        var (sut, commands) = await LoadHeater(declareDuration: true, boostOn: false);
        var duration = sut.ControlRows.OfType<NumberControlRow>().Single(row => row.Key == "waterheater.boostDuration");

        duration.HasReport.Should().BeFalse();
        duration.Draft.Should().BeEmpty();
        await duration.CommitDraftCommand.ExecuteAsync(null);
        commands.Should().BeEmpty();
    }

    [Fact]
    public async Task Switching_boost_off_sends_no_duration()
    {
        var (sut, commands) = await LoadHeater(declareDuration: true, boostOn: true);

        await sut.PressToggleAsync(BoostRow(sut));

        commands.Should().ContainSingle().Which.Values.Select(value => value.Key).Should().Equal("waterheater.boost");
    }

    [Fact]
    public async Task Boost_is_not_offered_when_the_heater_declares_no_duration()
    {
        var (sut, commands) = await LoadHeater(declareDuration: false, boostOn: false);

        sut.ControlRows.OfType<ToggleControlRow>().Should().BeEmpty();
        sut.ReadingRows.Select(row => row.Key).Should().Contain("waterheater.boost");
        commands.Should().BeEmpty();
    }
}
