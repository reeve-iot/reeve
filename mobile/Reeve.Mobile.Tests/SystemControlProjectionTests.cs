using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Android;

namespace Reeve.Mobile.Tests;

public sealed class SystemControlProjectionTests
{
    private static readonly Guid DeviceId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
    private static readonly DateTimeOffset CapturedAt = new(2026, 7, 25, 9, 30, 0, TimeSpan.Zero);
    private const string HouseName = "Willow Cottage";

    private static CanonicalCapabilityStateValue Toggle(bool on) => new(CapabilityKind.Toggle, Toggle: on);

    private static CanonicalCapabilityStateValue Number(double value) => new(CapabilityKind.Number, Number: value);

    private static CanonicalCapabilityStateValue Token(string token) => new(CapabilityKind.Enum, Text: token);

    private static IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> State(
        params (string Key, CanonicalCapabilityStateValue? Value)[] entries)
    {
        var map = new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.Ordinal);
        foreach (var (key, value) in entries)
        {
            map[key] = value;
        }

        return map;
    }

    private static CapabilityAvailability Cap(
        string key,
        CapabilityKind kind,
        bool critical = false,
        double? min = null,
        double? max = null,
        double? step = null,
        params ChannelLabel[] channelLabels) =>
        new(
            key,
            kind,
            Controllable: true,
            Label: key,
            AllowedTokens: null,
            Unit: null,
            Min: min,
            Max: max,
            Step: step,
            ChannelLabels: channelLabels.Length == 0 ? null : channelLabels,
            IsCritical: critical);

    private static TypedDeviceSummaryResponse Device(
        string deviceType,
        DeviceType descriptorType,
        CapabilityAvailability[] capabilities,
        (string Key, CanonicalCapabilityStateValue? Value)[] state,
        string friendlyName = "Hall lamp",
        string? roomName = "Hallway",
        string availability = "online",
        string freshness = "fresh") =>
        new(
            Id: DeviceId,
            SourceId: "src-1",
            FriendlyName: friendlyName,
            DeviceType: deviceType,
            Availability: availability,
            RoomId: roomName is null ? null : Guid.Parse("11111111-1111-1111-1111-111111111111"),
            RoomName: roomName,
            CategoryId: null,
            CategoryKey: null,
            CategoryName: null,
            CapturedAtUtc: CapturedAt,
            LastSeenAtUtc: CapturedAt,
            Freshness: freshness,
            IsControllable: true,
            EffectiveAccess: new EffectiveDeviceAccessResponse(DeviceId, true, true, "test", null),
            UnmappedProperties: Array.Empty<UnmappedPropertyResponse>(),
            Capabilities: null,
            AvailabilityDescriptor: new CapabilityAvailabilityDescriptor(descriptorType, capabilities),
            CanonicalState: State(state));

    private static TypedDeviceSummaryResponse DimmableLight(bool? isOn, double? brightnessPercent)
    {
        var state = new List<(string, CanonicalCapabilityStateValue?)>();
        if (isOn is bool on)
        {
            state.Add(("light.isOn", Toggle(on)));
        }

        if (brightnessPercent is double pct)
        {
            state.Add(("light.brightness", Number(pct)));
        }

        return Device(
            "light",
            DeviceType.Light,
            [Cap("light.isOn", CapabilityKind.Toggle), Cap("light.brightness", CapabilityKind.Number, min: 0, max: 100, step: 1)],
            state.ToArray());
    }

    private static TypedDeviceSummaryResponse Thermostat(
        double? setpoint,
        double? min = null,
        double? max = null,
        double? step = null,
        bool declareBounds = true)
    {
        var state = setpoint is double sp
            ? new[] { ("climate.targetTemperature", (CanonicalCapabilityStateValue?)Number(sp)) }
            : [];

        var cap = declareBounds
            ? Cap("climate.targetTemperature", CapabilityKind.Number, min: min, max: max, step: step)
            : Cap("climate.targetTemperature", CapabilityKind.Number);

        return Device("climate", DeviceType.Climate, [cap], state, friendlyName: "Hall thermostat");
    }

    private static TypedDeviceSummaryResponse Sockets(bool critical, params (int Index, string Label, bool IsOn)[] gangs)
    {
        var labels = gangs.Select(g => new ChannelLabel(g.Index, g.Label)).ToArray();
        var state = gangs
            .Select(g => ($"outlet.channels[{g.Index}].isOn", (CanonicalCapabilityStateValue?)Toggle(g.IsOn)))
            .ToArray();

        return Device(
            "outlet",
            DeviceType.Outlet,
            [Cap("outlet.channels", CapabilityKind.Channel, critical: critical, channelLabels: labels)],
            state,
            friendlyName: "Server socket",
            roomName: "Study");
    }

    private static TypedDeviceSummaryResponse Cover(
        string? deviceClass,
        bool critical = false,
        string friendlyName = "Kitchen blind")
    {
        var state = new List<(string, CanonicalCapabilityStateValue?)> { ("cover.position", Number(60)) };
        if (deviceClass is not null)
        {
            state.Add(("cover.deviceClass", Token(deviceClass)));
        }

        return Device(
            "cover",
            DeviceType.Cover,
            [Cap("cover.position", CapabilityKind.Number, critical: critical, min: 0, max: 100, step: 1)],
            state.ToArray(),
            friendlyName: friendlyName);
    }

    private static SystemControlDescriptor Single(TypedDeviceSummaryResponse device, string? houseName = HouseName)
    {
        var descriptors = SystemControlProjection.Project(device, houseName);
        descriptors.Should().ContainSingle("the device publishes exactly one control");
        return descriptors[0];
    }

    [Fact]
    public void Structure_carries_the_reeve_marker_and_is_distinguishable_from_the_bare_house_name()
    {
        var control = Single(DimmableLight(isOn: true, brightnessPercent: 40));

        control.Structure.Should().Be("Willow Cottage (Reeve)");
        control.Structure.Should().NotBe(HouseName);
        control.Zone.Should().Be("Hallway");
    }

    [Fact]
    public void An_unavailable_house_name_omits_the_structure_and_still_publishes_the_control()
    {
        var control = Single(DimmableLight(isOn: true, brightnessPercent: 40), houseName: null);

        control.Structure.Should().BeNull();
        control.Zone.Should().Be("Hallway");
        control.TemplateKind.Should().Be(SystemControlTemplateKind.ToggleRange);
    }

    [Fact]
    public void A_blank_house_name_omits_the_structure_rather_than_publishing_a_bare_marker()
    {
        var control = Single(DimmableLight(isOn: true, brightnessPercent: 40), houseName: "   ");

        control.Structure.Should().BeNull();
    }

    [Fact]
    public void A_device_with_no_room_publishes_no_zone_and_an_empty_subtitle()
    {
        var device = Device(
            "fan",
            DeviceType.Fan,
            [Cap("fan.isOn", CapabilityKind.Toggle)],
            [("fan.isOn", Toggle(true))],
            friendlyName: "Desk fan",
            roomName: null);

        var control = Single(device);

        control.Zone.Should().BeNull();
        control.Subtitle.Should().BeEmpty();
        control.Title.Should().Be("Desk fan");
    }

    private static readonly IReadOnlyDictionary<DeviceType, (bool Published, bool LockScreenOperable)> Decisions =
        new Dictionary<DeviceType, (bool, bool)>
        {
            [DeviceType.Light] = (true, true),
            [DeviceType.Switch] = (true, true),
            [DeviceType.Outlet] = (true, true),
            [DeviceType.Fan] = (true, true),
            [DeviceType.AirPurifier] = (true, true),

            [DeviceType.Cover] = (true, false),

            [DeviceType.Climate] = (true, false),
            [DeviceType.Lock] = (true, false),

            [DeviceType.Sensor] = (false, false),
            [DeviceType.SmokeCoDetector] = (false, false),
            [DeviceType.GasDetector] = (false, false),
            [DeviceType.Valve] = (false, false),
            [DeviceType.Coordinator] = (false, false),
            [DeviceType.Siren] = (false, false),
            [DeviceType.Humidifier] = (false, false),
            [DeviceType.WaterHeater] = (false, false),
            [DeviceType.Vacuum] = (false, false),
            [DeviceType.SceneController] = (false, false),
            [DeviceType.MediaPlayer] = (false, false),
            [DeviceType.AlarmControlPanel] = (false, false),
            [DeviceType.Unknown] = (false, false),

            [DeviceType.Camera] = (false, false),
            [DeviceType.Chime] = (false, false),
            [DeviceType.Appliance] = (false, false),
            [DeviceType.EvCharger] = (false, false),
        };

    public static TheoryData<DeviceType> EveryCanonicalDeviceType()
    {
        var data = new TheoryData<DeviceType>();
        foreach (var type in Enum.GetValues<DeviceType>())
        {
            data.Add(type);
        }

        return data;
    }

    [Fact]
    public void Every_canonical_device_type_has_a_recorded_lock_screen_decision()
    {
        Decisions.Keys.Should().BeEquivalentTo(Enum.GetValues<DeviceType>());
    }

    [Theory]
    [MemberData(nameof(EveryCanonicalDeviceType))]
    public void AuthRequired_is_false_only_for_the_exhaustive_allowlist(DeviceType type)
    {
        var (published, lockScreenOperable) = Decisions[type];
        var token = type.ToString().ToLowerInvariant();

        var device = Device(
            token,
            type,
            [
                Cap("switch.channels", CapabilityKind.Channel, channelLabels: new ChannelLabel(1, "State")),
                Cap("outlet.channels", CapabilityKind.Channel, channelLabels: new ChannelLabel(1, "State")),
                Cap("light.isOn", CapabilityKind.Toggle),
                Cap("fan.isOn", CapabilityKind.Toggle),
                Cap("lock.lockState", CapabilityKind.Enum),
                Cap("climate.targetTemperature", CapabilityKind.Number, min: 5, max: 30, step: 0.5),
                Cap("cover.position", CapabilityKind.Number, min: 0, max: 100, step: 1),
            ],
            [
                ("switch.channels[1].isOn", Toggle(true)),
                ("outlet.channels[1].isOn", Toggle(true)),
                ("light.isOn", Toggle(true)),
                ("fan.isOn", Toggle(true)),
                ("lock.lockState", Token("locked")),
                ("climate.targetTemperature", Number(21)),
                ("cover.position", Number(50)),
            ]);

        var controls = SystemControlProjection.Project(device, HouseName);

        if (!published)
        {
            controls.Should().BeEmpty($"'{token}' is not one of the types the Device Controls panel publishes");
            return;
        }

        controls.Should().NotBeEmpty($"'{token}' is published by the Device Controls panel");
        controls.Should().NotBeEmpty().And.OnlyContain(
            c => c.AuthRequired == !lockScreenOperable,
            $"'{token}' lock-screen-operable == {lockScreenOperable}");
    }

    [Fact]
    public void A_lock_always_requires_authentication()
    {
        var device = Device(
            "lock",
            DeviceType.Lock,
            [Cap("lock.lockState", CapabilityKind.Enum)],
            [("lock.lockState", Token("locked"))],
            friendlyName: "Front door");

        Single(device).AuthRequired.Should().BeTrue();
    }

    [Fact]
    public void A_critical_outlet_requires_authentication_even_though_outlets_are_on_the_allowlist()
    {
        var control = Single(Sockets(critical: true, (1, "State", true)));

        control.AuthRequired.Should().BeTrue();
        control.CriticalCapabilityKeys.Should().ContainSingle().Which.Should().Be("outlet.channels[1].isOn");
    }

    [Fact]
    public void A_device_whose_critical_flags_cannot_be_read_asks_before_every_command_it_takes()
    {
        var light = DimmableLight(true, 50) with { AvailabilityDescriptor = null };
        var sockets = Sockets(critical: false, (1, "State", true)) with { AvailabilityDescriptor = null };

        var control = Single(light);

        control.AuthRequired.Should().BeTrue();
        control.CriticalCapabilityKeys.Should().Contain(["light.isOn", "light.brightness"]);
        SystemControlProjection.Project(sockets, HouseName).Should().BeEmpty("a gang has no identity without a descriptor, so there is nothing to operate");
    }

    [Fact]
    public void A_device_that_declares_nothing_critical_is_not_asked_about()
    {
        var control = Single(DimmableLight(true, 50));

        control.AuthRequired.Should().BeFalse();
        control.CriticalCapabilityKeys.Should().BeEmpty();
    }

    [Fact]
    public void A_non_critical_outlet_stays_lock_screen_operable_and_reports_no_critical_keys()
    {
        var control = Single(Sockets(critical: false, (1, "State", true)));

        control.AuthRequired.Should().BeFalse();
        control.CriticalCapabilityKeys.Should().BeEmpty();
    }

    [Fact]
    public void A_critical_brightness_capability_is_reported_without_marking_the_power_capability_critical()
    {
        var device = Device(
            "light",
            DeviceType.Light,
            [
                Cap("light.isOn", CapabilityKind.Toggle),
                Cap("light.brightness", CapabilityKind.Number, critical: true, min: 0, max: 100, step: 1),
            ],
            [("light.isOn", Toggle(true)), ("light.brightness", Number(50))]);

        var control = Single(device);

        control.AuthRequired.Should().BeTrue();
        control.CriticalCapabilityKeys.Should().Equal("light.brightness");
    }

    [Fact]
    public void A_dimmable_light_with_a_null_brightness_degrades_to_a_toggle_and_stays_commandable()
    {
        var control = Single(DimmableLight(isOn: true, brightnessPercent: null));

        control.TemplateKind.Should().Be(SystemControlTemplateKind.Toggle);
        control.Range.Should().BeNull();
        control.IsOn.Should().BeTrue();
        control.Status.Should().Be(SystemControlStatus.Ok, "the light is still commandable");
    }

    [Fact]
    public void An_absent_brightness_never_fabricates_a_current_of_min()
    {
        var control = Single(DimmableLight(isOn: true, brightnessPercent: null));

        control.Range.Should().BeNull();
    }

    [Fact]
    public void A_known_brightness_emits_a_toggle_range_on_the_vendor_scale()
    {
        var control = Single(DimmableLight(isOn: true, brightnessPercent: 40));

        control.TemplateKind.Should().Be(SystemControlTemplateKind.ToggleRange);
        control.Range.Should().NotBeNull();
        control.Range!.TemplateId.Should().Be("brightness_range");
        control.Range.Min.Should().Be(0f);
        control.Range.Max.Should().Be(255f);
        control.Range.Current.Should().Be(102f, "40% of the 0-255 scale");
        control.Range.Step.Should().Be(1f);
    }

    [Fact]
    public void An_out_of_range_brightness_is_clamped_into_the_emitted_scale()
    {
        var control = Single(DimmableLight(isOn: true, brightnessPercent: 140));

        control.Range.Should().NotBeNull();
        control.Range!.Current.Should().Be(255f);
        control.Range.Current.Should().BeInRange(control.Range.Min, control.Range.Max);
    }

    [Fact]
    public void A_brightness_of_nan_emits_no_range_and_degrades_to_a_toggle()
    {
        var control = Single(DimmableLight(isOn: true, brightnessPercent: double.NaN));

        control.TemplateKind.Should().Be(SystemControlTemplateKind.Toggle);
        control.Range.Should().BeNull();
    }

    [Fact]
    public void A_light_whose_toggle_and_range_are_both_unknown_emits_no_template_at_all()
    {
        var control = Single(DimmableLight(isOn: null, brightnessPercent: null));

        control.TemplateKind.Should().Be(SystemControlTemplateKind.None);
        control.Range.Should().BeNull();
        control.Status.Should().Be(SystemControlStatus.Unknown);
        control.StatusText.Should().NotBeNullOrWhiteSpace("a withheld template must say why");
    }

    [Fact]
    public void A_thermostat_with_a_known_setpoint_emits_a_range_from_the_declared_bounds()
    {
        var control = Single(Thermostat(setpoint: 21.5, min: 4, max: 35, step: 0.5));

        control.TemplateKind.Should().Be(SystemControlTemplateKind.Range);
        control.Range.Should().NotBeNull();
        control.Range!.TemplateId.Should().Be("temp_range");
        control.Range.Min.Should().Be(4f);
        control.Range.Max.Should().Be(35f);
        control.Range.Current.Should().Be(21.5f);
        control.Range.Step.Should().Be(0.5f);
        control.AuthRequired.Should().BeTrue("climate is outside the allowlist");
    }

    [Fact]
    public void An_absent_setpoint_emits_no_range_and_never_opens_the_slider_at_min()
    {
        var control = Single(Thermostat(setpoint: null, min: 5, max: 30, step: 0.5));

        control.TemplateKind.Should().Be(SystemControlTemplateKind.None);
        control.Range.Should().BeNull();
        control.Status.Should().Be(SystemControlStatus.Unknown);
        control.StatusText.Should().NotBeNullOrWhiteSpace();
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void A_non_finite_setpoint_emits_no_range(double setpoint)
    {
        var control = Single(Thermostat(setpoint: setpoint, min: 5, max: 30, step: 0.5));

        control.TemplateKind.Should().Be(SystemControlTemplateKind.None);
        control.Range.Should().BeNull();
    }

    [Fact]
    public void A_max_of_nan_emits_no_range_even_though_aosp_would_accept_it()
    {
        var control = Single(Thermostat(setpoint: 21, min: 5, max: double.NaN, step: 0.5));

        control.TemplateKind.Should().Be(SystemControlTemplateKind.None);
        control.Range.Should().BeNull();
    }

    [Theory]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void An_infinite_min_emits_no_range(double min)
    {
        var control = Single(Thermostat(setpoint: 21, min: min, max: 30, step: 0.5));

        control.TemplateKind.Should().Be(SystemControlTemplateKind.None);
        control.Range.Should().BeNull();
    }

    [Fact]
    public void A_bound_that_overflows_the_emitted_float_scale_emits_no_range()
    {
        var control = Single(Thermostat(setpoint: 21, min: 5, max: 1e300, step: 0.5));

        control.TemplateKind.Should().Be(SystemControlTemplateKind.None);
        control.Range.Should().BeNull();
    }

    [Fact]
    public void Inverted_declared_bounds_emit_no_range()
    {
        var control = Single(Thermostat(setpoint: 21, min: 30, max: 5, step: 0.5));

        control.TemplateKind.Should().Be(SystemControlTemplateKind.None);
        control.Range.Should().BeNull();
    }

    [Fact]
    public void A_setpoint_outside_the_declared_bounds_is_clamped_rather_than_dropped()
    {
        var control = Single(Thermostat(setpoint: 40, min: 5, max: 30, step: 0.5));

        control.TemplateKind.Should().Be(SystemControlTemplateKind.Range);
        control.Range.Should().NotBeNull();
        control.Range!.Current.Should().Be(30f);
    }

    [Theory]
    [InlineData(0d)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(-1d)]
    public void A_zero_or_invalid_declared_step_keeps_the_range_and_falls_back_to_the_capability_granularity(double step)
    {
        var control = Single(Thermostat(setpoint: 21, min: 5, max: 30, step: step));

        control.TemplateKind.Should().Be(SystemControlTemplateKind.Range);
        control.Range.Should().NotBeNull();
        control.Range!.Step.Should().Be(0.5f);
        control.Range.Current.Should().Be(21f);
    }

    [Fact]
    public void An_absent_declared_step_keeps_the_range_and_falls_back_to_the_capability_granularity()
    {
        var control = Single(Thermostat(setpoint: 21, min: 5, max: 30, step: null));

        control.TemplateKind.Should().Be(SystemControlTemplateKind.Range);
        control.Range!.Step.Should().Be(0.5f);
    }

    [Fact]
    public void A_declared_step_that_rounds_to_zero_on_the_emitted_scale_is_floored_not_dropped()
    {
        var control = Single(Thermostat(setpoint: 21, min: 5, max: 30, step: 1e-60));

        control.TemplateKind.Should().Be(SystemControlTemplateKind.Range);
        control.Range.Should().NotBeNull();
        control.Range!.Step.Should().BeGreaterThan(0f);
        float.IsFinite(control.Range.Step).Should().BeTrue();
    }

    [Fact]
    public void Every_emitted_range_satisfies_the_four_aosp_validate_conditions()
    {
        var devices = new[]
        {
            DimmableLight(isOn: true, brightnessPercent: 0),
            DimmableLight(isOn: false, brightnessPercent: 100),
            DimmableLight(isOn: true, brightnessPercent: -20),
            Thermostat(setpoint: 21, min: 5, max: 30, step: 0.5),
            Thermostat(setpoint: -40, min: 5, max: 30, step: 0d),
            Thermostat(setpoint: 21, min: 5, max: 30, step: 1e-60),
            Thermostat(setpoint: 21, declareBounds: false),
        };

        var ranges = devices
            .SelectMany(d => SystemControlProjection.Project(d, HouseName))
            .Select(c => c.Range)
            .Where(r => r is not null)
            .Select(r => r!)
            .ToArray();

        ranges.Should().NotBeEmpty();
        foreach (var range in ranges)
        {
            float.IsFinite(range.Min).Should().BeTrue();
            float.IsFinite(range.Max).Should().BeTrue();
            float.IsFinite(range.Current).Should().BeTrue();
            float.IsFinite(range.Step).Should().BeTrue();
            range.Min.Should().BeLessThanOrEqualTo(range.Max);
            range.Current.Should().BeInRange(range.Min, range.Max);
            range.Step.Should().BeGreaterThan(0f);
        }
    }

    [Fact]
    public void Emitted_formats_are_java_patterns_not_dotnet_placeholders()
    {
        var formats = new[]
        {
            Single(DimmableLight(isOn: true, brightnessPercent: 40)).Range!.Format,
            Single(Thermostat(setpoint: 21, min: 5, max: 30, step: 0.5)).Range!.Format,
            Single(Cover("blind")).Range!.Format,
        };

        formats.Should().NotBeEmpty().And.OnlyContain(f => !f.Contains('{'));
        formats.Should().Equal("%.0f", "%.1f°C", "%.0f%%");
    }

    [Fact]
    public void A_cover_emits_a_percent_range()
    {
        var control = Single(Cover("blind"));

        control.TemplateKind.Should().Be(SystemControlTemplateKind.Range);
        control.Range!.TemplateId.Should().Be("position_range");
        control.Range.Current.Should().Be(60f);
        control.AuthRequired.Should().BeFalse("a cover that DECLARES itself a blind is on the allowlist");
    }

    [Fact]
    public void A_garage_cover_requires_authentication_even_though_cover_is_on_the_type_allowlist()
    {
        var control = Single(Cover("garage", friendlyName: "Garage door"));

        control.TemplateKind.Should().Be(SystemControlTemplateKind.Range, "the control is still published");
        control.AuthRequired.Should().BeTrue("a garage door must never be operable from the lock screen");
        control.CriticalCapabilityKeys.Should().BeEmpty(
            "the guard must NOT depend on an admin having flagged the capability critical");
    }

    [Theory]
    [InlineData("blind")]
    [InlineData("curtain")]
    [InlineData("shade")]
    public void A_cover_that_declares_a_safe_class_stays_lock_screen_operable(string deviceClass)
    {
        Single(Cover(deviceClass)).AuthRequired.Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("gate")]
    [InlineData("")]
    [InlineData("   ")]
    public void A_cover_with_no_recognised_class_fails_closed(string? deviceClass)
    {
        Single(Cover(deviceClass)).AuthRequired.Should().BeTrue();
    }

    [Fact]
    public void The_cover_class_gate_is_case_insensitive_on_the_canonical_token()
    {
        Single(Cover("Blind")).AuthRequired.Should().BeFalse();
        Single(Cover("GARAGE")).AuthRequired.Should().BeTrue();
    }

    [Fact]
    public void A_cover_class_reported_under_the_wrong_capability_kind_fails_closed()
    {
        var device = Device(
            "cover",
            DeviceType.Cover,
            [Cap("cover.position", CapabilityKind.Number, min: 0, max: 100, step: 1)],
            [("cover.position", Number(60)), ("cover.deviceClass", new CanonicalCapabilityStateValue(
                CapabilityKind.Text, Text: "blind"))],
            friendlyName: "Kitchen blind");

        Single(device).AuthRequired.Should().BeTrue();
    }

    [Fact]
    public void A_critical_blind_still_requires_authentication()
    {
        var control = Single(Cover("blind", critical: true));

        control.AuthRequired.Should().BeTrue();
        control.CriticalCapabilityKeys.Should().ContainSingle().Which.Should().Be("cover.position");
    }

    [Theory]
    [InlineData("locked", true)]
    [InlineData("unlocked", false)]
    [InlineData("jammed", false)]
    public void A_lock_is_on_only_when_it_is_locked(string lockState, bool expectedIsOn)
    {
        var device = Device(
            "lock",
            DeviceType.Lock,
            [Cap("lock.lockState", CapabilityKind.Enum)],
            [("lock.lockState", Token(lockState))],
            friendlyName: "Front door");

        Single(device).IsOn.Should().Be(expectedIsOn);
    }

    [Fact]
    public void A_lock_with_an_unknown_state_reads_as_off_which_is_the_secured_direction_to_tap()
    {
        var device = Device(
            "lock",
            DeviceType.Lock,
            [Cap("lock.lockState", CapabilityKind.Enum)],
            [],
            friendlyName: "Front door");

        var control = Single(device);

        control.TemplateKind.Should().Be(SystemControlTemplateKind.Toggle, "the door must stay operable");
        control.IsOn.Should().BeFalse("ON commits 'locked', so an unknown lock must not invite an unlock tap");
        control.Status.Should().Be(SystemControlStatus.Unknown);
    }

    [Fact]
    public void A_single_gang_socket_keeps_the_device_name_and_puts_the_room_in_the_subtitle()
    {
        var control = Single(Sockets(critical: false, (1, "State", true)));

        control.ControlId.Should().Be($"{DeviceId}:ch1");
        control.Title.Should().Be("Server socket");
        control.Subtitle.Should().Be("Study");
        control.TemplateKind.Should().Be(SystemControlTemplateKind.Toggle);
        control.IsOn.Should().BeTrue();
    }

    [Fact]
    public void A_multi_gang_socket_titles_per_gang_and_demotes_the_device_name()
    {
        var controls = SystemControlProjection.Project(
            Sockets(critical: false, (1, "Left", true), (2, "Right", false)),
            HouseName);

        controls.Should().HaveCount(2);
        controls[0].ControlId.Should().Be($"{DeviceId}:ch1");
        controls[0].Title.Should().Be("Left");
        controls[0].Subtitle.Should().Be("Server socket");
        controls[0].IsOn.Should().BeTrue();
        controls[1].ControlId.Should().Be($"{DeviceId}:ch2");
        controls[1].Title.Should().Be("Right");
        controls[1].IsOn.Should().BeFalse();

        controls.Should().NotBeEmpty().And.OnlyContain(c => c.Structure == "Willow Cottage (Reeve)" && c.Zone == "Study");
    }

    [Fact]
    public void A_switch_whose_gang_index_cannot_be_resolved_publishes_nothing()
    {
        var device = Device(
            "switch",
            DeviceType.Switch,
            [Cap("switch.channels", CapabilityKind.Channel)],
            [],
            friendlyName: "Hallway switch");

        SystemControlProjection.Project(device, HouseName).Should().BeEmpty();
    }

    [Fact]
    public void Projection_omits_read_only_declared_gangs_but_keeps_controllable_gangs()
    {
        var channels = new CapabilityAvailability("switch.channels", CapabilityKind.Channel, true, "Channels")
        {
            Channels = [new ChannelDeclaration(3, "relay", "Relay"), new ChannelDeclaration(8, "input", "Input", Controllable: false)],
        };
        var device = Device("switch", DeviceType.Switch, [channels],
        [
            ("switch.channels[3].isOn", Toggle(true)),
            ("switch.channels[8].isOn", Toggle(true)),
        ]);

        var controls = SystemControlProjection.Project(device, HouseName);

        controls.Select(control => control.ControlId).Should().Equal($"{DeviceId}:ch3");
        controls[0].IsOn.Should().BeTrue();
    }

    [Theory]
    [InlineData("sensor")]
    [InlineData("banana")]
    [InlineData("")]
    [InlineData("19")]
    public void An_unpublishable_or_unrecognised_device_type_produces_no_descriptor(string deviceType)
    {
        var device = Device(
            deviceType,
            DeviceType.Unknown,
            [Cap("light.isOn", CapabilityKind.Toggle)],
            [("light.isOn", Toggle(true))]);

        SystemControlProjection.Project(device, HouseName).Should().BeEmpty();
    }

    [Fact]
    public void The_device_type_token_is_the_canonical_lowercase_token_the_head_maps_from()
    {
        Single(DimmableLight(isOn: true, brightnessPercent: 10)).DeviceTypeToken.Should().Be("light");
        Single(Sockets(critical: false, (1, "State", true))).DeviceTypeToken.Should().Be("outlet");
    }

    [Fact]
    public void An_offline_device_publishes_a_disabled_control_rather_than_disappearing()
    {
        var device = Device(
            "fan",
            DeviceType.Fan,
            [Cap("fan.isOn", CapabilityKind.Toggle)],
            [("fan.isOn", Toggle(true))],
            friendlyName: "Desk fan",
            availability: "offline");

        var control = Single(device);

        control.Status.Should().Be(SystemControlStatus.Disabled);
        control.StatusText.Should().Be("Offline");
    }

    [Fact]
    public void An_orphaned_device_is_offline_like_everywhere_else()
    {
        var control = Single(Device(
            "fan",
            DeviceType.Fan,
            [Cap("fan.isOn", CapabilityKind.Toggle)],
            [("fan.isOn", Toggle(true))],
            availability: "orphaned"));

        control.Status.Should().Be(SystemControlStatus.Disabled);
        control.StatusText.Should().Be("Offline");
    }

    [Fact]
    public void A_device_with_no_state_is_disabled_and_reads_unavailable_while_an_offline_one_reads_offline()
    {
        var fan = Device("fan", DeviceType.Fan, [Cap("fan.isOn", CapabilityKind.Toggle)], [("fan.isOn", Toggle(true))]);

        var stateless = Single(fan with { CanonicalState = null });
        stateless.Status.Should().Be(SystemControlStatus.Disabled);
        stateless.StatusText.Should().Be("Unavailable", "the server does not call it offline");

        Single(fan with { Silent = true }).StatusText.Should().Be("Unavailable");
        Single(fan with { Availability = "offline" }).StatusText.Should().Be("Offline");
        Single(fan).Status.Should().Be(SystemControlStatus.Ok);
    }

    [Fact]
    public void Stale_freshness_alone_does_not_make_an_online_device_offline()
    {
        var control = Single(Device(
            "fan",
            DeviceType.Fan,
            [Cap("fan.isOn", CapabilityKind.Toggle)],
            [("fan.isOn", Toggle(true))],
            availability: "online",
            freshness: "offline"));

        control.Status.Should().Be(SystemControlStatus.Ok);
    }

    [Fact]
    public void A_thermostat_reports_its_current_temperature_as_status_text()
    {
        var device = Device(
            "climate",
            DeviceType.Climate,
            [Cap("climate.targetTemperature", CapabilityKind.Number, min: 5, max: 30, step: 0.5)],
            [("climate.currentTemperature", Number(19.4)), ("climate.targetTemperature", Number(21))],
            friendlyName: "Hall thermostat");

        Single(device).StatusText.Should().Be("19.4°C");
    }

    [Fact]
    public void CapturedAtUtc_is_carried_verbatim_for_staleness_rendering()
    {
        Single(DimmableLight(isOn: true, brightnessPercent: 10)).CapturedAtUtc.Should().Be(CapturedAt);
    }
}
