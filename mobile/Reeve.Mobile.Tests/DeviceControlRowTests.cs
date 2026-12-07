using System.Globalization;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.ViewModels;
using Reeve.Mobile.Core.ViewModels.Controls;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class DeviceControlRowTests
{
    private static (DeviceControlRowBuilder.Result Result, List<DeviceCommandValue> Sent) Build(
        TypedDeviceDetailResponse detail, bool canControl = true)
    {
        var sent = new List<DeviceCommandValue>();
        var result = DeviceControlRowBuilder.Build(detail, canControl, value =>
        {
            sent.Add(value);
            return Task.CompletedTask;
        });
        return (result, sent);
    }

    private static TypedDeviceDetailResponse DetailWith(DeviceType deviceType,
        IReadOnlyList<CapabilityAvailability> capabilities,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state,
        bool canControl = true)
    {
        var id = Guid.NewGuid();
        return new TypedDeviceDetailResponse(
            id, $"src-{id:N}", "Test device", deviceType.ToString(), "Online",
            null, "Room", null, null, "Cat",
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "Fresh",
            null, canControl, [],
            new EffectiveDeviceAccessResponse(id, true, canControl, "role", null),
            [], [],
            new CapabilityAvailabilityDescriptor(deviceType, capabilities),
            state);
    }

    [Fact]
    public void Build_light_yields_a_toggle_and_a_brightness_slider_row()
    {
        var (result, _) = Build(TestData.CreateDeviceDetail(Guid.NewGuid(), canControl: true));

        var toggle = result.Controls.OfType<ToggleControlRow>().Should().ContainSingle().Subject;
        toggle.Key.Should().Be("light.isOn");
        toggle.Label.Should().Be("Power");
        toggle.IsControllable.Should().BeTrue();
        toggle.IsOn.Should().BeFalse();

        var number = result.Controls.OfType<NumberControlRow>().Should().ContainSingle().Subject;
        number.Key.Should().Be("light.brightness");
        number.Label.Should().Be("Brightness");
        number.HasRange.Should().BeTrue();
        number.Minimum.Should().Be(0);
        number.Maximum.Should().Be(100);
        number.Value.Should().Be(40);
        number.ValueDisplay.Should().Be("40\u00a0%");
    }

    [Fact]
    public void Toggling_a_toggle_row_sends_a_canonical_toggle_command()
    {
        var (result, sent) = Build(TestData.CreateDeviceDetail(Guid.NewGuid(), canControl: true));
        var toggle = result.Controls.OfType<ToggleControlRow>().Single(r => r.Key == "light.isOn");

        toggle.IsOn = true;

        var value = sent.Should().ContainSingle().Subject;
        value.Key.Should().Be("light.isOn");
        value.Kind.Should().Be(CapabilityKind.Toggle);
        value.BoolValue.Should().BeTrue();
    }

    [Fact]
    public void Committing_a_number_row_sends_the_current_value_as_a_canonical_number()
    {
        var (result, sent) = Build(TestData.CreateDeviceDetail(Guid.NewGuid(), canControl: true));
        var number = result.Controls.OfType<NumberControlRow>().Single(r => r.Key == "light.brightness");

        number.Value = 75;
        number.CommitCommand.Execute(null);

        var value = sent.Should().ContainSingle().Subject;
        value.Key.Should().Be("light.brightness");
        value.Kind.Should().Be(CapabilityKind.Number);
        value.NumberValue.Should().Be(75);
    }

    [Fact]
    public void A_view_only_account_gets_a_disabled_control_that_never_sends()
    {
        var detail = DetailWith(DeviceType.Light,
            [new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, Controllable: true, "Power")],
            new Dictionary<string, CanonicalCapabilityStateValue?>
            {
                ["light.isOn"] = new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: false),
            });
        var (result, sent) = Build(detail, canControl: false);
        var toggle = result.Controls.OfType<ToggleControlRow>().Single(r => r.Key == "light.isOn");

        toggle.IsControllable.Should().BeFalse();
        toggle.IsOn = true;

        sent.Should().BeEmpty();
    }

    [Fact]
    public void Multi_gang_switch_yields_one_labeled_toggle_per_channel()
    {
        var detail = TestData.CreateSwitchDeviceDetail(
            Guid.NewGuid(), gangCount: 2, labels: ["Left", "Right"], onGangs: new HashSet<int> { 0 });
        var (result, _) = Build(detail);

        var channel = result.Controls.OfType<ChannelControlRow>().Should().ContainSingle().Subject;
        channel.Gangs.Select(g => g.Label).Should().Equal("Left", "Right");
        channel.Gangs.Select(g => g.Key).Should().Equal("switch.channels[0].isOn", "switch.channels[1].isOn");
        channel.Gangs.Select(g => g.IsOn).Should().Equal(true, false);
    }

    [Fact]
    public void Multi_gang_switch_without_descriptor_channels_has_no_channel_toggles()
    {
        var detail = TestData.CreateSwitchDeviceDetail(Guid.NewGuid(), gangCount: 2);
        var (result, _) = Build(detail);

        result.Controls.OfType<ChannelControlRow>().Should().ContainSingle()
            .Which.Gangs.Should().BeEmpty();
    }

    [Fact]
    public void Gangs_with_duplicate_driver_labels_are_numbered_channel_1_to_n()
    {
        var detail = TestData.CreateSwitchDeviceDetail(
            Guid.NewGuid(), gangCount: 2, labels: ["State", "State"], onGangs: new HashSet<int> { 0 });
        var (result, _) = Build(detail);

        var channel = result.Controls.OfType<ChannelControlRow>().Single();
        channel.Gangs.Select(g => g.Label).Should().Equal("Channel 1", "Channel 2");
    }

    [Fact]
    public void Toggling_a_gang_sends_a_canonical_toggle_for_that_gang_key()
    {
        var detail = TestData.CreateSwitchDeviceDetail(
            Guid.NewGuid(), gangCount: 2, labels: ["Left", "Right"], onGangs: new HashSet<int> { 0 });
        var (result, sent) = Build(detail);
        var channel = result.Controls.OfType<ChannelControlRow>().Single();

        channel.Gangs[1].IsOn = true;

        var value = sent.Should().ContainSingle().Subject;
        value.Key.Should().Be("switch.channels[1].isOn");
        value.Kind.Should().Be(CapabilityKind.Toggle);
        value.BoolValue.Should().BeTrue();
    }

    [Fact]
    public void Enum_row_sends_the_selected_token_and_prefills_the_current_value()
    {
        var detail = DetailWith(DeviceType.Climate,
            [new CapabilityAvailability("climate.mode", CapabilityKind.Enum, true, "Mode",
                AllowedTokens: ["system_off", "heat", "cool"])],
            new Dictionary<string, CanonicalCapabilityStateValue?>
            {
                ["climate.mode"] = new CanonicalCapabilityStateValue(CapabilityKind.Enum, Text: "heat"),
            });
        var (result, sent) = Build(detail);

        var row = result.Controls.OfType<EnumControlRow>().Should().ContainSingle().Subject;
        row.Options.Select(o => o.Token).Should().Equal("system_off", "heat", "cool");
        row.Options.Select(o => o.Display).Should().Equal("System off", "Heat", "Cool");
        row.SelectedOption!.Token.Should().Be("heat");

        row.SelectedOption = row.Options.Single(o => o.Token == "cool");

        var value = sent.Should().ContainSingle().Subject;
        value.Key.Should().Be("climate.mode");
        value.Kind.Should().Be(CapabilityKind.Enum);
        value.TokenValue.Should().Be("cool");
    }

    [Fact]
    public void Color_row_prefills_from_state_and_sends_a_canonical_color_command()
    {
        var detail = DetailWith(DeviceType.Light,
            [new CapabilityAvailability("light.color", CapabilityKind.Color, Controllable: true, "Color")],
            new Dictionary<string, CanonicalCapabilityStateValue?>
            {
                ["light.color"] = new CanonicalCapabilityStateValue(CapabilityKind.Color, Color: new ColorValue(255, 0, 0)),
            });
        var (result, sent) = Build(detail);

        var row = result.Controls.OfType<ColorControlRow>().Should().ContainSingle().Subject;
        row.Hue.Should().Be(0);
        row.Saturation.Should().Be(100);
        row.Hex.Should().Be("#FF0000");

        row.Pick(340, 30);
        row.Hex.Should().Be("#FFB3CC");
        row.ApplyCommand.Execute(null);

        var value = sent.Should().ContainSingle().Subject;
        value.Key.Should().Be("light.color");
        value.Kind.Should().Be(CapabilityKind.Color);
        value.ColorValue!.Red.Should().Be(255);
        value.ColorValue.Green.Should().Be(179);
        value.ColorValue.Blue.Should().Be(204);
    }

    [Fact]
    public void Non_controllable_capability_becomes_a_labeled_read_only_reading()
    {
        var detail = DetailWith(DeviceType.Sensor,
            [new CapabilityAvailability("sensor.temperature", CapabilityKind.Number, Controllable: false, "Temperature", Unit: "celsius")],
            new Dictionary<string, CanonicalCapabilityStateValue?>
            {
                ["sensor.temperature"] = new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: 21.5),
            });
        var (result, _) = Build(detail);

        result.Controls.Should().BeEmpty();
        var reading = result.Readings.OfType<ReadingControlRow>().Should().ContainSingle().Subject;
        reading.Label.Should().Be("Temperature");
        reading.ValueDisplay.Should().Be("21.5\u00a0°C");
    }

    [Fact]
    public void ApplyState_updates_a_toggle_row_in_place_without_re_sending()
    {
        var (result, sent) = Build(TestData.CreateDeviceDetail(Guid.NewGuid(), canControl: true));
        var toggle = result.Controls.OfType<ToggleControlRow>().Single(r => r.Key == "light.isOn");
        toggle.IsOn.Should().BeFalse();

        var newState = new Dictionary<string, CanonicalCapabilityStateValue?>
        {
            ["light.isOn"] = new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: true),
        };
        DeviceControlRowBuilder.ApplyState(result.Controls, newState, AreaNaming.Unlabelled);

        toggle.IsOn.Should().BeTrue("a live state push must update the row");
        sent.Should().BeEmpty("applying server state must never issue a command");
    }

    [Fact]
    public async Task LoadAsync_populates_typed_control_rows_and_hides_the_raw_state_panel()
    {
        var deviceId = Guid.NewGuid();
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: true)),
            HistoryHandler = (id, _, _) => Task.FromResult(TestData.CreateHistory(id)),
        };
        var sut = new DeviceDetailViewModel(apiClient, new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(apiClient));

        await sut.LoadAsync(deviceId);

        sut.HasTypedControls.Should().BeTrue();
        sut.HasControlRows.Should().BeTrue();
        sut.ShowRawState.Should().BeFalse();
        sut.ControlRows.OfType<ToggleControlRow>().Should().Contain(r => r.Key == "light.isOn");
        sut.ControlRows.OfType<NumberControlRow>().Should().Contain(r => r.Key == "light.brightness");
    }

    private static IReadOnlyList<CapabilityAvailability> ColourLightCapabilities() =>
    [
        new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, Controllable: true, "Power"),
        new CapabilityAvailability("light.brightness", CapabilityKind.Number, Controllable: true, "Brightness", Unit: "percent", Min: 0, Max: 100),
        new CapabilityAvailability("light.color", CapabilityKind.Color, Controllable: true, "Colour"),
    ];

    private static Dictionary<string, CanonicalCapabilityStateValue?> ColourLightState(double brightness) => new(StringComparer.OrdinalIgnoreCase)
    {
        ["light.isOn"] = new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: false),
        ["light.brightness"] = new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: brightness),
        ["light.color"] = null,
    };

    [Fact]
    public void IsSameSurface_holds_across_a_rebuild_from_an_equal_descriptor()
    {
        var (first, _) = Build(DetailWith(DeviceType.Light, ColourLightCapabilities(), ColourLightState(40)));
        var (second, _) = Build(DetailWith(DeviceType.Light, ColourLightCapabilities(), ColourLightState(55)));

        DeviceControlRowBuilder.IsSameSurface(first.Controls, second.Controls)
            .Should().BeTrue("a fresh value on an unchanged descriptor is not a new control surface");
        DeviceControlRowBuilder.IsSameSurface(first.Readings, second.Readings).Should().BeTrue();
    }

    [Fact]
    public void IsSameSurface_breaks_when_a_capability_appears_or_disappears()
    {
        var (full, _) = Build(DetailWith(DeviceType.Light, ColourLightCapabilities(), ColourLightState(40)));
        var (fewer, _) = Build(DetailWith(DeviceType.Light,
            ColourLightCapabilities().Where(capability => capability.Kind != CapabilityKind.Color).ToArray(),
            ColourLightState(40)));

        DeviceControlRowBuilder.IsSameSurface(full.Controls, fewer.Controls).Should().BeFalse();
        DeviceControlRowBuilder.IsSameSurface(fewer.Controls, full.Controls).Should().BeFalse();
    }

    [Fact]
    public void IsSameSurface_breaks_when_a_number_row_domain_is_re_declared()
    {
        var (percent, _) = Build(DetailWith(DeviceType.Light, ColourLightCapabilities(), ColourLightState(40)));
        var widened = ColourLightCapabilities()
            .Select(capability => capability.Key == "light.brightness" ? capability with { Max = 254 } : capability)
            .ToArray();
        var (raw, _) = Build(DetailWith(DeviceType.Light, widened, ColourLightState(40)));

        DeviceControlRowBuilder.IsSameSurface(percent.Controls, raw.Controls)
            .Should().BeFalse("a slider whose domain changed means something different and must be rebuilt");
    }

    [Fact]
    public void IsSameSurface_breaks_when_controllability_is_withdrawn()
    {
        var (controllable, _) = Build(DetailWith(DeviceType.Light, ColourLightCapabilities(), ColourLightState(40)));
        var (viewOnly, _) = Build(DetailWith(DeviceType.Light, ColourLightCapabilities(), ColourLightState(40)), canControl: false);

        DeviceControlRowBuilder.IsSameSurface(controllable.Controls, viewOnly.Controls).Should().BeFalse();
    }

    [Fact]
    public void IsSameSurface_breaks_when_a_gang_set_changes()
    {
        var (twoGangs, _) = Build(TestData.CreateSwitchDeviceDetail(Guid.NewGuid(), gangCount: 2, labels: ["Left", "Right"]));
        var (oneGang, _) = Build(TestData.CreateSwitchDeviceDetail(Guid.NewGuid(), gangCount: 1, labels: ["Left"]));

        DeviceControlRowBuilder.IsSameSurface(twoGangs.Controls, oneGang.Controls)
            .Should().BeFalse("removing a declared gang changes the available controls");
    }

    [Fact]
    public void IsSameSurface_breaks_when_a_gang_is_relabelled()
    {
        var (positional, _) = Build(TestData.CreateSwitchDeviceDetail(Guid.NewGuid(), gangCount: 2, labels: ["Channel 1", "Channel 2"]));
        var (named, _) = Build(TestData.CreateSwitchDeviceDetail(Guid.NewGuid(), gangCount: 2, labels: ["Left", "Right"]));

        DeviceControlRowBuilder.IsSameSurface(positional.Controls, named.Controls)
            .Should().BeFalse("the rendered labels changed while the gang keys stayed the same");
    }

    [Fact]
    public void IsSameSurface_breaks_when_an_enum_option_set_changes()
    {
        var threeModes = new CapabilityAvailability("climate.mode", CapabilityKind.Enum, Controllable: true, "Mode",
            AllowedTokens: ["off", "heat", "cool"]);
        var (wide, _) = Build(DetailWith(DeviceType.Climate, [threeModes], null));
        var (narrow, _) = Build(DetailWith(DeviceType.Climate, [threeModes with { AllowedTokens = ["off", "heat"] }], null));

        DeviceControlRowBuilder.IsSameSurface(wide.Controls, narrow.Controls).Should().BeFalse();
    }

    [Fact]
    public void IsSameSurface_breaks_when_the_hue_saturation_advertisement_changes()
    {
        var colourMode = new CapabilityAvailability("light.colorMode", CapabilityKind.OpenEnum, Controllable: false,
            "Color mode", AllowedTokens: ["hs", "color_temp"]);
        var (withHs, _) = Build(DetailWith(DeviceType.Light,
            [.. ColourLightCapabilities(), colourMode], ColourLightState(40)));
        var (withoutHs, _) = Build(DetailWith(DeviceType.Light,
            [.. ColourLightCapabilities(), colourMode with { AllowedTokens = ["color_temp"] }], ColourLightState(40)));

        DeviceControlRowBuilder.IsSameSurface(withHs.Controls, withoutHs.Controls).Should().BeFalse();
    }

    [Fact]
    public void An_unchanged_surface_absorbs_fresh_state_without_discarding_an_in_flight_colour_edit()
    {
        var (live, _) = Build(DetailWith(DeviceType.Light, ColourLightCapabilities(), ColourLightState(40)));
        var colour = live.Controls.OfType<ColorControlRow>().Should().ContainSingle().Subject;

        colour.Pick(120, 100);
        colour.Hex.Should().Be("#00FF00");

        var (rebuilt, _) = Build(DetailWith(DeviceType.Light, ColourLightCapabilities(), ColourLightState(55)));
        DeviceControlRowBuilder.IsSameSurface(live.Controls, rebuilt.Controls).Should().BeTrue();
        DeviceControlRowBuilder.ApplyState(live.Controls, ColourLightState(55), AreaNaming.Unlabelled);

        colour.Hue.Should().Be(120, "a live value frame must not reseed a colour the device does not report");
        colour.Saturation.Should().Be(100);
        colour.Hex.Should().Be("#00FF00");
        live.Controls.OfType<NumberControlRow>().Single(row => row.Key == "light.brightness")
            .Value.Should().Be(55, "the rest of the surface still tracks the device");
    }
    [Fact]
    public async Task AnOpenEnumWithNoOptionsDispatchesTheKindTheCatalogDECLARES()
    {
        var detail = DetailWith(DeviceType.Camera,
            [new CapabilityAvailability("camera.ptzPreset", CapabilityKind.OpenEnum, Controllable: true, "Preset")],
            null);
        var (result, sent) = Build(detail);

        var row = result.Controls.OfType<TextControlRow>().Should().ContainSingle().Subject;
        row.Value = "Front door";
        await row.CommitCommand.ExecuteAsync(null);

        sent.Should().ContainSingle().Which.Kind.Should().Be(CapabilityKind.OpenEnum);
    }

    [Fact]
    public async Task AGenuineTextCapabilityStillDispatchesText()
    {
        var detail = DetailWith(DeviceType.Camera,
            [new CapabilityAvailability("camera.name", CapabilityKind.Text, Controllable: true, "Name")],
            null);
        var (result, sent) = Build(detail);

        var row = result.Controls.OfType<TextControlRow>().Should().ContainSingle().Subject;
        row.Value = "Hallway";
        await row.CommitCommand.ExecuteAsync(null);

        sent.Should().ContainSingle().Which.Kind.Should().Be(CapabilityKind.Text);
    }

    [Fact]
    public void DraggingAnUnreportedNumberDoesNotTurnTheDashIntoAValueTheDeviceNeverSent()
    {
        var zoom = new NumberControlRow("camera.zoom", "Zoom", true, 0, 100, 1, "percent", 0, null, reported: false);

        zoom.Value = 37;

        zoom.ValueDisplay.Should().Be(CanonicalValueFormatter.Missing);
    }

    [Fact]
    public async Task AnUnreportedAxisDoesNotPreloadANumberOneReturnAwayFromAimingTheCamera()
    {
        var sent = new List<DeviceCommandValue>();
        var tilt = new NumberControlRow("camera.tilt", "Tilt", true, null, null, null, "degree", 0, value =>
        {
            sent.Add(value);
            return Task.CompletedTask;
        }, reported: false);

        tilt.HasRange.Should().BeFalse("an axis with no declared domain falls back to the free entry");
        tilt.Draft.Should().BeEmpty();

        await tilt.CommitDraftCommand.ExecuteAsync(null);

        sent.Should().BeEmpty();
        tilt.DraftRejected.Should().BeTrue();
    }

    [Theory]
    [InlineData("pl-PL", "1,5")]
    [InlineData("en-US", "1.5")]
    public async Task ATypedNumberIsReadInTheOperatorsOwnCulture(string culture, string typed)
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo(culture);
        try
        {
            var sent = new List<DeviceCommandValue>();
            var row = new NumberControlRow("camera.tilt", "Tilt", true, null, null, null, "degree", 0, value =>
            {
                sent.Add(value);
                return Task.CompletedTask;
            });

            row.Draft = typed;
            await row.CommitDraftCommand.ExecuteAsync(null);

            sent.Should().ContainSingle().Which.NumberValue.Should().Be(1.5);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void ANumberStopsReadingAsUnreportedWhenTheFirstReportRepeatsWhatItWasSeededWith()
    {
        var zoom = new NumberControlRow("camera.zoom", "Zoom", true, 0, 100, 1, "percent", 0, null, reported: false);
        zoom.ValueDisplay.Should().Be(CanonicalValueFormatter.Missing);

        zoom.SetStateSilently(0);

        zoom.ValueDisplay.Should().Be(CanonicalValueFormatter.Number(0, "percent"));
    }

    [Theory]
    [InlineData("en-US", "1,234")]
    [InlineData("pl-PL", "1 234")]
    public async Task AGroupedNumberIsRefusedRatherThanReadAsAThousandfold(string culture, string typed)
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo(culture);
        try
        {
            var sent = new List<DeviceCommandValue>();
            var row = new NumberControlRow("camera.tilt", "Tilt", true, null, null, null, "degree", 0, value =>
            {
                sent.Add(value);
                return Task.CompletedTask;
            });

            row.Draft = typed;
            await row.CommitDraftCommand.ExecuteAsync(null);

            sent.Should().BeEmpty();
            row.DraftRejected.Should().BeTrue();
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void ANumberThatStopsBeingReportedStopsClaimingItsLastFigure()
    {
        var detail = DetailWith(DeviceType.Camera,
            [new CapabilityAvailability("camera.zoom", CapabilityKind.Number, Controllable: true, "Zoom", Unit: "percent", Min: 0, Max: 100)],
            new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase)
            {
                ["camera.zoom"] = new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: 42),
            });
        var (result, _) = Build(detail);
        var zoom = result.Controls.OfType<NumberControlRow>().Single();
        zoom.ValueDisplay.Should().Be(CanonicalValueFormatter.Number(42, "percent"));

        DeviceControlRowBuilder.ApplyState(result.Controls, new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase), AreaNaming.Unlabelled);

        zoom.HasReport.Should().BeFalse();
        zoom.ValueDisplay.Should().Be(CanonicalValueFormatter.Missing);
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("1e400")]
    public async Task ANumberThatIsNotFiniteIsRefusedRatherThanSentAndThrownOnLater(string typed)
    {
        var sent = new List<DeviceCommandValue>();
        var row = new NumberControlRow("camera.tilt", "Tilt", true, null, null, null, "degree", 0, value =>
        {
            sent.Add(value);
            return Task.CompletedTask;
        });

        row.Draft = typed;
        await row.CommitDraftCommand.ExecuteAsync(null);

        sent.Should().BeEmpty();
        row.DraftRejected.Should().BeTrue();
    }

    [Fact]
    public async Task ALivePushDoesNotOverwriteAHalfTypedValue()
    {
        var row = new NumberControlRow("camera.tilt", "Tilt", true, null, null, null, "degree", 12, null);
        row.Draft = "-4";

        row.SetStateSilently(7);

        row.Draft.Should().Be("-4");
    }

}

