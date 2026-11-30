using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.ViewModels.Climate;
using Reeve.Mobile.Core.ViewModels.Controls;

namespace Reeve.Mobile.Tests;

public sealed class ClimateSheetProjectionTests
{
    private static readonly string[] AllExtras = [ClimateKeys.Fan, ClimateKeys.Swing, ClimateKeys.SwingHorizontal, ClimateKeys.Preset];

    [Fact]
    public void A_full_air_conditioner_offers_its_setpoint_every_mode_and_each_further_choice()
    {
        var view = ClimateFixtures.View(ClimateFixtures.AirConditioner());

        view.Surface.Setpoint.Should().NotBeNull();
        view.Surface.Setpoint!.Min.Should().Be(16);
        view.Surface.Setpoint.Max.Should().Be(30);
        view.Surface.Mode!.Options.Select(o => o.Token).Should().Equal("system_off", "heat", "cool", "auto", "dry", "fan_only");
        view.Surface.Extras.Select(e => e.Key).Should().Equal(AllExtras);
    }

    [Fact]
    public void Every_mode_of_an_air_conditioner_wears_a_glyph_and_never_a_letter()
    {
        var view = ClimateFixtures.View(ClimateFixtures.AirConditioner());

        view.Surface.Mode!.Options.Should().NotBeEmpty().And.OnlyContain(option => option.GlyphKey != null);
    }

    [Theory]
    [InlineData(ClimateKeys.Fan)]
    [InlineData(ClimateKeys.Swing)]
    [InlineData(ClimateKeys.SwingHorizontal)]
    [InlineData(ClimateKeys.Preset)]
    public void A_choice_the_device_does_not_declare_is_absent(string missing)
    {
        var view = ClimateFixtures.View(ClimateFixtures.AirConditioner(without: [missing]));

        view.Surface.Extras.Select(e => e.Key).Should().Equal(AllExtras.Where(key => key != missing));
        view.Surface.Setpoint.Should().NotBeNull();
        view.Surface.Mode.Should().NotBeNull();
    }

    [Fact]
    public void A_device_with_a_setpoint_and_nothing_else_gets_the_dial_alone()
    {
        var view = ClimateFixtures.View(ClimateFixtures.AirConditioner(without: [ClimateKeys.Mode, ClimateKeys.Running, ClimateKeys.Current, .. AllExtras]));

        view.Surface.Setpoint.Should().NotBeNull();
        view.Surface.Mode.Should().BeNull();
        view.Surface.Extras.Should().BeEmpty();
        view.Report.CurrentText.Should().BeNull();
        view.Report.Badge.Should().BeNull();
    }

    [Fact]
    public void A_device_with_an_on_off_mode_and_a_setpoint_gets_those_two()
    {
        var view = ClimateFixtures.View(ClimateFixtures.AirConditioner(modes: ["system_off", "heat"], without: [ClimateKeys.Running, ClimateKeys.Current, .. AllExtras]));

        view.Surface.Setpoint.Should().NotBeNull();
        view.Surface.Mode!.Options.Select(o => o.Display).Should().Equal("Off", "Heat");
        view.Surface.Extras.Should().BeEmpty();
    }

    [Fact]
    public void A_device_with_a_mode_and_no_setpoint_has_no_dial()
    {
        var view = ClimateFixtures.View(ClimateFixtures.AirConditioner(without: [ClimateKeys.Target]));

        view.Surface.Setpoint.Should().BeNull();
        view.Surface.Mode.Should().NotBeNull();
    }

