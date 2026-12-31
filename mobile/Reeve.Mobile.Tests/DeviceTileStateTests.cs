using System.Text.Json;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Tests;

public sealed partial class DeviceTileStateTests
{
    private static readonly Guid DeviceId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
    private static readonly Guid RoomId = Guid.Parse("99999999-8888-7777-6666-555555555555");

    private static readonly DateTimeOffset Now = new(2026, 7, 22, 21, 2, 0, TimeSpan.Zero);

    private const string Nb = " ";

    private static IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> State(
        params (string Key, CanonicalCapabilityStateValue? Value)[] entries)
    {
        var map = new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in entries)
        {
            map[key] = value;
        }

        return map;
    }

    private static CanonicalCapabilityStateValue Toggle(bool on) => new(CapabilityKind.Toggle, Toggle: on);

    private static CanonicalCapabilityStateValue Number(double n) => new(CapabilityKind.Number, Number: n);

    private static CanonicalCapabilityStateValue Token(string text) => new(CapabilityKind.Enum, Text: text);

    private static CapabilityAvailability OnCap(string key) => new(key, CapabilityKind.Toggle, true, "Power");

    private static CapabilityAvailability LevelCap(string key) =>
        new(key, CapabilityKind.Number, true, "Level", Unit: "percent", Min: 0, Max: 100, Step: 1);

    private static CapabilityAvailability NumberCap(
        string key, string label, string? unit, double? min = null, double? max = null, bool controllable = false) =>
        new(key, CapabilityKind.Number, controllable, label, Unit: unit, Min: min, Max: max);

    private static CapabilityAvailability EnumCap(string key, string label) =>
        new(key, CapabilityKind.Enum, false, label);

    private static CapabilityAvailability Channels(string key, params ChannelLabel[] labels) =>
        new(key, CapabilityKind.Channel, true, "Channels", ChannelLabels: labels);

    private static TypedDeviceSummaryResponse Device(
        string deviceType,
        DeviceType descriptorType,
        CapabilityAvailability[] capabilities,
        (string Key, CanonicalCapabilityStateValue? Value)[] state,
        Guid? roomId = null,
        string friendlyName = "Device",
        string availability = "online",
        string freshness = "fresh",
        DateTimeOffset? capturedAt = null,
        DateTimeOffset? lastSeen = null,
        string? categoryKey = null) =>
        new(
            Id: DeviceId,
            SourceId: "src-1",
            FriendlyName: friendlyName,
            DeviceType: deviceType,
            Availability: availability,
            RoomId: roomId ?? RoomId,
            RoomName: "Living room",
            CategoryId: null,
            CategoryKey: categoryKey,
            CategoryName: null,
            CapturedAtUtc: capturedAt ?? Now,
            LastSeenAtUtc: lastSeen ?? Now,
            Freshness: freshness,
            IsControllable: true,
            EffectiveAccess: new EffectiveDeviceAccessResponse(DeviceId, true, true, "test", null),
            UnmappedProperties: Array.Empty<UnmappedPropertyResponse>(),
            Capabilities: null,
            AvailabilityDescriptor: new CapabilityAvailabilityDescriptor(descriptorType, capabilities),
            CanonicalState: State(state));

    private static TypedDeviceSummaryResponse Light(bool on, double? brightness, bool declaresLevel = true)
    {
        var caps = new List<CapabilityAvailability> { OnCap("light.isOn") };
        var state = new List<(string, CanonicalCapabilityStateValue?)> { ("light.isOn", Toggle(on)) };
        if (declaresLevel)
        {
            caps.Add(LevelCap("light.brightness"));
        }

        if (brightness is double b)
        {
            state.Add(("light.brightness", Number(b)));
        }

        return Device("light", DeviceType.Light, [.. caps], [.. state], friendlyName: "Lamp");
    }

    private static TypedDeviceSummaryResponse Gangs(string type, DeviceType descriptor, params bool[] gangs)
    {
        var labels = gangs.Select((_, i) => new ChannelLabel(i + 1, $"Gang {i + 1}")).ToArray();
        var state = gangs
            .Select((on, i) => ($"{type}.channels[{i + 1}].isOn", (CanonicalCapabilityStateValue?)Toggle(on)))
            .ToArray();
        return Device(type, descriptor, [Channels($"{type}.channels", labels)], state, friendlyName: "Gang device");
    }

    private static TypedDeviceSummaryResponse Outlet(bool on, double? watts)
    {
        var caps = new List<CapabilityAvailability> { Channels("outlet.channels", new ChannelLabel(1, "Socket")) };
        var state = new List<(string, CanonicalCapabilityStateValue?)> { ("outlet.channels[1].isOn", Toggle(on)) };
        if (watts is double w)
        {
            caps.Add(NumberCap("outlet.power.power", "Power", "watt"));
            state.Add(("outlet.power.power", Number(w)));
        }

        return Device("outlet", DeviceType.Outlet, [.. caps], [.. state], friendlyName: "Plug");
    }

    private static TypedDeviceSummaryResponse Climate(
        string? mode, string? running, double? target, double? current, bool declareRunning = true)
    {
        var caps = new List<CapabilityAvailability>
        {
            EnumCap("climate.mode", "Mode"),
            NumberCap("climate.targetTemperature", "Target", "celsius", controllable: true),
            NumberCap("climate.currentTemperature", "Current", "celsius"),
        };
        if (declareRunning)
        {
            caps.Add(EnumCap("climate.runningState", "Running state"));
        }

        var state = new List<(string, CanonicalCapabilityStateValue?)>();
        if (mode is not null)
        {
            state.Add(("climate.mode", Token(mode)));
        }

        if (running is not null && declareRunning)
        {
            state.Add(("climate.runningState", Token(running)));
        }

        if (target is double t)
        {
            state.Add(("climate.targetTemperature", Number(t)));
        }

        if (current is double c)
        {
            state.Add(("climate.currentTemperature", Number(c)));
        }

        return Device("climate", DeviceType.Climate, [.. caps], [.. state], friendlyName: "AC");
    }

    private static TypedDeviceSummaryResponse Vacuum(string? activity, double? battery)
    {
        var caps = new List<CapabilityAvailability> { EnumCap("vacuum.activity", "Activity") };
        var state = new List<(string, CanonicalCapabilityStateValue?)>();
        if (activity is not null)
        {
            state.Add(("vacuum.activity", Token(activity)));
        }

        if (battery is double b)
        {
            caps.Add(NumberCap("vacuum.batteryLevel", "Battery level", "percent"));
            state.Add(("vacuum.batteryLevel", Number(b)));
        }

        return Device("vacuum", DeviceType.Vacuum, [.. caps], [.. state], friendlyName: "Vacuum");
    }

    private static TypedDeviceSummaryResponse Camera(string? streamState, bool withPtz)
    {
        var caps = new List<CapabilityAvailability> { EnumCap("camera.streamState", "Stream state") };
        var state = new List<(string, CanonicalCapabilityStateValue?)>();
        if (streamState is not null)
        {
            state.Add(("camera.streamState", Token(streamState)));
        }

        if (withPtz)
        {
            foreach (var (key, unit) in new[] { ("camera.pan", "degree"), ("camera.tilt", "degree"), ("camera.zoom", "index"), ("camera.fps", "fps") })
            {
                caps.Add(NumberCap(key, key, unit, controllable: true));
                state.Add((key, Number(-170.4)));
            }
        }

        return Device("camera", DeviceType.Camera, [.. caps], [.. state], friendlyName: "Cam");
    }

    private static TypedDeviceSummaryResponse Sensor(params (string Key, string Label, string Unit, double Value)[] readings) =>
        Device(
            "sensor", DeviceType.Sensor,
            readings.Select(r => NumberCap(r.Key, r.Label, r.Unit)).ToArray(),
            readings.Select(r => (r.Key, (CanonicalCapabilityStateValue?)Number(r.Value))).ToArray(),
            friendlyName: "Sensor");

    private static DeviceTileState Tile(TypedDeviceSummaryResponse device) => DeviceTileState.From(device, Now);

    [Fact]
    public void A_remote_does_not_head_its_tile_with_the_number_of_the_dial_last_used()
    {
        var tile = Tile(Device(
            "scenecontroller", DeviceType.SceneController,
            [NumberCap("scenecontroller.lastUsedDial", "Last used dial", null)],
            [("scenecontroller.lastUsedDial", Number(2))]));

        tile.Hero.Should().BeNull();
        tile.StatusLine.Should().Be("—");
    }

    [Fact]
    public void A_dimmable_light_that_is_on_is_amber_and_reads_its_level()
    {
        var tile = Tile(Light(on: true, brightness: 80));

        tile.Category.Should().Be(DeviceCategory.Light);
        tile.IconKey.Should().Be("IconLight");
        tile.Tone.Should().Be(TileTone.Warn);
        tile.Taxonomy.Should().Be(DeviceTileTaxonomy.Control);
        tile.Visual.Should().Be(DeviceTileVisualState.OnSettable);
        tile.RuleFill01.Should().BeApproximately(0.80, 1e-9);
        tile.ShowTicks.Should().BeTrue();
        tile.Hero.Should().BeNull();
        tile.StatusLine.Should().Be($"On · 80{Nb}%");
    }

    [Fact]
    public void A_light_that_is_off_is_neutral_and_says_off()
    {
        var tile = Tile(Light(on: false, brightness: null));

        tile.Tone.Should().Be(TileTone.None);
        tile.Visual.Should().Be(DeviceTileVisualState.Off);
        tile.StatusLine.Should().Be("Off");
    }

    [Fact]
    public void A_light_that_declares_no_level_says_only_on()
    {
        var tile = Tile(Light(on: true, brightness: null, declaresLevel: false));

        tile.Visual.Should().Be(DeviceTileVisualState.OnBinary);
        tile.StatusLine.Should().Be("On");
    }

    [Fact]
    public void A_dim_light_floors_the_fill_but_keeps_the_true_level()
    {
        var tile = Tile(Light(on: true, brightness: 3));

        tile.RuleFill01.Should().Be(0.08);
        tile.StatusLine.Should().Be($"On · 3{Nb}%");
    }

    [Theory]
    [InlineData(new[] { true, true }, "Both on", TileTone.Ok)]
    [InlineData(new[] { true, false }, "1 of 2 on", TileTone.Ok)]
    [InlineData(new[] { false, false }, "Off", TileTone.None)]
    [InlineData(new[] { true, true, true }, "All on", TileTone.Ok)]
    [InlineData(new[] { true, false, false }, "1 of 3 on", TileTone.Ok)]
    [InlineData(new[] { true }, "On", TileTone.Ok)]
    [InlineData(new[] { false }, "Off", TileTone.None)]
    public void A_switch_counts_its_gangs_in_words(bool[] gangs, string expected, TileTone tone)
    {
        var tile = Tile(Gangs("switch", DeviceType.Switch, gangs));

        tile.StatusLine.Should().Be(expected);
        tile.Tone.Should().Be(tone);
        tile.Category.Should().Be(DeviceCategory.Switch);
    }

    [Fact]
    public void A_partly_on_switch_fills_by_gangs_and_a_single_gang_is_not_partial()
    {
        var partial = Tile(Gangs("switch", DeviceType.Switch, true, false));
        partial.Visual.Should().Be(DeviceTileVisualState.Partial);
        partial.RuleFill01.Should().BeApproximately(0.5, 1e-9);
        partial.GangCount.Should().Be(2);

        var single = Tile(Gangs("switch", DeviceType.Switch, true));
        single.Visual.Should().Be(DeviceTileVisualState.OnBinary);
        single.GangCount.Should().Be(0);
    }

    [Fact]
    public void An_outlet_that_is_on_is_green_and_reads_its_power_when_it_declares_one()
    {
        var tile = Tile(Outlet(on: true, watts: 250.4));

        tile.Tone.Should().Be(TileTone.Ok);
        tile.IconKey.Should().Be("IconOutlet");
        tile.StatusLine.Should().Be($"On · 250{Nb}W");
    }

    [Fact]
    public void An_outlet_without_a_power_reading_says_only_on_and_one_that_is_off_hides_its_standby_power()
    {
        Tile(Outlet(on: true, watts: null)).StatusLine.Should().Be("On");
        Tile(Outlet(on: false, watts: 0.4)).StatusLine.Should().Be("Off");
    }

    [Fact]
    public void A_valve_reads_open_and_closed_in_no_tone()
    {
        TypedDeviceSummaryResponse Valve(bool open) => Device(
            "valve", DeviceType.Valve, [OnCap("valve.isOpen")], [("valve.isOpen", Toggle(open))]);

        Tile(Valve(true)).StatusLine.Should().Be("Open");
        Tile(Valve(false)).StatusLine.Should().Be("Closed");
        Tile(Valve(true)).Tone.Should().Be(TileTone.None);
    }

    [Fact]
    public void A_control_with_no_room_keeps_its_real_state_in_the_unassigned_texture()
    {
        var device = Light(on: true, brightness: 40) with { RoomId = null, RoomName = null };

        var tile = Tile(device);

        tile.Visual.Should().Be(DeviceTileVisualState.Unassigned);
        tile.StatusLine.Should().Be($"On · 40{Nb}%");
        tile.Tone.Should().Be(TileTone.Warn);
    }

    [Fact]
    public void A_cooling_climate_device_is_slate_and_reads_the_setpoint_it_works_to()
    {
        var tile = Tile(Climate("cool", running: "cool", target: 26, current: 25.5));

        tile.Category.Should().Be(DeviceCategory.Climate);
        tile.Tone.Should().Be(TileTone.Info);
        tile.Hero.Should().Be($"25.5{Nb}°C");
        tile.StatusLine.Should().Be($"Cooling to 26{Nb}°C");
        tile.Taxonomy.Should().Be(DeviceTileTaxonomy.Reading);
    }

    [Theory]
    [InlineData("heat")]
    [InlineData("preheating")]
    public void A_heating_climate_device_is_terracotta(string running)
    {
        var tile = Tile(Climate("heat", running, target: 22.5, current: 19));

        tile.Tone.Should().Be(TileTone.Err);
        tile.StatusLine.Should().Be($"Heating to 22.5{Nb}°C");
    }

    [Fact]
    public void An_idle_climate_device_is_neutral_and_says_so_beside_its_setpoint()
    {
        var tile = Tile(Climate("heat", running: "idle", target: 19, current: 20));

        tile.Tone.Should().Be(TileTone.None);
        tile.StatusLine.Should().Be($"Set to 19{Nb}°C · idle");
    }

    [Fact]
    public void A_climate_device_that_is_off_says_off()
    {
        var tile = Tile(Climate("system_off", running: null, target: 21, current: 23));

        tile.StatusLine.Should().Be("Off");
        tile.Tone.Should().Be(TileTone.None);
        tile.Hero.Should().Be($"23{Nb}°C");
    }

    [Fact]
    public void A_climate_device_that_declares_no_running_state_derives_nothing_from_its_mode()
    {
        var tile = Tile(Climate("heat", running: null, target: 22, current: 20, declareRunning: false));

        tile.StatusLine.Should().Be($"Set to 22{Nb}°C");
        tile.StatusLine.Should().NotContain("Heating");
        tile.Tone.Should().Be(TileTone.Err);
    }

    [Fact]
    public void A_climate_device_that_reports_a_running_state_without_a_setpoint_names_only_the_activity()
    {
        var tile = Tile(Climate("cool", running: "cool", target: null, current: 25));

        tile.StatusLine.Should().Be("Cooling");
    }

    [Fact]
    public void A_climate_device_with_neither_setpoint_nor_running_state_falls_back_to_its_mode_word()
    {
        Tile(Climate("auto", running: null, target: null, current: null, declareRunning: false))
            .StatusLine.Should().Be("Auto");
    }

    [Fact]
    public void A_climate_device_with_no_current_temperature_has_no_hero()
    {
        Tile(Climate("cool", running: "cool", target: 26, current: null)).Hero.Should().BeNull();
    }

    [Fact]
    public void A_vacuum_reads_its_state_and_its_battery_and_has_no_hero()
    {
        var tile = Tile(Vacuum("docked", battery: 100));

        tile.Hero.Should().BeNull();
        tile.Tone.Should().Be(TileTone.None);
        tile.StatusLine.Should().Be($"Docked · 100{Nb}%");
    }

    [Fact]
    public void A_vacuum_without_a_battery_or_without_an_activity_says_what_it_has()
    {
        Tile(Vacuum("cleaning", battery: null)).StatusLine.Should().Be("Cleaning");
        Tile(Vacuum(null, battery: 64)).StatusLine.Should().Be($"Battery 64{Nb}%");
        Tile(Vacuum(null, battery: null)).StatusLine.Should().Be("—");
    }

    [Theory]
    [InlineData("streaming", "Live")]
    [InlineData("idle", "Live")]
    [InlineData(null, "Live")]
    [InlineData("unavailable", "Offline")]
    public void A_camera_is_live_or_offline_and_never_reads_a_setting(string? streamState, string expected)
    {
        var tile = Tile(Camera(streamState, withPtz: true));

        tile.StatusLine.Should().Be(expected);
        tile.Hero.Should().BeNull("pan, tilt, zoom and frame rate are settings, not a headline");
        tile.IconKey.Should().Be("IconCamera");
    }

    [Theory]
    [InlineData("sensor.rainDetected", true, "Raining")]
    [InlineData("sensor.rainDetected", false, "Dry")]
    [InlineData("sensor.freezeDetected", true, "Freezing")]
    [InlineData("sensor.freezeDetected", false, "Clear")]
    [InlineData("sensor.leakDetected", true, "Leak")]
    public void A_detection_sensor_names_what_it_found_in_words(string key, bool detected, string expected)
    {
        var device = Device(
            "sensor", DeviceType.Sensor,
            [new CapabilityAvailability(key, CapabilityKind.Toggle, false, "Detection")],
            [(key, Toggle(detected))]);

        Tile(device).StatusLine.Should().Be(expected);
    }

    [Theory]
    [InlineData(true, "Ready")]
    [InlineData(false, "Disabled")]
    public void A_chime_is_ready_or_disabled_and_never_reads_as_off(bool enabled, string expected)
    {
        var device = Device(
            "chime", DeviceType.Chime,
            [EnumCap("chime.command", "Command"), new CapabilityAvailability("chime.enabled", CapabilityKind.Toggle, true, "Enabled")],
            [("chime.enabled", Toggle(enabled))]);

        var tile = Tile(device);

        tile.StatusLine.Should().Be(expected);
        tile.IconKey.Should().Be("IconChime");
        tile.CanToggle.Should().BeFalse("a chime has no on and off state to switch");
    }

    [Theory]
    [InlineData("running", 1830d, "Running · 31\u00a0min left")]
    [InlineData("paused", 45d, "Paused · 45\u00a0s left")]
    [InlineData("stopped", 0d, "Stopped")]
    [InlineData("error", 3600d, "Error · 1\u00a0h left")]
    public void An_appliance_reads_as_its_operational_state_and_the_time_left(string state, double remaining, string expected)
    {
        var device = Device(
            "appliance", DeviceType.Appliance,
            [
                EnumCap("appliance.operationalState", "Operational state"),
                new CapabilityAvailability("appliance.command", CapabilityKind.Enum, true, "Command"),
                NumberCap("appliance.remainingTime", "Remaining time", "second", 0, 259200),
                OnCap("appliance.isOn"),
            ],
            [("appliance.operationalState", Token(state)), ("appliance.remainingTime", Number(remaining)), ("appliance.isOn", Toggle(true))]);

        var tile = Tile(device);

        tile.StatusLine.Should().Be(expected);
        tile.IconKey.Should().Be("IconAppliance");
        tile.CanToggle.Should().BeFalse("an appliance runs a programme, so the tile offers no power quick action");
    }

    [Fact]
    public void An_appliance_without_an_operational_state_reads_as_on_or_off()
    {
        var device = Device(
            "appliance", DeviceType.Appliance,
            [OnCap("appliance.isOn")],
            [("appliance.isOn", Toggle(false))]);

        Tile(device).StatusLine.Should().Be("Off");
    }

    [Theory]
    [InlineData(true, "very_poor", "On · Very poor")]
    [InlineData(true, null, "On")]
    [InlineData(false, "good", "Off")]
    public void An_air_purifier_reads_as_its_power_and_the_air_quality(bool on, string? airQuality, string expected)
    {
        var state = new List<(string, CanonicalCapabilityStateValue)> { ("airpurifier.isOn", Toggle(on)) };
        if (airQuality is not null)
        {
            state.Add(("airpurifier.airQuality", Token(airQuality)));
        }

        var device = Device(
            "airpurifier", DeviceType.AirPurifier,
            [OnCap("airpurifier.isOn"), EnumCap("airpurifier.airQuality", "Air quality")],
            [.. state]);

        var tile = Tile(device);

        tile.StatusLine.Should().Be(expected);
        tile.IconKey.Should().Be("IconAirPurifier");
    }

    [Fact]
    public void A_reachable_camera_asks_for_its_still_and_an_offline_one_or_a_light_does_not()
    {
        Tile(Camera("streaming", withPtz: false)).WantsStill.Should().BeTrue();
        Tile(Camera("streaming", withPtz: false) with { Availability = "Offline" }).WantsStill.Should().BeFalse("an offline camera shows its icon, not an old picture");
        Tile(Vacuum("docked", battery: 100)).WantsStill.Should().BeFalse();
    }

    [Fact]
    public void An_orphaned_camera_asks_for_no_still()
    {
        Tile(Camera("streaming", withPtz: false) with { Availability = "Orphaned" }).WantsStill.Should().BeFalse();
    }

    [Fact]
    public void An_orphaned_device_reads_offline_with_no_tone_and_no_on_state()
    {
        var orphaned = Seen(Light(on: true, brightness: 40) with { Availability = "Orphaned" }, TimeSpan.FromHours(3));

        var tile = Tile(orphaned);

        tile.IsOffline.Should().BeTrue();
        tile.Tone.Should().Be(TileTone.None);
        tile.StatusLine.Should().Be("Offline · 3 h ago");
        DeviceOnState.CountsAsOn(orphaned).Should().BeFalse("an unreachable device's last on-state is unknown");
    }

    [Fact]
    public void A_thermometer_leads_with_the_temperature_and_states_the_humidity()
    {
        var tile = Tile(Sensor(
            ("sensor.humidity", "Humidity", "percent", 24.4),
            ("sensor.temperature", "Temperature", "celsius", 21.62)));

        tile.Hero.Should().Be($"21.6{Nb}°C");
        tile.StatusLine.Should().Be($"Humidity 24{Nb}%");
        tile.Taxonomy.Should().Be(DeviceTileTaxonomy.Reading);
        tile.Visual.Should().Be(DeviceTileVisualState.Reading);
    }

    [Fact]
    public void A_battery_is_never_the_hero_and_speaks_only_when_nothing_else_can()
    {
        var withTemperature = Tile(Sensor(
            ("sensor.batteryLevel", "Battery level", "percent", 96),
            ("sensor.temperature", "Temperature", "celsius", 20)));
        withTemperature.Hero.Should().Be($"20{Nb}°C");
        withTemperature.StatusLine.Should().Be($"Battery 96{Nb}%");

        var batteryOnly = Tile(Sensor(("sensor.batteryLevel", "Battery level", "percent", 98)));
        batteryOnly.Hero.Should().BeNull();
        batteryOnly.StatusLine.Should().Be($"Battery 98{Nb}%");
    }

    [Fact]
    public void A_single_reading_has_a_hero_and_an_empty_line_and_never_repeats_itself()
    {
        var tile = Tile(Sensor(("sensor.temperature", "Temperature", "celsius", 22)));

        tile.Hero.Should().Be($"22{Nb}°C");
        tile.StatusLine.Should().BeEmpty();
    }

    [Fact]
    public void A_sensor_with_no_reported_value_says_a_dash()
    {
        var device = Device(
            "sensor", DeviceType.Sensor, [NumberCap("sensor.temperature", "Temperature", "celsius")], []);

        var tile = Tile(device);

        tile.Hero.Should().BeNull();
        tile.StatusLine.Should().Be("—");
    }

    [Fact]
    public void A_detection_sensor_with_no_number_speaks_its_detection()
    {
        TypedDeviceSummaryResponse Contact(bool open) => Device(
            "sensor", DeviceType.Sensor,
            [new CapabilityAvailability("sensor.contactOpen", CapabilityKind.Toggle, false, "Contact open")],
            [("sensor.contactOpen", Toggle(open))]);

        Tile(Contact(true)).StatusLine.Should().Be("Open");
        Tile(Contact(false)).StatusLine.Should().Be("Closed");
    }

    [Fact]
    public void A_reading_above_its_band_warns_in_colour_only_and_one_below_it_does_not()
    {
        var hot = Tile(Device(
            "sensor", DeviceType.Sensor, [NumberCap("sensor.temperature", "Temperature", "celsius", max: 30)],
            [("sensor.temperature", Number(36.62))]));
        hot.Warn.Should().BeTrue();
        hot.StatusLine.Should().BeEmpty("no word is spent on the warning");

        var cold = Tile(Device(
            "sensor", DeviceType.Sensor, [NumberCap("sensor.temperature", "Temperature", "celsius", min: 10, max: 30)],
            [("sensor.temperature", Number(5))]));
        cold.Warn.Should().BeFalse();
    }

    [Fact]
    public void A_lock_speaks_its_state_token()
    {
        var device = Device(
            "lock", DeviceType.Lock, [EnumCap("lock.lockState", "Lock state")], [("lock.lockState", Token("locked"))]);

        var tile = Tile(device);

        tile.StatusLine.Should().Be("Locked");
        tile.Hero.Should().BeNull();
    }

    [Theory]
    [InlineData("stop", false, 30, null, "30" + Nb + "% open")]
    [InlineData("close", true, 60, null, "Closing · 60" + Nb + "% open")]
    [InlineData("opening", null, 40, null, "Opening · 40" + Nb + "% open")]
    [InlineData("open", false, 0, "garage", "Closed")]
    public void A_cover_speaks_its_openness_and_moves_only_while_moving(
        string state, bool? moving, double position, string? deviceClass, string expected)
    {
        var entries = new List<(string, CanonicalCapabilityStateValue?)>
        {
            ("cover.state", Token(state)),
            ("cover.position", Number(position)),
        };
        if (moving is bool m) entries.Add(("cover.moving", Toggle(m)));
        if (deviceClass is not null) entries.Add(("cover.deviceClass", Token(deviceClass)));
        var device = Device(
            "cover", DeviceType.Cover,
            [EnumCap("cover.state", "State"), NumberCap("cover.position", "Position", "percent", 0, 100, controllable: true)],
            [.. entries]);

        var tile = Tile(device);

        tile.StatusLine.Should().Be(expected);
        tile.StatusLine.Should().NotContainEquivalentOf("stop");
    }

    [Theory]
    [InlineData("open", null, false, false, "Open")]
    [InlineData("close", false, false, false, "Closed")]
    [InlineData("closing", null, false, false, "Closing")]
    [InlineData("open", true, false, false, "Opening")]
    [InlineData("close", null, true, false, "Closed")]
    [InlineData("open", null, false, true, "Open")]
    [InlineData("stop", null, false, false, "—")]
    public void A_cover_without_a_position_value_speaks_its_state(
        string state, bool? moving, bool declaresPosition, bool tiltOnly, string expected)
    {
        var capabilities = new List<CapabilityAvailability> { EnumCap("cover.state", "State") };
        if (declaresPosition) capabilities.Add(NumberCap("cover.position", "Position", "percent", 0, 100, controllable: true));
        if (tiltOnly) capabilities.Add(NumberCap("cover.tiltPercent", "Tilt", "percent", 0, 100, controllable: true));
        var entries = new List<(string, CanonicalCapabilityStateValue?)> { ("cover.state", Token(state)) };
        if (declaresPosition) entries.Add(("cover.position", null));
        if (tiltOnly) entries.Add(("cover.tiltPercent", Number(45)));
        if (moving is bool m) entries.Add(("cover.moving", Toggle(m)));

        var tile = Tile(Device("cover", DeviceType.Cover, [.. capabilities], [.. entries]));

        tile.StatusLine.Should().Be(expected);
    }

    [Theory]
    [InlineData(null, 30.0, "Moving · 30" + Nb + "% open")]
    [InlineData("stop", 30.0, "Moving · 30" + Nb + "% open")]
    [InlineData("stop", null, "Moving")]
    public void A_moving_cover_with_no_direction_says_it_moves(string? state, double? position, string expected)
    {
        var entries = new List<(string, CanonicalCapabilityStateValue?)> { ("cover.moving", Toggle(true)) };
        if (state is not null) entries.Add(("cover.state", Token(state)));
        if (position is double p) entries.Add(("cover.position", Number(p)));
        var device = Device(
            "cover", DeviceType.Cover,
            [EnumCap("cover.state", "State"), NumberCap("cover.position", "Position", "percent", 0, 100, controllable: true)],
            [.. entries]);

        Tile(device).StatusLine.Should().Be(expected);
    }

    [Theory]
    [InlineData(DeviceCategory.Light, true, null, TileTone.Warn)]
    [InlineData(DeviceCategory.Light, false, null, TileTone.None)]
    [InlineData(DeviceCategory.Outlet, true, null, TileTone.Ok)]
    [InlineData(DeviceCategory.Outlet, false, null, TileTone.None)]
    [InlineData(DeviceCategory.Switch, true, null, TileTone.Ok)]
    [InlineData(DeviceCategory.Climate, false, "heat", TileTone.Err)]
    [InlineData(DeviceCategory.Climate, false, "Preheating", TileTone.Err)]
    [InlineData(DeviceCategory.Climate, false, "cool", TileTone.Info)]
    [InlineData(DeviceCategory.Climate, false, "idle", TileTone.None)]
    [InlineData(DeviceCategory.Climate, false, "auto", TileTone.None)]
    [InlineData(DeviceCategory.Climate, false, null, TileTone.None)]
    [InlineData(DeviceCategory.Fan, true, null, TileTone.None)]
    [InlineData(DeviceCategory.Sensor, true, null, TileTone.None)]
    [InlineData(DeviceCategory.Vacuum, true, "cool", TileTone.None)]
    public void Tone_follows_category_and_state(DeviceCategory category, bool on, string? heatingState, TileTone expected) =>
        TileTones.Resolve(category, on, heatingState).Should().Be(expected);

    [Fact]
    public void An_offline_tile_is_neutral_whatever_its_last_state_was()
    {
        Tile(Light(on: true, brightness: 80) with { Availability = "Offline" }).Tone.Should().Be(TileTone.None);
    }

    [Theory]
    [InlineData("light", DeviceCategory.Light)]
    [InlineData("LIGHT", DeviceCategory.Light)]
    [InlineData("Phone", DeviceCategory.Presence)]
    [InlineData("gpstracker", DeviceCategory.Presence)]
    [InlineData("SmokeCoDetector", DeviceCategory.SmokeCoDetector)]
    [InlineData("something-new", DeviceCategory.Unknown)]
    [InlineData("", DeviceCategory.Unknown)]
    public void The_category_is_the_normalised_device_type(string deviceType, DeviceCategory expected)
    {
        var tile = Tile(Light(on: false, brightness: null) with { DeviceType = deviceType });

        tile.Category.Should().Be(expected);
        tile.IconKey.Should().Be("Icon" + expected);
    }

    private static TypedDeviceSummaryResponse Seen(TypedDeviceSummaryResponse device, TimeSpan ago) =>
        device with { CapturedAtUtc = Now - ago, LastSeenAtUtc = Now - ago };

    [Theory]
    [InlineData("Offline", true)]
    [InlineData("offline", true)]
    [InlineData("Orphaned", true)]
    [InlineData("Online", false)]
    [InlineData("online", false)]
    [InlineData("Unknown", false)]
    public void Only_a_device_the_server_reports_offline_or_orphaned_is_unreachable(string availability, bool unreachable)
    {
        var device = Light(on: true, brightness: 40) with { Availability = availability };

        DeviceReachability.IsUnreachable(device).Should().Be(unreachable);
        var tile = Tile(device);
        tile.IsOffline.Should().Be(unreachable);
        tile.Visual.Should().Be(unreachable ? DeviceTileVisualState.OfflineStale : DeviceTileVisualState.OnSettable);
    }

    [Theory]
    [InlineData(20, "Offline · just now")]
    [InlineData(5 * 60, "Offline · 5 min ago")]
    [InlineData(3 * 3600, "Offline · 3 h ago")]
    [InlineData(26 * 3600, "Offline · 1 d ago")]
    [InlineData(5 * 86400, "Offline · 5 d ago")]
    public void An_unreachable_device_reads_how_long_ago_it_was_last_observed(int secondsAgo, string expected)
    {
        var device = Seen(Light(on: true, brightness: 40) with { Availability = "Offline" }, TimeSpan.FromSeconds(secondsAgo));

        var tile = Tile(device);

        tile.StatusLine.Should().Be(expected);
        tile.Tone.Should().Be(TileTone.None);
    }

    [Fact]
    public void The_newer_of_last_contact_and_last_capture_is_the_age()
    {
        var device = Light(on: true, brightness: 40) with
        {
            Availability = "Offline",
            CapturedAtUtc = Now.AddHours(-1),
            LastSeenAtUtc = Now.AddHours(-5),
        };

        Tile(device).StatusLine.Should().Be("Offline · 1 h ago");
    }

    [Fact]
    public void An_unreachable_device_that_carries_no_time_says_only_offline()
    {
        var device = Light(on: true, brightness: 40) with { Availability = "Offline", LastSeenAtUtc = null, CapturedAtUtc = null };

        Tile(device).StatusLine.Should().Be("Offline");
    }

    [Fact]
    public void A_lamp_that_has_been_quiet_for_hours_is_not_offline()
    {
        var quiet = Seen(Light(on: true, brightness: 40), TimeSpan.FromHours(3)) with { Freshness = "stale" };

        var tile = Tile(quiet);

        tile.IsOffline.Should().BeFalse();
        tile.Tone.Should().Be(TileTone.Warn);
        tile.StatusLine.Should().Be($"On · 40{Nb}%");
    }

    [Fact]
    public void A_lamp_untouched_for_days_is_not_offline_however_old_its_state_is()
    {
        var old = Light(on: true, brightness: 40) with { CapturedAtUtc = Now.AddDays(-3), LastSeenAtUtc = Now.AddMinutes(-1) };

        var tile = Tile(old);

        tile.IsOffline.Should().BeFalse();
        tile.StatusLine.Should().NotContain("ago");
    }

    [Fact]
    public void A_sensor_with_no_reading_for_a_day_is_not_offline_while_the_server_says_online()
    {
        var sensor = Seen(Sensor(("sensor.temperature", "Temperature", "celsius", 21)), TimeSpan.FromDays(2));

        var tile = Tile(sensor);

        tile.IsOffline.Should().BeFalse();
        tile.Hero.Should().Be($"21{Nb}°C");
    }

    [Fact]
    public void An_offline_tile_keeps_its_last_hero()
    {
        var tile = Tile(Climate("cool", "cool", 26, 25.5) with { Availability = "offline" });

        tile.Hero.Should().Be($"25.5{Nb}°C");
        tile.StatusLine.Should().StartWith("Offline");
    }

    [Fact]
    public void No_tile_produces_an_as_of_clause_a_raw_id_a_timestamp_or_a_protocol_word()
    {
        var devices = new[]
        {
            Light(true, 40),
            Light(false, null),
            Gangs("switch", DeviceType.Switch, true, false),
            Outlet(true, 12),
            Climate("cool", "cool", 26, 25),
            Climate("heat", null, 22, 20, declareRunning: false),
            Vacuum("docked", 100),
            Camera("streaming", withPtz: true),
            Sensor(("sensor.temperature", "Temperature", "celsius", 36.62), ("sensor.humidity", "Humidity", "percent", 20)),
            Light(true, 40) with { Availability = "offline" },
        };
        string[] banned = ["as of", "entity", "node", "endpoint", "cluster", "capability", "source", "matter", "degree", "fps"];
        var guid = GuidText();
        var iso = IsoTimestamp();

        foreach (var tile in devices.Select(d => Tile(d)))
        {
            foreach (var text in new[] { tile.StatusLine, tile.Hero })
            {
                if (text is null)
                {
                    continue;
                }

                foreach (var word in banned)
                {
                    text.ToLowerInvariant().Should().NotContain(word, $"'{text}' must be human copy");
                }

                guid.IsMatch(text).Should().BeFalse();
                iso.IsMatch(text).Should().BeFalse();
            }
        }
    }

    [Fact]
    public void The_hero_and_the_state_line_use_the_phones_decimal_separator()
    {
        var device = Sensor(
            ("sensor.temperature", "Temperature", "celsius", 21.62),
            ("sensor.humidity", "Humidity", "percent", 24.4));

        var tile = TestCulture.With("pl-PL", () => Tile(device));

        tile.Hero.Should().Be($"21,6{Nb}°C");
    }

    [Fact]
    public void A_null_canonical_state_does_not_throw_and_reads_unavailable()
    {
        var device = Light(true, 40) with { CanonicalState = null };

        var act = () => Tile(device);

        act.Should().NotThrow();
        act().Visual.Should().Be(DeviceTileVisualState.OfflineStale);
    }

    [Fact]
    public void A_channel_device_with_no_keys_degrades_to_off()
    {
        var device = Device("switch", DeviceType.Switch, [Channels("switch.channels")], []);

        var tile = Tile(device);

        tile.Visual.Should().Be(DeviceTileVisualState.Off);
        tile.RuleFill01.Should().Be(0);
    }

    [Fact]
    public void DeviceOnState_is_the_shared_on_level_partial_truth()
    {
        var on = DeviceOnState.Evaluate(Light(true, 40));
        on.IsOn.Should().BeTrue();
        on.IsSettable.Should().BeTrue();
        on.Level01.Should().BeApproximately(0.40, 1e-9);

        var partial = DeviceOnState.Evaluate(Gangs("switch", DeviceType.Switch, true, false));
        partial.IsPartial.Should().BeTrue();
        partial.GangsOn.Should().Be(1);
        partial.Gangs.Should().Be(2);

        DeviceOnState.Evaluate(Sensor(("sensor.temperature", "Temperature", "celsius", 22))).IsReading.Should().BeTrue();
    }

    private static TypedDeviceSummaryResponse Presenting(TypedDeviceSummaryResponse device, BasicTilePresentation? presents) =>
        presents is null
            ? device
            : device with
            {
                BasicTilePreferences = new BasicTilePreferencesDto("auto", BasicTileStateLineDto.Auto, BasicTileVisibility.Auto)
                {
                    PresentsAs = presents.Value,
                },
            };

    [Theory]
    [InlineData("switch", BasicTilePresentation.Light, DeviceCategory.Light, TileTone.Warn)]
    [InlineData("outlet", BasicTilePresentation.Light, DeviceCategory.Light, TileTone.Warn)]
    [InlineData("switch", BasicTilePresentation.Auto, DeviceCategory.Switch, TileTone.Ok)]
    [InlineData("outlet", BasicTilePresentation.Auto, DeviceCategory.Outlet, TileTone.Ok)]
    [InlineData("switch", BasicTilePresentation.Outlet, DeviceCategory.Outlet, TileTone.Ok)]
    [InlineData("outlet", BasicTilePresentation.Outlet, DeviceCategory.Outlet, TileTone.Ok)]
    [InlineData("switch", null, DeviceCategory.Switch, TileTone.Ok)]
    [InlineData("outlet", null, DeviceCategory.Outlet, TileTone.Ok)]
    public void A_switch_or_outlet_is_a_light_only_when_the_household_says_so(
        string type, BasicTilePresentation? presents, DeviceCategory expected, TileTone onTone)
    {
        var descriptor = type == "switch" ? DeviceType.Switch : DeviceType.Outlet;
        var tile = Tile(Presenting(Gangs(type, descriptor, true), presents));

        tile.Category.Should().Be(expected);
        tile.IconKey.Should().Be("Icon" + expected);
        tile.Tone.Should().Be(onTone);
        tile.IsOn.Should().BeTrue("what the device reports does not depend on what it is shown as");
    }

    [Fact]
    public void Presenting_as_a_light_leaves_a_switch_that_is_off_neutral_and_its_words_unchanged()
    {
        var off = Tile(Presenting(Gangs("switch", DeviceType.Switch, false), BasicTilePresentation.Light));
        off.Category.Should().Be(DeviceCategory.Light);
        off.Tone.Should().Be(TileTone.None);
        off.StatusLine.Should().Be("Off");
    }

    [Fact]
    public void Presents_as_light_changes_only_a_switch_or_an_outlet()
    {
        var fan = Device("fan", DeviceType.Fan, [OnCap("fan.isOn")], [("fan.isOn", Toggle(true))]);

        Tile(Presenting(fan, BasicTilePresentation.Light)).Category.Should().Be(DeviceCategory.Fan);
        Tile(Presenting(Light(true, 50), BasicTilePresentation.Light)).Category.Should().Be(DeviceCategory.Light);
    }

    [Fact]
    public void A_present_as_light_choice_omitted_by_the_server_reads_as_auto_and_a_set_one_survives_the_wire()
    {
        var omitted = JsonSerializer.Deserialize<BasicTilePreferencesDto>(
            """{"quickAction":"auto","stateLine":"auto","visibility":"auto"}""", new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var light = JsonSerializer.Deserialize<BasicTilePreferencesDto>(
            """{"quickAction":"auto","stateLine":"auto","visibility":"auto","presentsAs":"light"}""", new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        omitted.PresentsAs.Should().Be(BasicTilePresentation.Auto);
        light.PresentsAs.Should().Be(BasicTilePresentation.Light);
    }

    private sealed class JsonHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
            });
    }

    private static async Task<TypedDeviceSummaryResponse> ReadOverTheWire(TypedDeviceSummaryResponse device, string presentsAsOnTheWire)
    {
        var json = JsonSerializer.Serialize(new[] { device }, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            .Replace("\"presentsAs\":\"light\"", $"\"presentsAs\":\"{presentsAsOnTheWire}\"");
        using var http = new HttpClient(new JsonHandler(json)) { BaseAddress = new Uri("https://home.example") };
        var client = new Reeve.Mobile.Core.Services.ReeveApiClient(http, new FakeSessionManager());
        return (await client.GetDevicesAsync()).Single();
    }

    [Fact]
    public async Task A_presents_as_the_app_does_not_know_reads_as_no_preference_and_the_device_stays_what_it_is()
    {
        var device = Presenting(Gangs("switch", DeviceType.Switch, true), BasicTilePresentation.Light);

        var read = await ReadOverTheWire(device, "dimmer");

        read.BasicTilePreferences!.PresentsAs.Should().Be(BasicTilePresentation.Auto);
        DeviceCategories.Presented(read).Should().Be(DeviceCategory.Switch);
    }

    [Fact]
    public async Task A_switch_the_household_presents_as_an_outlet_reads_as_one_after_the_wire_and_not_as_a_light()
    {
        var device = Presenting(Gangs("switch", DeviceType.Switch, true), BasicTilePresentation.Light);

        var read = await ReadOverTheWire(device, "outlet");

        read.BasicTilePreferences!.PresentsAs.Should().Be(BasicTilePresentation.Outlet);
        DeviceCategories.Presented(read).Should().Be(DeviceCategory.Outlet);
    }

    [Fact]
    public void A_silent_sensor_is_unavailable_and_reads_unavailable_not_offline()
    {
        var sensor = Seen(Sensor(("sensor.temperature", "Temperature", "celsius", 22)) with { Silent = true }, TimeSpan.FromDays(2));

        DeviceReachability.IsUnreachable(sensor).Should().BeTrue();
        DeviceReachability.ReportsOffline(sensor).Should().BeFalse("the server's availability says nothing against it");
        var tile = Tile(sensor);
        tile.IsOffline.Should().BeTrue();
        tile.Visual.Should().Be(DeviceTileVisualState.OfflineStale);
        tile.StatusLine.Should().Be("Unavailable · 2 d ago");
    }

    [Fact]
    public void A_device_that_is_not_silent_or_does_not_say_stays_available()
    {
        var sensor = Sensor(("sensor.temperature", "Temperature", "celsius", 22));

        DeviceReachability.IsUnreachable(sensor).Should().BeFalse("an omitted Silent reads as false");
        DeviceReachability.IsUnreachable(sensor with { Silent = false }).Should().BeFalse();
        Tile(sensor).IsOffline.Should().BeFalse();
    }

    [Fact]
    public void A_silent_flag_absent_on_the_wire_reads_false_and_a_present_one_reads_true()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var quiet = JsonSerializer.Serialize(Light(true, 50), options);
        var silent = JsonSerializer.Serialize(Light(true, 50) with { Silent = true }, options);

        JsonSerializer.Deserialize<TypedDeviceSummaryResponse>(quiet, options)!.Silent.Should().BeFalse();
        JsonSerializer.Deserialize<TypedDeviceSummaryResponse>(silent, options)!.Silent.Should().BeTrue();
    }

    [Fact]
    public void A_device_that_reports_no_state_is_unavailable_but_a_camera_is_not()
    {
        var noState = Light(true, 50) with { CanonicalState = null };
        var camera = Device("camera", DeviceType.Camera, [], []) with { CanonicalState = null };

        DeviceReachability.IsUnreachable(noState).Should().BeTrue();
        Tile(noState).StatusLine.Should().StartWith("Unavailable");
        DeviceReachability.IsUnreachable(camera).Should().BeFalse("a camera is a picture and may carry no state while live");
        Tile(camera).IsOffline.Should().BeFalse();
        DeviceReachability.IsUnreachable(camera with { Availability = "Offline" }).Should().BeTrue();
    }

    [Theory]
    [InlineData("SceneController")]
    [InlineData(" scenecontroller ")]
    public void A_scene_controller_that_never_reported_a_state_is_not_unavailable(string deviceType)
    {
        var controller = Device("scenecontroller", DeviceType.SceneController, [], []) with { DeviceType = deviceType, CanonicalState = null };

        DeviceReachability.IsUnreachable(controller).Should().BeFalse();
        Tile(controller).IsOffline.Should().BeFalse();
        DeviceReachability.IsUnreachable(controller with { Availability = "Offline" }).Should().BeTrue();
        DeviceReachability.IsUnreachable(controller with { Availability = "Orphaned" }).Should().BeTrue();
        DeviceReachability.IsUnreachable(controller with { Silent = true }).Should().BeTrue();
    }

    [Fact]
    public void A_device_that_declares_no_capability_is_unavailable_but_a_camera_is_not()
    {
        var declaresNone = Light(true, 50) with { AvailabilityDescriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light, []) };
        var noDescriptor = Light(true, 50) with { AvailabilityDescriptor = null };
        var camera = Device("camera", DeviceType.Camera, [], []);

        DeviceReachability.IsUnreachable(declaresNone).Should().BeTrue();
        DeviceReachability.IsUnreachable(noDescriptor).Should().BeTrue();
        DeviceReachability.IsUnreachable(camera).Should().BeFalse();
    }

    [Fact]
    public void A_state_push_updates_silent_and_one_that_does_not_say_keeps_it()
    {
        var sensor = Sensor(("sensor.temperature", "Temperature", "celsius", 22));
        var frame = new DeviceStateChangedEvent(sensor.Id, null, Now, Now, "fresh", "sensor", sensor.CanonicalState);

        var silenced = DeviceSummaryPatch.Apply(sensor, frame with { Silent = true });
        DeviceReachability.IsUnreachable(silenced).Should().BeTrue();
        DeviceReachability.IsUnreachable(DeviceSummaryPatch.Apply(silenced, frame)).Should().BeTrue("a frame that does not say keeps the verdict");
        DeviceReachability.IsUnreachable(DeviceSummaryPatch.Apply(silenced, frame with { Silent = false })).Should().BeFalse();
    }

    [GeneratedRegex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex GuidText();

    [GeneratedRegex(@"\d{4}-\d{2}-\d{2}T")]
    private static partial Regex IsoTimestamp();
}