public sealed class ColorRowKeepsPendingEditTests
{
    private static ColorControlRow Row(ColorValue? current, Func<DeviceCommandValue, Task>? send = null) =>
        new("light.color", "Color", isControllable: true, current, send);

    [Fact]
    public void A_state_push_is_applied_when_the_user_has_not_touched_anything()
    {
        var row = Row(new ColorValue(255, 0, 0));

        row.SetStateSilently(new ColorValue(0, 255, 0));

        row.Hue.Should().Be(120);
        row.Saturation.Should().Be(100);
    }

    [Fact]
    public void A_state_push_does_NOT_overwrite_an_uncommitted_edit()
    {
        var row = Row(new ColorValue(255, 0, 0));

        row.Pick(340, 30);
        row.SetStateSilently(new ColorValue(255, 0, 0));

        row.Hue.Should().Be(340, "the user is still choosing; the lamp has nothing newer to say");
        row.Saturation.Should().Be(30);
    }

    [Fact]
    public void The_swatch_keeps_showing_the_users_colour_through_a_push()
    {
        var row = Row(new ColorValue(255, 0, 0));

        row.Pick(340, 30);
        var chosen = row.Hex;
        row.SetStateSilently(new ColorValue(255, 100, 100));

        row.Hex.Should().Be(chosen);
    }