    [Fact]
    public void A_target_with_no_domain_to_draw_reads_as_text_instead_of_a_dial()
    {
        var detail = ClimateFixtures.AirConditioner(targetCapability: new CapabilityAvailability(ClimateKeys.Target, CapabilityKind.Number, true, "Target", Unit: "index"));
        var view = ClimateFixtures.View(detail);

        view.Surface.Setpoint.Should().BeNull();
        view.Report.ReadOnlyTargetText.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void A_view_only_account_changes_nothing()
    {
        var view = ClimateFixtures.View(ClimateFixtures.AirConditioner(canControl: false));

        view.Surface.Setpoint!.IsControllable.Should().BeFalse();
        view.Surface.Mode!.IsControllable.Should().BeFalse();
        view.Surface.Extras.Should().NotBeEmpty().And.OnlyContain(extra => !extra.IsControllable);
    }

    [Fact]
    public void A_part_the_driver_declares_read_only_is_read_only_beside_controllable_ones()
    {
        var view = ClimateFixtures.View(ClimateFixtures.AirConditioner(readOnly: [ClimateKeys.Swing]));

        view.Surface.Extras.Single(e => e.Key == ClimateKeys.Swing).IsControllable.Should().BeFalse();
        view.Surface.Extras.Single(e => e.Key == ClimateKeys.Fan).IsControllable.Should().BeTrue();
        view.Surface.Mode!.IsControllable.Should().BeTrue();
    }

    [Fact]
    public void A_critical_capability_stays_settable_for_the_account_and_is_marked_critical()
    {
        var view = ClimateFixtures.View(ClimateFixtures.AirConditioner(critical: [ClimateKeys.Target, ClimateKeys.Mode]));

        view.Surface.Setpoint!.IsControllable.Should().BeTrue();
        view.Surface.Setpoint.IsCritical.Should().BeTrue();
        view.Surface.Mode!.IsControllable.Should().BeTrue();
        view.Surface.Mode.IsCritical.Should().BeTrue();
        view.Surface.Extras.Single(e => e.Key == ClimateKeys.Fan).IsCritical.Should().BeFalse();
        view.Surface.HasCriticalPart.Should().BeTrue();
    }

    [Fact]
    public void A_surface_with_nothing_critical_has_no_critical_part()
    {
        ClimateFixtures.View(ClimateFixtures.AirConditioner()).Surface.HasCriticalPart.Should().BeFalse();
    }

    [Theory]
    [InlineData(ClimateKeys.HeatingSetpoint)]
    [InlineData(ClimateKeys.CoolingSetpoint)]
    [InlineData(ClimateKeys.TargetHumidity)]
    public void A_setpoint_or_humidity_target_appears_only_when_the_device_declares_it(string key)
    {
        var declared = ClimateFixtures.View(ClimateFixtures.AirConditioner(with: [key]));
        var absent = ClimateFixtures.View(ClimateFixtures.AirConditioner());

        declared.Surface.Numbers.Select(n => n.Key).Should().Equal(key);
        declared.Surface.Numbers.Single().IsControllable.Should().BeTrue();
        declared.Report.Numbers.Should().ContainKey(key);
        absent.Surface.Numbers.Should().BeEmpty();
    }

    [Fact]
    public void Each_part_of_a_device_declaring_all_three_is_there_in_order()
    {
        var view = ClimateFixtures.View(ClimateFixtures.AirConditioner(with: [ClimateKeys.TargetHumidity, ClimateKeys.CoolingSetpoint, ClimateKeys.HeatingSetpoint]));

        view.Surface.Numbers.Select(n => n.Key).Should().Equal(ClimateKeys.HeatingSetpoint, ClimateKeys.CoolingSetpoint, ClimateKeys.TargetHumidity);
        view.Surface.Numbers.Single(n => n.Key == ClimateKeys.TargetHumidity).Step.Should().Be(5);
    }

    [Fact]
    public void A_device_with_dual_setpoints_and_no_single_target_still_has_a_usable_setpoint()
    {
        var detail = ClimateFixtures.AirConditioner(
            without: [ClimateKeys.Target, ClimateKeys.Mode, ClimateKeys.Fan, ClimateKeys.Swing, ClimateKeys.SwingHorizontal, ClimateKeys.Preset],
            with: [ClimateKeys.HeatingSetpoint, ClimateKeys.CoolingSetpoint]);
        var view = ClimateFixtures.View(detail);

        ClimateSheetProjection.Applies(detail.AvailabilityDescriptor).Should().BeTrue("a setpoint the account can change is a reason for the sheet");
        view.Surface.Setpoint.Should().BeNull();
        view.Surface.Numbers.Should().HaveCount(2).And.OnlyContain(n => n.IsControllable);
    }

    [Fact]
    public void A_view_only_account_or_a_read_only_driver_leaves_the_numbers_unsettable()
    {
        var viewOnly = ClimateFixtures.View(ClimateFixtures.AirConditioner(canControl: false, with: [ClimateKeys.HeatingSetpoint, ClimateKeys.TargetHumidity]));
        var readOnly = ClimateFixtures.View(ClimateFixtures.AirConditioner(readOnly: [ClimateKeys.CoolingSetpoint], with: [ClimateKeys.HeatingSetpoint, ClimateKeys.CoolingSetpoint]));

        viewOnly.Surface.Numbers.Should().NotBeEmpty().And.OnlyContain(n => !n.IsControllable);
        readOnly.Surface.Numbers.Single(n => n.Key == ClimateKeys.CoolingSetpoint).IsControllable.Should().BeFalse();
        readOnly.Surface.Numbers.Single(n => n.Key == ClimateKeys.HeatingSetpoint).IsControllable.Should().BeTrue();
    }

    [Fact]
    public void Readings_show_only_what_the_device_declares_and_reports()
    {
        ClimateFixtures.View(ClimateFixtures.AirConditioner()).Report.ReadingsText.Should().BeNull();

        ClimateFixtures.View(ClimateFixtures.AirConditioner(with: [ClimateKeys.CurrentHumidity])).Report.ReadingsText
            .Should().Contain("Humidity 48").And.NotContain("Battery");
        ClimateFixtures.View(ClimateFixtures.AirConditioner(with: [ClimateKeys.BatteryLevel])).Report.ReadingsText
            .Should().Contain("Battery 80").And.NotContain("Humidity");
        ClimateFixtures.View(ClimateFixtures.AirConditioner(with: [ClimateKeys.BatteryLevel, ClimateKeys.BatteryLow], batteryLow: true)).Report.ReadingsText
            .Should().Contain("low");
        ClimateFixtures.View(ClimateFixtures.AirConditioner(with: [ClimateKeys.BatteryLow], batteryLow: true)).Report.ReadingsText
            .Should().Be("Battery low");
    }

    [Fact]
    public void The_valve_opening_is_a_diagnostic_so_only_advanced_mode_shows_it()
    {
        var detail = ClimateFixtures.AirConditioner(with: [ClimateKeys.Position]);

        ClimateFixtures.View(detail, mode: ViewMode.Basic).Report.ReadingsText.Should().BeNull();
        ClimateFixtures.View(detail, mode: ViewMode.Advanced).Report.ReadingsText.Should().Contain("Valve 40");
    }

    [Fact]
    public void The_report_names_what_the_unit_is_doing_and_the_room_temperature()
    {
        var view = ClimateFixtures.View(ClimateFixtures.AirConditioner(mode: "cool", running: "cool", current: 25), tone: TileTone.Info);

        view.Report.Badge.Should().Be("Cooling");
        view.Report.CurrentText.Should().StartWith("Now 25");
        view.Report.Tint.Should().Be(ClimateTint.Cool);
        view.Report.Target.Should().Be(26);
    }

    [Theory]
    [InlineData(TileTone.Err, "heat", false, ClimateTint.Heat)]
    [InlineData(TileTone.Info, "cool", false, ClimateTint.Cool)]
    [InlineData(TileTone.None, "cool", false, ClimateTint.Neutral)]
    [InlineData(TileTone.None, "system_off", false, ClimateTint.Off)]
    [InlineData(TileTone.None, "off", false, ClimateTint.Off)]
    [InlineData(TileTone.Err, "heat", true, ClimateTint.Off)]
    public void The_dial_is_tinted_by_the_tile_tone_and_muted_when_off_or_unreachable(TileTone tone, string mode, bool offline, ClimateTint expected)
    {
        var view = ClimateFixtures.View(ClimateFixtures.AirConditioner(mode: mode, running: null), tone: tone, offline: offline);

        view.Report.Tint.Should().Be(expected);
    }

    [Fact]
    public void An_unreachable_unit_shows_no_badge()
    {
        var view = ClimateFixtures.View(ClimateFixtures.AirConditioner(mode: "cool", running: "cool"), offline: true);

        view.Report.Badge.Should().BeNull();
    }

    [Fact]
    public void A_push_of_new_values_keeps_the_layout_and_a_new_mode_list_changes_it()
    {
        var before = ClimateFixtures.View(ClimateFixtures.AirConditioner(target: 24));
        var pushed = ClimateFixtures.View(ClimateFixtures.AirConditioner(target: 27, mode: "heat"));
        var other = ClimateFixtures.View(ClimateFixtures.AirConditioner(modes: ["system_off", "cool"]));

        pushed.Surface.Signature.Should().Be(before.Surface.Signature);
        other.Surface.Signature.Should().NotBe(before.Surface.Signature);
    }

    [Fact]
    public void Only_a_climate_device_with_something_to_change_gets_the_sheet()
    {
        ClimateSheetProjection.Applies(ClimateFixtures.AirConditioner().AvailabilityDescriptor).Should().BeTrue();
        ClimateSheetProjection.Applies(ClimateFixtures.AirConditioner(readOnly: AllExtras.Append(ClimateKeys.Target).Append(ClimateKeys.Mode).ToArray()).AvailabilityDescriptor)
            .Should().BeFalse("nothing on it can be changed, so it reads as a reading sheet");
        ClimateSheetProjection.Applies(TestData.CreateDeviceDetail(Guid.NewGuid()).AvailabilityDescriptor).Should().BeFalse();
        ClimateSheetProjection.Applies(null).Should().BeFalse();
    }
}

public sealed class ClimateWordsTests
{
    [Theory]
    [InlineData("off", "system_off", true)]
    [InlineData("SYSTEM_OFF", "off", true)]
    [InlineData("heat", "HEAT", true)]
    [InlineData("heat", "cool", false)]
    [InlineData("off", "heat", false)]
    public void Modes_are_compared_by_meaning(string a, string b, bool same) => ClimateWords.SameMode(a, b).Should().Be(same);

