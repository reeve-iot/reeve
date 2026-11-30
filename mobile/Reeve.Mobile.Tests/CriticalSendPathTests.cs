using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.ViewModels;
using Reeve.Mobile.Core.ViewModels.Climate;
using Reeve.Mobile.Core.ViewModels.Controls;

namespace Reeve.Mobile.Tests;

public sealed partial class CriticalSendPathTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private sealed class Rig
    {
        public required DeviceDetailViewModel Sut { get; init; }

        public required MutableTimeProvider Clock { get; init; }

        public required List<DeviceCommand> Commands { get; init; }

        public required FakeDeviceUpdatesClient Updates { get; init; }

        public required Guid DeviceId { get; init; }

        public IEnumerable<DeviceCommandValue> Sent => Commands.SelectMany(command => command.Values);
    }

    private static async Task<Rig> OpenAsync(TypedDeviceDetailResponse detail)
    {
        var commands = new List<DeviceCommand>();
        var clock = new MutableTimeProvider(Start);
        var api = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(detail with { Id = id }),
            SendCanonicalCommandHandler = (id, command, _) =>
            {
                commands.Add(command);
                return Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), id, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            },
        };
        var updates = new FakeDeviceUpdatesClient();
        var sut = new DeviceDetailViewModel(api, new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(api), timeProvider: clock);
        var deviceId = Guid.NewGuid();
        await sut.LoadAsync(deviceId);
        return new Rig { Sut = sut, Clock = clock, Commands = commands, Updates = updates, DeviceId = deviceId };
    }

    private static TypedDeviceDetailResponse Detail(
        DeviceType type,
        IReadOnlyList<CapabilityAvailability> capabilities,
        Dictionary<string, CanonicalCapabilityStateValue?> state,
        bool canControl = true)
        => TestData.CreateDeviceDetail(Guid.NewGuid(), canControl) with
        {
            DeviceType = type.ToString(),
            AvailabilityDescriptor = new CapabilityAvailabilityDescriptor(type, capabilities),
            CanonicalState = state,
        };

    private static Dictionary<string, CanonicalCapabilityStateValue?> State(params (string Key, CanonicalCapabilityStateValue Value)[] entries)
        => entries.ToDictionary(entry => entry.Key, entry => (CanonicalCapabilityStateValue?)entry.Value, StringComparer.OrdinalIgnoreCase);

    private static CanonicalCapabilityStateValue Num(double value) => new(CapabilityKind.Number, Number: value);

    private static readonly ColorValue Red = new(255, 0, 0, ColorModel.HueSaturation, 0, 100);
    private static readonly ColorValue Blue = new(0, 0, 255, ColorModel.HueSaturation, 240, 100);

    public static IEnumerable<object[]> ValuePairs()
    {
        yield return [DeviceCommandValue.Toggle("x.power", true), DeviceCommandValue.Toggle("x.power", false)];
        yield return [DeviceCommandValue.Enum("x.mode", "a"), DeviceCommandValue.Enum("x.mode", "b")];
        yield return [DeviceCommandValue.OpenEnum("x.free", "one"), DeviceCommandValue.OpenEnum("x.free", "two")];
        yield return [DeviceCommandValue.Number("x.level", 40), DeviceCommandValue.Number("x.level", 41)];
        yield return [DeviceCommandValue.Text("x.name", "Hello"), DeviceCommandValue.Text("x.name", "hello")];
        yield return [DeviceCommandValue.Color("x.color", Red), DeviceCommandValue.Color("x.color", Blue)];
    }

    private static TypedDeviceDetailResponse AllKinds(bool critical, bool canControl = true)
        => Detail(
            DeviceType.Light,
            [
                new("x.power", CapabilityKind.Toggle, true, "Power", IsCritical: critical),
                new("x.mode", CapabilityKind.Enum, true, "Mode", AllowedTokens: ["a", "b"], IsCritical: critical),
                new("x.free", CapabilityKind.OpenEnum, true, "Free", IsCritical: critical),
                new("x.level", CapabilityKind.Number, true, "Level", Unit: "percent", Min: 0, Max: 100, IsCritical: critical),
                new("x.name", CapabilityKind.Text, true, "Name", IsCritical: critical),
                new("x.color", CapabilityKind.Color, true, "Colour", IsCritical: critical),
            ],
            State(("x.level", Num(40))),
            canControl);

    [Theory]
    [MemberData(nameof(ValuePairs))]
    public async Task A_critical_value_arms_and_sends_nothing(DeviceCommandValue first, DeviceCommandValue second)
    {
        var rig = await OpenAsync(AllKinds(critical: true));

        await rig.Sut.PressCapabilityAsync(first.Key, first);

        rig.Commands.Should().BeEmpty();
        rig.Sut.ShowConfirm.Should().BeTrue();
        rig.Sut.PendingConfirmKey.Should().Be(first.Key);
        second.Key.Should().Be(first.Key);
    }

    [Theory]
    [MemberData(nameof(ValuePairs))]
    public async Task Pressing_the_same_value_again_sends_exactly_that_value(DeviceCommandValue first, DeviceCommandValue second)
    {
        var rig = await OpenAsync(AllKinds(critical: true));
        await rig.Sut.PressCapabilityAsync(first.Key, first);
        rig.Clock.Advance(Second);

        await rig.Sut.PressCapabilityAsync(first.Key, first);

        rig.Sent.Should().ContainSingle().Which.Should().Be(first);
        rig.Sut.ShowConfirm.Should().BeFalse();
        second.Should().NotBe(first);
    }

    [Theory]
    [MemberData(nameof(ValuePairs))]
    public async Task A_different_value_re_arms_and_the_confirm_sends_the_latest(DeviceCommandValue first, DeviceCommandValue second)
    {
        var rig = await OpenAsync(AllKinds(critical: true));
        await rig.Sut.PressCapabilityAsync(first.Key, first);
        rig.Clock.Advance(Second);

        await rig.Sut.PressCapabilityAsync(second.Key, second);

        rig.Commands.Should().BeEmpty("the second value is a new action, not the confirmation of the first");
        rig.Sut.ShowConfirm.Should().BeTrue();

        await rig.Sut.ConfirmPendingAsync();

        rig.Sent.Should().ContainSingle().Which.Should().Be(second);
    }

    [Theory]
    [MemberData(nameof(ValuePairs))]
    public async Task An_armed_value_lapses_after_the_window_and_the_next_press_arms_again(DeviceCommandValue first, DeviceCommandValue second)
    {
        var rig = await OpenAsync(AllKinds(critical: true));
        await rig.Sut.PressCapabilityAsync(first.Key, first);

        rig.Clock.Advance(CriticalConfirmationState.DefaultConfirmWindow + Second);
        rig.Sut.ShowConfirm.Should().BeFalse();
        await rig.Sut.ConfirmPendingAsync();
        await rig.Sut.PressCapabilityAsync(first.Key, first);

        rig.Commands.Should().BeEmpty();
        rig.Sut.ShowConfirm.Should().BeTrue();
        second.Should().NotBe(first);
    }

    [Theory]
    [MemberData(nameof(ValuePairs))]
    public async Task A_value_that_is_not_critical_is_sent_at_once(DeviceCommandValue first, DeviceCommandValue second)
    {
        var rig = await OpenAsync(AllKinds(critical: false));

        await rig.Sut.PressCapabilityAsync(first.Key, first);
        await rig.Sut.PressCapabilityAsync(second.Key, second);

        rig.Sent.Should().Equal(first, second);
        rig.Sut.ShowConfirm.Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(ValuePairs))]
    public async Task A_view_only_account_neither_arms_nor_sends(DeviceCommandValue first, DeviceCommandValue second)
    {
        var rig = await OpenAsync(AllKinds(critical: true, canControl: false));

        await rig.Sut.PressCapabilityAsync(first.Key, first);
        await rig.Sut.PressCapabilityAsync(first.Key, first);
        await rig.Sut.PressCapabilityAsync(second.Key, second);
        await rig.Sut.ConfirmPendingAsync();

        rig.Commands.Should().BeEmpty();
        rig.Sut.ShowConfirm.Should().BeFalse();
    }

    private static TypedDeviceDetailResponse Thermostat(bool critical, bool canControl = true, bool reportedHeat = true)
        => Detail(
            DeviceType.Climate,
            [
                new("t.target", CapabilityKind.Number, true, "Target", Unit: "celsius", Min: 16, Max: 30, Step: 0.5, IsCritical: critical),
                new("t.heat", CapabilityKind.Number, true, "Heat to", Unit: "celsius", Min: 16, Max: 30, Step: 0.5, IsCritical: critical),
            ],
            reportedHeat ? State(("t.target", Num(24)), ("t.heat", Num(20))) : State(("t.target", Num(24))),
            canControl);

    [Fact]
    public async Task A_critical_stepper_keeps_the_reported_value_until_the_same_press_confirms_it()
    {
        var rig = await OpenAsync(Thermostat(critical: true));
        var heat = rig.Sut.ControlRows.OfType<NumberControlRow>().Single(row => row.Key == "t.heat");

        await rig.Sut.StepNumberAsync(heat, +1);

        rig.Commands.Should().BeEmpty();
        heat.Value.Should().Be(20, "a critical value is not shown as set until it is sent");
        rig.Sut.PendingConfirmKey.Should().Be("t.heat");

        await rig.Sut.StepNumberAsync(heat, +1);

        rig.Sent.Should().ContainSingle().Which.Should().Be(DeviceCommandValue.Number("t.heat", 20.5));
    }

    [Fact]
    public async Task A_critical_stepper_pressed_the_other_way_re_arms()
    {
        var rig = await OpenAsync(Thermostat(critical: true));
        var heat = rig.Sut.ControlRows.OfType<NumberControlRow>().Single(row => row.Key == "t.heat");
        await rig.Sut.StepNumberAsync(heat, +1);

        await rig.Sut.StepNumberAsync(heat, -1);
        rig.Commands.Should().BeEmpty();

        await rig.Sut.ConfirmPendingAsync();

        rig.Sent.Should().ContainSingle().Which.Should().Be(DeviceCommandValue.Number("t.heat", 19.5));
    }

    [Fact]
    public async Task A_stepper_that_is_not_critical_sends_at_once()
    {
        var rig = await OpenAsync(Thermostat(critical: false));
        var heat = rig.Sut.ControlRows.OfType<NumberControlRow>().Single(row => row.Key == "t.heat");

        await rig.Sut.StepNumberAsync(heat, +1);

        rig.Sent.Should().ContainSingle().Which.Should().Be(DeviceCommandValue.Number("t.heat", 20.5));
        rig.Sut.ShowConfirm.Should().BeFalse();
    }

    [Fact]
    public async Task A_stepper_has_no_target_for_a_number_the_device_has_not_reported_or_that_sits_at_its_limit()
    {
        var unreported = await OpenAsync(Thermostat(critical: false, reportedHeat: false));
        var heat = unreported.Sut.ControlRows.OfType<NumberControlRow>().Single(row => row.Key == "t.heat");
        await unreported.Sut.StepNumberAsync(heat, +1);
        unreported.Commands.Should().BeEmpty("an unreported number has no value to step from");

        var atLimit = await OpenAsync(Detail(
            DeviceType.Climate,
            [new("t.heat", CapabilityKind.Number, true, "Heat to", Unit: "celsius", Min: 16, Max: 30, Step: 0.5)],
            State(("t.heat", Num(30)))));
        await atLimit.Sut.StepNumberAsync(atLimit.Sut.ControlRows.OfType<NumberControlRow>().Single(), +1);
        atLimit.Commands.Should().BeEmpty();
    }

    [Fact]
    public async Task A_view_only_account_cannot_step_a_number()
    {
        var rig = await OpenAsync(Thermostat(critical: true, canControl: false));
        var heat = rig.Sut.ControlRows.OfType<NumberControlRow>().Single(row => row.Key == "t.heat");

        await rig.Sut.StepNumberAsync(heat, +1);
        await rig.Sut.StepNumberAsync(heat, +1);

        rig.Commands.Should().BeEmpty();
        rig.Sut.ShowConfirm.Should().BeFalse();
    }

    private static TypedDeviceDetailResponse CameraWith(bool critical, bool canControl = true)
        => Detail(
            DeviceType.Camera,
            [
                new("camera.zoom", CapabilityKind.Number, true, "Zoom", Min: 1, Max: 10, IsCritical: critical),
                new("camera.chimeName", CapabilityKind.Text, true, "Chime name", IsCritical: critical),
            ],
            State(("camera.zoom", Num(4))),
            canControl);

    [Fact]
    public async Task A_critical_slider_commits_on_release_by_arming_and_a_different_release_re_arms()
    {
        var rig = await OpenAsync(CameraWith(critical: true));
        var zoom = rig.Sut.ControlRows.OfType<NumberControlRow>().Single();

        zoom.Value = 7;
        await zoom.CommitCommand.ExecuteAsync(null);
        zoom.Value = 9;
        await zoom.CommitCommand.ExecuteAsync(null);
        rig.Commands.Should().BeEmpty("the second release is another value, so it re-arms rather than confirms the first");

        await rig.Sut.ConfirmPendingAsync();

        rig.Sent.Should().ContainSingle().Which.Should().Be(DeviceCommandValue.Number("camera.zoom", 9));
    }

    [Fact]
    public async Task A_critical_slider_goes_back_to_the_reported_value_when_nothing_confirms_it()
    {
        var rig = await OpenAsync(CameraWith(critical: true));
        var zoom = rig.Sut.ControlRows.OfType<NumberControlRow>().Single();
        zoom.Value = 7;
        await zoom.CommitCommand.ExecuteAsync(null);

        rig.Clock.Advance(CriticalConfirmationState.DefaultConfirmWindow + Second);

        zoom.Value.Should().Be(4);
        rig.Commands.Should().BeEmpty();
    }

    [Fact]
    public async Task A_critical_slider_goes_back_when_the_gate_moves_to_another_capability()
    {
        var rig = await OpenAsync(CameraWith(critical: true));
        var zoom = rig.Sut.ControlRows.OfType<NumberControlRow>().Single();
        zoom.Value = 7;
        await zoom.CommitCommand.ExecuteAsync(null);

        await rig.Sut.PressCapabilityAsync("camera.chimeName", DeviceCommandValue.Text("camera.chimeName", "bell"));

        zoom.Value.Should().Be(4);
        rig.Sut.PendingConfirmKey.Should().Be("camera.chimeName");
    }

    [Fact]
    public async Task A_critical_text_entry_arms_on_its_text_and_the_confirm_sends_the_latest_text()
    {
        var rig = await OpenAsync(CameraWith(critical: true));
        var chime = rig.Sut.ControlRows.OfType<TextControlRow>().Single();

        chime.Value = "bell";
        await chime.CommitCommand.ExecuteAsync(null);
        chime.Value = "gong";
        await chime.CommitCommand.ExecuteAsync(null);
        rig.Commands.Should().BeEmpty();

        await rig.Sut.ConfirmPendingAsync();

        rig.Sent.Should().ContainSingle().Which.Should().Be(DeviceCommandValue.Text("camera.chimeName", "gong"));
    }

    private static TypedDeviceDetailResponse Bulb(bool critical)
        => Detail(
            DeviceType.Light,
            [new("light.color", CapabilityKind.Color, true, "Colour", IsCritical: critical)],
            State(("light.color", new CanonicalCapabilityStateValue(CapabilityKind.Color, Color: new ColorValue(0, 255, 0)))));

    [Fact]
    public async Task A_critical_colour_confirms_the_last_picked_colour_not_the_first()
    {
        var rig = await OpenAsync(Bulb(critical: true));
        var colour = rig.Sut.ControlRows.OfType<ColorControlRow>().Single();

        colour.Pick(0, 100);
        await colour.ApplyCommand.ExecuteAsync(null);
        colour.Pick(240, 100);
        await colour.ApplyCommand.ExecuteAsync(null);
        rig.Commands.Should().BeEmpty();

        await rig.Sut.ConfirmPendingAsync();

        rig.Sent.Should().ContainSingle().Which.ColorValue.Should().Be(new ColorValue(0, 0, 255));
    }

    [Fact]
    public async Task The_picker_is_not_moved_by_a_report_while_a_critical_colour_waits_and_returns_when_it_lapses()
    {
        var rig = await OpenAsync(Bulb(critical: true));
        var colour = rig.Sut.ControlRows.OfType<ColorControlRow>().Single();
        colour.Pick(300, 100);
        await colour.ApplyCommand.ExecuteAsync(null);

        colour.SetStateSilently(new ColorValue(0, 255, 0));
        colour.Hue.Should().Be(300, "the picker still shows the armed colour");

        rig.Clock.Advance(CriticalConfirmationState.DefaultConfirmWindow + Second);

        colour.Hue.Should().BeApproximately(120, 0.5, "the colour that was never sent gives way to what the device reports");
    }

    [Fact]
    public async Task A_colour_that_is_not_critical_is_sent_at_once_and_follows_the_device_afterwards()
    {
        var rig = await OpenAsync(Bulb(critical: false));
        var colour = rig.Sut.ControlRows.OfType<ColorControlRow>().Single();
        colour.Pick(0, 100);

        await colour.ApplyCommand.ExecuteAsync(null);
        colour.SetStateSilently(Blue);

        rig.Sent.Should().ContainSingle();
        colour.Hue.Should().Be(240);
    }

    private static TypedDeviceDetailResponse Dimmer(bool critical, bool canControl = true)
        => Detail(
            DeviceType.Light,
            [
                new("light.isOn", CapabilityKind.Toggle, true, "Power"),
                new("light.brightness", CapabilityKind.Number, true, "Brightness", Unit: "percent", Min: 0, Max: 100, IsCritical: critical),
            ],
            State(("light.isOn", new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: false)), ("light.brightness", Num(40))),
            canControl);

    private static Task Step(Rig rig, double fraction) => rig.Sut.SetLevelStepCommand.ExecuteAsync(new LevelStop(fraction, string.Empty));

    [Fact]
    public async Task A_critical_step_chip_leaves_the_vessel_where_the_device_is_and_the_same_chip_sends()
    {
        var rig = await OpenAsync(Dimmer(critical: true));

        await Step(rig, 0.7);

        rig.Commands.Should().BeEmpty();
        rig.Sut.Level.Should().BeApproximately(0.4, 1e-9);

        await Step(rig, 0.7);

        rig.Sent.Should().ContainSingle().Which.NumberValue.Should().BeApproximately(70, 1e-9);
    }

    [Fact]
    public async Task A_different_step_chip_re_arms_and_the_pill_sends_the_armed_level_not_the_first_row()
    {
        var rig = await OpenAsync(Dimmer(critical: true));

        await Step(rig, 0.25);
        await Step(rig, 0.7);
        rig.Commands.Should().BeEmpty();

        await rig.Sut.ConfirmPendingAsync();

        var sent = rig.Sent.Should().ContainSingle().Subject;
        sent.Key.Should().Be("light.brightness", "the on/off row that comes first is not what was armed");
        sent.NumberValue.Should().BeApproximately(70, 1e-9);
    }

    [Fact]
    public async Task A_critical_drag_arms_on_release_and_the_vessel_returns_when_the_window_lapses()
    {
        var rig = await OpenAsync(Dimmer(critical: true));

        await rig.Sut.SetLevelContinuousCommand.ExecuteAsync(0.6);
        rig.Commands.Should().BeEmpty("a drag in flight sends nothing");
        await rig.Sut.CommitLevelCommand.ExecuteAsync(null);
        rig.Commands.Should().BeEmpty();
        rig.Sut.ShowConfirm.Should().BeTrue();

        rig.Clock.Advance(CriticalConfirmationState.DefaultConfirmWindow + Second);

        rig.Sut.Level.Should().BeApproximately(0.4, 1e-9);
        rig.Commands.Should().BeEmpty();
    }

    [Fact]
    public async Task A_second_critical_release_at_another_level_re_arms_with_the_new_level()
    {
        var rig = await OpenAsync(Dimmer(critical: true));
        await rig.Sut.SetLevelContinuousCommand.ExecuteAsync(0.6);
        await rig.Sut.CommitLevelCommand.ExecuteAsync(null);
        await rig.Sut.SetLevelContinuousCommand.ExecuteAsync(0.8);
        await rig.Sut.CommitLevelCommand.ExecuteAsync(null);
        rig.Commands.Should().BeEmpty();

        await rig.Sut.ConfirmPendingAsync();

        rig.Sent.Should().ContainSingle().Which.NumberValue.Should().BeApproximately(80, 1e-9);
    }

    [Fact]
    public async Task A_step_chip_on_a_vessel_that_is_not_critical_sends_at_once()
    {
        var rig = await OpenAsync(Dimmer(critical: false));

        await Step(rig, 0.7);

        rig.Sent.Should().ContainSingle().Which.NumberValue.Should().BeApproximately(70, 1e-9);
        rig.Sut.ShowConfirm.Should().BeFalse();
    }

    [Fact]
    public async Task A_view_only_account_cannot_step_or_release_the_vessel()
    {
        var rig = await OpenAsync(Dimmer(critical: true, canControl: false));

        await Step(rig, 0.7);
        await Step(rig, 0.7);
        await rig.Sut.CommitLevelCommand.ExecuteAsync(null);

        rig.Commands.Should().BeEmpty();
        rig.Sut.ShowConfirm.Should().BeFalse();
    }

    private static TypedDeviceDetailResponse Setpoint(bool critical)
        => Detail(
            DeviceType.Climate,
            [new("t.target", CapabilityKind.Number, true, "Target", Unit: "celsius", Min: 10, Max: 30, IsCritical: critical)],
            State(("t.target", Num(20))));

    [Fact]
    public async Task A_critical_dial_stepper_counts_from_the_reported_value_so_the_second_press_confirms_the_first()
    {
        var rig = await OpenAsync(Setpoint(critical: true));

        await rig.Sut.StepLevelByAsync(0.5);
        rig.Commands.Should().BeEmpty();
        await rig.Sut.StepLevelByAsync(0.5);

        rig.Sent.Should().ContainSingle().Which.NumberValue.Should().BeApproximately(20.5, 1e-9);
    }

    [Fact]
    public async Task A_dial_stepper_that_is_not_critical_sends_each_press_and_they_add_up()
    {
        var rig = await OpenAsync(Setpoint(critical: false));

        await rig.Sut.StepLevelByAsync(0.5);
        await rig.Sut.StepLevelByAsync(0.5);

        rig.Sent.Select(value => value.NumberValue!.Value).Should().BeEquivalentTo([20.5, 21.0], options => options.Using<double>(ctx => ctx.Subject.Should().BeApproximately(ctx.Expectation, 1e-9)).WhenTypeIs<double>());
    }

    [Fact]
    public async Task A_toggle_and_an_enum_option_pressed_through_the_view_model_arm_per_value()
    {
        var rig = await OpenAsync(AllKinds(critical: true));
        var power = rig.Sut.ControlRows.OfType<ToggleControlRow>().Single();
        var mode = rig.Sut.ControlRows.OfType<EnumControlRow>().Single();

        await rig.Sut.PressToggleAsync(power);
        await rig.Sut.PressToggleAsync(power);
        await rig.Sut.PressEnumOptionAsync(mode, "a");
        await rig.Sut.PressEnumOptionAsync(mode, "b");
        await rig.Sut.ConfirmPendingAsync();

        rig.Sent.Should().Equal(DeviceCommandValue.Toggle("x.power", true), DeviceCommandValue.Enum("x.mode", "b"));
        mode.SelectedOption.Should().BeNull("the selection moves when the device reports it, not when it is pressed");
    }

    [Fact]
    public async Task A_dimmable_light_has_a_primary_toggle_and_a_vessel_and_nothing_else()
    {
        var rig = await OpenAsync(Dimmer(critical: false));

        var sheet = rig.Sut.SheetRows;

        sheet.Primary.Should().BeOfType<ToggleControlRow>().Which.Key.Should().Be("light.isOn");
        sheet.Vessel!.Key.Should().Be("light.brightness");
        sheet.Others.Should().BeEmpty();
        sheet.Colour.Should().BeNull();
    }

    [Fact]
    public async Task A_device_with_only_a_number_applies_its_level_and_one_with_only_an_enum_has_no_primary_button()
    {
        var numberOnly = await OpenAsync(Setpoint(critical: false));
        numberOnly.Sut.SheetRows.Primary.Should().BeSameAs(numberOnly.Sut.SheetRows.Vessel);

        var enumOnly = await OpenAsync(Detail(
            DeviceType.Light,
            [new("x.mode", CapabilityKind.Enum, true, "Mode", AllowedTokens: ["a", "b"])],
            State()));
        enumOnly.Sut.SheetRows.Primary.Should().BeNull();
        enumOnly.Sut.SheetRows.Vessel.Should().BeNull();
        enumOnly.Sut.SheetRows.Others.Should().ContainSingle().Which.Key.Should().Be("x.mode");
    }

    [Fact]
    public async Task Every_declared_enum_text_toggle_and_further_number_has_a_row_in_declared_order()
    {
        var rig = await OpenAsync(Detail(
            DeviceType.Light,
            [
                new("a.level", CapabilityKind.Number, true, "Level", Unit: "percent", Min: 0, Max: 100),
                new("a.mode", CapabilityKind.Enum, true, "Mode", AllowedTokens: ["x", "y"]),
                new("a.isOn", CapabilityKind.Toggle, true, "Power"),
                new("a.second", CapabilityKind.Number, true, "Second", Min: 0, Max: 10),
                new("a.fan", CapabilityKind.Enum, true, "Fan", AllowedTokens: ["lo", "hi"]),
                new("a.alarm", CapabilityKind.Toggle, true, "Alarm"),
                new("a.name", CapabilityKind.Text, true, "Name"),
                new("a.reading", CapabilityKind.Number, false, "Reading"),
            ],
            State()));

        var sheet = rig.Sut.SheetRows;

        sheet.Vessel!.Key.Should().Be("a.level");
        sheet.Primary!.Key.Should().Be("a.isOn");
        sheet.Others.Select(row => row.Key).Should().Equal("a.mode", "a.second", "a.fan", "a.alarm", "a.name");
    }

    [Fact]
    public async Task A_climate_device_gets_a_row_for_each_part_it_declares_and_none_for_a_part_it_does_not()
    {
        var full = await OpenAsync(ClimateFixtures.AirConditioner(with: [ClimateKeys.HeatingSetpoint, ClimateKeys.CoolingSetpoint, ClimateKeys.TargetHumidity]));
        full.Sut.SheetRows.Vessel!.Key.Should().Be(ClimateKeys.Target);
        full.Sut.SheetRows.Others.Select(row => row.Key).Should().Equal(
            ClimateKeys.Mode, ClimateKeys.Fan, ClimateKeys.Swing, ClimateKeys.SwingHorizontal, ClimateKeys.Preset,
            ClimateKeys.HeatingSetpoint, ClimateKeys.CoolingSetpoint, ClimateKeys.TargetHumidity);

        var plain = await OpenAsync(ClimateFixtures.AirConditioner(without: [ClimateKeys.Swing, ClimateKeys.SwingHorizontal, ClimateKeys.Preset], readOnly: [ClimateKeys.Fan]));
        plain.Sut.SheetRows.Others.Select(row => row.Key).Should().Equal(ClimateKeys.Mode);
    }

    [Fact]
    public async Task A_view_only_account_sees_every_part_read_only_and_has_no_button_to_press()
    {
        var rig = await OpenAsync(ClimateFixtures.AirConditioner(with: [ClimateKeys.HeatingSetpoint], canControl: false));

        var sheet = rig.Sut.SheetRows;

        sheet.Vessel.Should().BeNull();
        sheet.Primary.Should().BeNull();
        sheet.Colour.Should().BeNull();
        sheet.Others.Select(row => row.Key).Should().Equal(
            ClimateKeys.Target, ClimateKeys.Mode, ClimateKeys.Fan, ClimateKeys.Swing, ClimateKeys.SwingHorizontal, ClimateKeys.Preset, ClimateKeys.HeatingSetpoint);
        sheet.Others.Should().NotBeEmpty().And.OnlyContain(row => !row.IsControllable);

        var mode = sheet.Others.OfType<EnumControlRow>().First();
        await rig.Sut.PressEnumOptionAsync(mode, "heat");
        await rig.Sut.StepNumberAsync(sheet.Others.OfType<NumberControlRow>().First(), +1);
        rig.Commands.Should().BeEmpty();
    }

    [Fact]
    public async Task With_every_climate_part_critical_each_one_can_be_set_through_the_control_sheet_with_a_confirm()
    {
        string[] every =
        [
            ClimateKeys.Target, ClimateKeys.Mode, ClimateKeys.Fan, ClimateKeys.Swing, ClimateKeys.SwingHorizontal,
            ClimateKeys.Preset, ClimateKeys.HeatingSetpoint, ClimateKeys.CoolingSetpoint, ClimateKeys.TargetHumidity,
        ];
        var rig = await OpenAsync(ClimateFixtures.AirConditioner(
            with: [ClimateKeys.HeatingSetpoint, ClimateKeys.CoolingSetpoint, ClimateKeys.TargetHumidity],
            critical: every));
        rig.Sut.Climate.OffersFullControls.Should().BeTrue();
        rig.Sut.OpenFullControlsCommand.Execute(null);
        rig.Sut.SheetKind.Should().Be(DeviceSheetKind.Control);
        var sheet = rig.Sut.SheetRows;

        await rig.Sut.StepLevelByAsync(0.5);
        await rig.Sut.StepLevelByAsync(0.5);
        var expected = new List<DeviceCommandValue> { DeviceCommandValue.Number(ClimateKeys.Target, 26.5) };

        var tokens = new Dictionary<string, string>
        {
            [ClimateKeys.Mode] = "heat",
            [ClimateKeys.Fan] = "high",
            [ClimateKeys.Swing] = "top",
            [ClimateKeys.SwingHorizontal] = "on",
            [ClimateKeys.Preset] = "boost",
        };
        var numbers = new Dictionary<string, double>
        {
            [ClimateKeys.HeatingSetpoint] = 20.5,
            [ClimateKeys.CoolingSetpoint] = 26.5,
            [ClimateKeys.TargetHumidity] = 55,
        };

        foreach (var row in sheet.Others)
        {
            var before = rig.Commands.Count;
            switch (row)
            {
                case EnumControlRow enumRow:
                    await rig.Sut.PressEnumOptionAsync(enumRow, tokens[enumRow.Key]);
                    expected.Add(DeviceCommandValue.Enum(enumRow.Key, tokens[enumRow.Key]));
                    break;
                case NumberControlRow numberRow:
                    await rig.Sut.StepNumberAsync(numberRow, +1);
                    expected.Add(DeviceCommandValue.Number(numberRow.Key, numbers[numberRow.Key]));
                    break;
                default:
                    throw new InvalidOperationException($"Unexpected row {row.Key}");
            }

            rig.Commands.Count.Should().Be(before, $"{row.Key} is critical and waits for its confirmation");
            await rig.Sut.ConfirmPendingAsync();
            rig.Commands.Count.Should().Be(before + 1);
        }

        rig.Sent.Should().Equal(expected);
        expected.Select(value => value.Key).Should().BeEquivalentTo(every);
    }
}