    [Fact]
    public async Task Applying_the_colour_hands_control_back_to_the_device()
    {
        var sent = new List<DeviceCommandValue>();
        var row = Row(new ColorValue(255, 0, 0), v => { sent.Add(v); return Task.CompletedTask; });

        row.Pick(340, 30);
        await row.ApplyCommand.ExecuteAsync(null);
        sent.Should().ContainSingle();

        row.SetStateSilently(new ColorValue(0, 0, 255));
        row.Hue.Should().Be(240);
        row.Saturation.Should().Be(100);
    }

    [Fact]
    public void A_null_push_is_still_ignored_whether_or_not_an_edit_is_pending()
    {
        var untouched = Row(new ColorValue(255, 0, 0));
        untouched.SetStateSilently(null);
        untouched.Hue.Should().Be(0);
        untouched.Saturation.Should().Be(100);

        var edited = Row(new ColorValue(255, 0, 0));
        edited.Pick(340, 30);
        edited.SetStateSilently(null);
        edited.Hue.Should().Be(340);
    }

    [Fact]
    public void Reseeding_does_not_itself_count_as_a_user_edit()
    {
        var row = Row(new ColorValue(255, 0, 0));

        row.SetStateSilently(new ColorValue(0, 255, 0));
        row.SetStateSilently(new ColorValue(0, 0, 255));

        row.Hue.Should().Be(240);
        row.Saturation.Should().Be(100);
    }