    [Theory]
    [InlineData("system_off", "cool", "Off")]
    [InlineData("cool", "cool", "Cooling")]
    [InlineData("heat", "preheating", "Heating")]
    [InlineData("cool", "idle", "Idle")]
    [InlineData("auto", null, "Auto")]
    public void The_badge_says_what_the_unit_is_doing_else_its_mode(string mode, string? running, string expected) =>
        ClimateWords.Badge(mode, running).Should().Be(expected);

    [Fact]
    public void A_device_reporting_neither_has_no_badge() => ClimateWords.Badge(null, null).Should().BeNull();
}

internal static class ClimateFixtures
{
    public static readonly string[] DefaultModes = ["system_off", "heat", "cool", "auto", "dry", "fan_only"];

    public static TypedDeviceDetailResponse AirConditioner(
        string[]? without = null,
        string[]? modes = null,
        string[]? readOnly = null,
        string[]? critical = null,
        string mode = "cool",
        string? running = "cool",
        double target = 26,
        double current = 25.5,
        bool canControl = true,
        CapabilityAvailability? targetCapability = null,
        string[]? with = null,
        double battery = 80,
        bool batteryLow = false)
    {
        with ??= [];
        without ??= [];
        readOnly ??= [];
        critical ??= [];

        bool Writable(string key) => !readOnly.Contains(key);
        bool Critical(string key) => critical.Contains(key);

        var capabilities = new List<CapabilityAvailability>
        {
            targetCapability ?? new(ClimateKeys.Target, CapabilityKind.Number, Writable(ClimateKeys.Target), "Target", Unit: "celsius", Min: 16, Max: 30, Step: 0.5, IsCritical: Critical(ClimateKeys.Target)),
            new(ClimateKeys.Current, CapabilityKind.Number, false, "Temperature", Unit: "celsius"),
            new(ClimateKeys.Mode, CapabilityKind.Enum, Writable(ClimateKeys.Mode), "Mode", AllowedTokens: modes ?? DefaultModes, IsCritical: Critical(ClimateKeys.Mode)),
            new(ClimateKeys.Running, CapabilityKind.Enum, false, "Running", AllowedTokens: ["idle", "cool", "heat"]),
            new(ClimateKeys.Fan, CapabilityKind.Enum, Writable(ClimateKeys.Fan), "Fan", AllowedTokens: ["auto", "low", "medium", "high"], IsCritical: Critical(ClimateKeys.Fan)),
            new(ClimateKeys.Swing, CapabilityKind.Enum, Writable(ClimateKeys.Swing), "Swing", AllowedTokens: ["off", "auto", "top"], IsCritical: Critical(ClimateKeys.Swing)),
            new(ClimateKeys.SwingHorizontal, CapabilityKind.Enum, Writable(ClimateKeys.SwingHorizontal), "Horizontal swing", AllowedTokens: ["off", "on"], IsCritical: Critical(ClimateKeys.SwingHorizontal)),
            new(ClimateKeys.Preset, CapabilityKind.Enum, Writable(ClimateKeys.Preset), "Preset", AllowedTokens: ["eco", "boost"], IsCritical: Critical(ClimateKeys.Preset)),
        };
        capabilities.RemoveAll(capability => without.Contains(capability.Key));

        var optional = new CapabilityAvailability[]
        {
            new(ClimateKeys.HeatingSetpoint, CapabilityKind.Number, Writable(ClimateKeys.HeatingSetpoint), "Heat to", Unit: "celsius", Min: 16, Max: 30, Step: 0.5, IsCritical: Critical(ClimateKeys.HeatingSetpoint)),
            new(ClimateKeys.CoolingSetpoint, CapabilityKind.Number, Writable(ClimateKeys.CoolingSetpoint), "Cool to", Unit: "celsius", Min: 16, Max: 30, Step: 0.5, IsCritical: Critical(ClimateKeys.CoolingSetpoint)),
            new(ClimateKeys.TargetHumidity, CapabilityKind.Number, Writable(ClimateKeys.TargetHumidity), "Target humidity", Unit: "percent", Min: 30, Max: 80, Step: 5, IsCritical: Critical(ClimateKeys.TargetHumidity)),
            new(ClimateKeys.CurrentHumidity, CapabilityKind.Number, false, "Humidity", Unit: "percent"),
            new(ClimateKeys.BatteryLevel, CapabilityKind.Number, false, "Battery", Unit: "percent"),
            new(ClimateKeys.BatteryLow, CapabilityKind.Toggle, false, "Battery low"),
            new(ClimateKeys.Position, CapabilityKind.Number, false, "Valve", Unit: "percent"),
        };
        capabilities.AddRange(optional.Where(capability => with.Contains(capability.Key)));

        var state = new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase)
        {
            [ClimateKeys.Target] = new(CapabilityKind.Number, Number: target),
            [ClimateKeys.Current] = new(CapabilityKind.Number, Number: current),
            [ClimateKeys.Mode] = new(CapabilityKind.Enum, Text: mode),
            [ClimateKeys.Fan] = new(CapabilityKind.Enum, Text: "auto"),
            [ClimateKeys.Swing] = new(CapabilityKind.Enum, Text: "off"),
            [ClimateKeys.SwingHorizontal] = new(CapabilityKind.Enum, Text: "off"),
            [ClimateKeys.Preset] = new(CapabilityKind.Enum, Text: "eco"),
        };
        state[ClimateKeys.HeatingSetpoint] = new(CapabilityKind.Number, Number: 20);
        state[ClimateKeys.CoolingSetpoint] = new(CapabilityKind.Number, Number: 26);
        state[ClimateKeys.TargetHumidity] = new(CapabilityKind.Number, Number: 50);
        state[ClimateKeys.CurrentHumidity] = new(CapabilityKind.Number, Number: 48);
        state[ClimateKeys.BatteryLevel] = new(CapabilityKind.Number, Number: battery);
        state[ClimateKeys.BatteryLow] = new(CapabilityKind.Toggle, Toggle: batteryLow);
        state[ClimateKeys.Position] = new(CapabilityKind.Number, Number: 40);
        if (running is not null)
        {
            state[ClimateKeys.Running] = new(CapabilityKind.Enum, Text: running);
        }

        return TestData.CreateDeviceDetail(Guid.NewGuid(), canControl) with
        {
            FriendlyName = "Living room AC",
            AvailabilityDescriptor = new CapabilityAvailabilityDescriptor(DeviceType.Climate, capabilities),
            CanonicalState = state,
        };
    }

    public static ClimateSheetView View(TypedDeviceDetailResponse detail, TileTone tone = TileTone.None, bool offline = false, ViewMode mode = ViewMode.Basic)
    {
        var header = new DeviceSheetHeader(detail.FriendlyName, null, null, DeviceCategory.Climate, "IconClimate", tone, "Cooling", offline, !detail.EffectiveAccess.CanControl);
        var rows = DeviceControlRowBuilder.Build(detail, detail.EffectiveAccess.CanControl, _ => Task.CompletedTask, AreaNaming.From(detail.AvailabilityDescriptor, null));
        return ClimateSheetProjection.From(detail, rows.Controls, header, mode);
    }
}