    [Fact]
    public void A_read_only_row_still_tracks_the_device()
    {
        var row = new ColorControlRow("light.color", "Color", isControllable: false, new ColorValue(255, 0, 0), null);

        row.SetStateSilently(new ColorValue(0, 255, 0));

        row.Hue.Should().Be(120);
    }
}

public sealed class ColorRowIntentModelTests
{
    private static (ColorControlRow Row, List<DeviceCommandValue> Sent) Row(bool supportsHueSaturation)
    {
        var sent = new List<DeviceCommandValue>();
        var row = new ColorControlRow("light.color", "Color", isControllable: true, new ColorValue(255, 0, 0),
            value => { sent.Add(value); return Task.CompletedTask; },
            supportsHueSaturation);
        return (row, sent);
    }

    [Fact]
    public async Task A_device_that_advertises_hs_receives_a_HueSaturation_intent()
    {
        var (row, sent) = Row(supportsHueSaturation: true);

        row.Pick(340, 30);
        await row.ApplyCommand.ExecuteAsync(null);

        var colour = sent.Should().ContainSingle().Subject.ColorValue!;
        colour.Model.Should().Be(ColorModel.HueSaturation);
        colour.Hue.Should().Be(340);
        colour.Saturation.Should().Be(30);

        colour.Red.Should().Be(255);
        colour.Green.Should().Be(179);
        colour.Blue.Should().Be(204);
    }

    [Fact]
    public async Task A_device_that_does_not_advertise_hs_receives_plain_sRGB()
    {
        var (row, sent) = Row(supportsHueSaturation: false);

        row.Pick(340, 30);
        await row.ApplyCommand.ExecuteAsync(null);

        var colour = sent.Should().ContainSingle().Subject.ColorValue!;
        colour.Model.Should().Be(ColorModel.Rgb);
        colour.Hue.Should().BeNull("an hs intent the device never advertised would be a claim about it we cannot make");
        colour.Saturation.Should().BeNull();
        colour.Red.Should().Be(255);
        colour.Green.Should().Be(179);
        colour.Blue.Should().Be(204);
    }

    [Fact]
    public void The_hs_advertisement_is_read_from_the_colorMode_allowed_tokens()
    {
        var row = BuildColourRow(new CapabilityAvailability(
            "light.colorMode", CapabilityKind.OpenEnum, Controllable: false, "Color mode",
            AllowedTokens: ["hs", "xy", "color_temp"]));

        row.SupportsHueSaturation.Should().BeTrue();
    }

    [Fact]
    public void A_device_advertising_no_hs_mode_keeps_the_sRGB_intent()
    {
        var row = BuildColourRow(new CapabilityAvailability(
            "light.colorMode", CapabilityKind.OpenEnum, Controllable: false, "Color mode",
            AllowedTokens: ["xy", "color_temp"]));

        row.SupportsHueSaturation.Should().BeFalse();
    }

    [Fact]
    public void A_device_with_no_colorMode_capability_at_all_keeps_the_sRGB_intent()
    {
        BuildColourRow().SupportsHueSaturation.Should().BeFalse();
    }

    private static ColorControlRow BuildColourRow(params CapabilityAvailability[] extraCapabilities)
    {
        var id = Guid.NewGuid();
        var capabilities = new List<CapabilityAvailability>
        {
            new("light.color", CapabilityKind.Color, Controllable: true, "Colour"),
        };
        capabilities.AddRange(extraCapabilities);

        var detail = new TypedDeviceDetailResponse(
            id, $"src-{id:N}", "Test device", DeviceType.Light.ToString(), "Online",
            null, "Room", null, null, "Cat",
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "Fresh",
            null, true, [],
            new EffectiveDeviceAccessResponse(id, true, true, "role", null),
            [], [],
            new CapabilityAvailabilityDescriptor(DeviceType.Light, capabilities),
            null);

        var result = DeviceControlRowBuilder.Build(detail, canControl: true, _ => Task.CompletedTask);
        return result.Controls.OfType<ColorControlRow>().Single();
    }
}

public sealed class ControlRowConstructionTests
{
    [Fact]
    public async Task Constructing_a_controllable_toggle_row_sends_nothing()
    {
        var sent = new List<DeviceCommandValue>();

        var row = new ToggleControlRow("light.isOn", "Power", isControllable: true, isOn: true,
            value => { sent.Add(value); return Task.CompletedTask; });
        await Task.Yield();

        row.IsOn.Should().BeTrue();
        row.HasReport.Should().BeTrue();
        sent.Should().BeEmpty();
    }

    [Fact]
    public async Task Constructing_a_controllable_enum_row_sends_nothing()
    {
        var sent = new List<DeviceCommandValue>();

        var row = new EnumControlRow("mode", "Mode", isControllable: true, ["eco", "boost"], "boost", isOpenEnum: false,
            value => { sent.Add(value); return Task.CompletedTask; });
        await Task.Yield();

        row.SelectedOption!.Token.Should().Be("boost");
        sent.Should().BeEmpty();
    }

    [Fact]
    public void A_controllable_colour_row_is_not_mid_edit_after_construction()
    {
        var row = new ColorControlRow("light.color", "Color", isControllable: true, new ColorValue(255, 0, 0), null);

        row.SetStateSilently(new ColorValue(0, 255, 0));

        row.Hue.Should().Be(120);
    }
}
