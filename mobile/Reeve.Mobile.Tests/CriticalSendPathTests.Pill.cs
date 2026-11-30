using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.ViewModels;
using Reeve.Mobile.Core.ViewModels.Controls;

namespace Reeve.Mobile.Tests;

public sealed partial class CriticalSendPathTests
{
    private static void Push(Rig rig, params (string Key, CanonicalCapabilityStateValue Value)[] state)
        => rig.Updates.RaiseDeviceStateChanged(new DeviceStateChangedEvent(
            rig.DeviceId, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "Fresh", "Light", CanonicalState: State(state)));

    private static string Pct(double value) => CanonicalValueFormatter.Number(value, "percent");

    public static IEnumerable<object[]> PillTexts()
    {
        yield return [DeviceCommandValue.Toggle("x.power", true), "Set Power to On?", null!];
        yield return [DeviceCommandValue.Toggle("x.power", false), "Set Power to Off?", null!];
        yield return [DeviceCommandValue.Enum("x.mode", "b"), "Set Mode to B?", null!];
        yield return [DeviceCommandValue.OpenEnum("x.free", "one"), "Set Free to One?", null!];
        yield return [DeviceCommandValue.Number("x.level", 41), $"Set Level to {Pct(41)}?", null!];
        yield return [DeviceCommandValue.Text("x.name", "Hello"), "Set Name to “Hello”?", null!];
        yield return [DeviceCommandValue.Color("x.color", Red), "Set Colour to #FF0000?", "#FF0000"];
    }

    [Theory]
    [MemberData(nameof(PillTexts))]
    public async Task The_pill_names_the_part_and_the_value_for_every_kind(DeviceCommandValue value, string expected, string? swatch)
    {
        var rig = await OpenAsync(AllKinds(critical: true));

        await rig.Sut.PressCapabilityAsync(value.Key, value);

        rig.Sut.PendingConfirmText.Should().Be(expected);
        rig.Sut.PendingConfirmSwatch.Should().Be(swatch);
        rig.Sut.HasPendingConfirmSwatch.Should().Be(swatch is not null);
    }

    [Fact]
    public async Task The_pill_is_empty_once_nothing_is_armed()
    {
        var rig = await OpenAsync(AllKinds(critical: true));
        await rig.Sut.PressCapabilityAsync("x.mode", DeviceCommandValue.Enum("x.mode", "b"));

        await rig.Sut.ConfirmPendingAsync();

        rig.Sut.PendingConfirmText.Should().BeEmpty();
        rig.Sut.PendingConfirmSwatch.Should().BeNull();
    }

    [Fact]
    public void Values_that_travel_together_are_named_together()
    {
        var text = ConfirmCopy.Text(
        [
            ("Pan", DeviceCommandValue.Number("camera.ptzPan", 20), "degree"),
            ("Tilt", DeviceCommandValue.Number("camera.ptzTilt", -5), "degree"),
        ]);

        text.Should().Be($"Set Pan to {CanonicalValueFormatter.Number(20, "degree")}, Tilt to {CanonicalValueFormatter.Number(-5, "degree")}?");
    }

    [Fact]
    public async Task A_report_while_the_vessel_waits_leaves_the_pill_and_the_confirm_on_the_armed_level()
    {
        var rig = await OpenAsync(Dimmer(critical: true));
        await Step(rig, 0.7);

        Push(rig, ("light.brightness", Num(55)), ("light.isOn", new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: false)));

        rig.Sut.PendingConfirmText.Should().Be($"Set Brightness to {Pct(70)}?");
        await rig.Sut.ConfirmPendingAsync();
        rig.Sent.Should().ContainSingle().Which.NumberValue.Should().BeApproximately(70, 1e-9);
    }

    [Fact]
    public async Task A_report_while_a_slider_waits_leaves_the_pill_and_the_confirm_on_the_armed_value()
    {
        var rig = await OpenAsync(CameraWith(critical: true));
        var zoom = rig.Sut.ControlRows.OfType<NumberControlRow>().Single();
        zoom.Value = 7;
        await zoom.CommitCommand.ExecuteAsync(null);

        Push(rig, ("camera.zoom", Num(5)));

        zoom.Value.Should().Be(5, "the control follows the device");
        rig.Sut.PendingConfirmText.Should().Be($"Set Zoom to {CanonicalValueFormatter.Number(7, null)}?");
        await rig.Sut.ConfirmPendingAsync();
        rig.Sent.Should().ContainSingle().Which.Should().Be(DeviceCommandValue.Number("camera.zoom", 7));
    }

    [Fact]
    public async Task A_report_while_a_text_waits_leaves_the_confirm_on_the_armed_text()
    {
        var rig = await OpenAsync(CameraWith(critical: true));
        var chime = rig.Sut.ControlRows.OfType<TextControlRow>().Single();
        chime.Value = "bell";
        await chime.CommitCommand.ExecuteAsync(null);

        Push(rig, ("camera.chimeName", new CanonicalCapabilityStateValue(CapabilityKind.Text, Text: "ding")));

        rig.Sut.PendingConfirmText.Should().Be("Set Chime name to “bell”?");
        await rig.Sut.ConfirmPendingAsync();
        rig.Sent.Should().ContainSingle().Which.Should().Be(DeviceCommandValue.Text("camera.chimeName", "bell"));
    }

    private static TypedDeviceDetailResponse Pan(bool critical)
        => Detail(
            DeviceType.Camera,
            [
                new("camera.pan", CapabilityKind.Number, true, "Pan", IsCritical: critical),
                new("camera.chimeName", CapabilityKind.Text, true, "Chime name", IsCritical: critical),
            ],
            State(("camera.pan", Num(10)), ("camera.chimeName", new CanonicalCapabilityStateValue(CapabilityKind.Text, Text: "ding"))));

    private static async Task<(Rig Rig, NumberControlRow Pan)> ArmedPanAsync(double typed = 20)
    {
        var rig = await OpenAsync(Pan(critical: true));
        var pan = rig.Sut.ControlRows.OfType<NumberControlRow>().Single();
        pan.Draft = typed.ToString(System.Globalization.CultureInfo.CurrentCulture);
        await pan.CommitDraftCommand.ExecuteAsync(null);
        return (rig, pan);
    }

    [Fact]
    public async Task A_colour_picked_over_the_armed_one_withdraws_the_question_and_the_next_apply_asks_again()
    {
        var rig = await OpenAsync(Bulb(critical: true));
        var colour = rig.Sut.ControlRows.OfType<ColorControlRow>().Single();
        colour.Pick(0, 100);
        await colour.ApplyCommand.ExecuteAsync(null);

        colour.Pick(240, 100);
        rig.Sut.ShowConfirm.Should().BeFalse("the question was about red");
        rig.Sut.PendingConfirmText.Should().BeEmpty();

        await colour.ApplyCommand.ExecuteAsync(null);
        rig.Commands.Should().BeEmpty("the first commit of blue asks");
        rig.Sut.PendingConfirmText.Should().Be("Set Colour to #0000FF?");
        rig.Sut.PendingConfirmSwatch.Should().Be("#0000FF");

        await colour.ApplyCommand.ExecuteAsync(null);
        rig.Sent.Should().ContainSingle().Which.ColorValue.Should().Be(new ColorValue(0, 0, 255));
    }

    [Fact]
    public async Task A_picked_colour_stays_an_unsent_draft_when_the_question_is_withdrawn_and_a_report_does_not_move_it()
    {
        var rig = await OpenAsync(Bulb(critical: true));
        var colour = rig.Sut.ControlRows.OfType<ColorControlRow>().Single();
        colour.Pick(0, 100);
        await colour.ApplyCommand.ExecuteAsync(null);
        colour.Pick(240, 100);

        Push(rig, ("light.color", new CanonicalCapabilityStateValue(CapabilityKind.Color, Color: new ColorValue(0, 255, 0))));

        colour.Hue.Should().Be(240);
        rig.Sut.ShowConfirm.Should().BeFalse();
        rig.Commands.Should().BeEmpty();
    }

    [Fact]
    public async Task Picking_a_colour_back_to_the_reported_one_withdraws_the_confirmation()
    {
        var rig = await OpenAsync(Bulb(critical: true));
        var colour = rig.Sut.ControlRows.OfType<ColorControlRow>().Single();
        colour.Pick(0, 100);
        await colour.ApplyCommand.ExecuteAsync(null);

        colour.Pick(120, 100);

        rig.Sut.ShowConfirm.Should().BeFalse();
        rig.Commands.Should().BeEmpty();
    }

    [Fact]
    public async Task Picking_a_colour_arms_nothing_by_itself()
    {
        var rig = await OpenAsync(Bulb(critical: true));
        var colour = rig.Sut.ControlRows.OfType<ColorControlRow>().Single();

        colour.Pick(0, 100);

        rig.Sut.ShowConfirm.Should().BeFalse();
        rig.Commands.Should().BeEmpty();
    }

    [Fact]
    public async Task A_number_typed_over_the_armed_one_withdraws_the_question_and_stays_as_an_unsent_draft()
    {
        var (rig, pan) = await ArmedPanAsync(20);

        pan.Draft = "25";

        rig.Sut.ShowConfirm.Should().BeFalse();
        rig.Sut.PendingConfirmText.Should().BeEmpty();
        pan.Draft.Should().Be("25");
        Push(rig, ("camera.pan", Num(12)));
        pan.Draft.Should().Be("25", "a report does not touch what was typed");
        rig.Commands.Should().BeEmpty();
        await rig.Sut.ConfirmPendingAsync();
        rig.Commands.Should().BeEmpty("nothing is asked, so the pill has nothing to send");
    }

    [Fact]
    public async Task A_typed_number_is_asked_on_Return_and_asked_again_after_an_edit()
    {
        var rig = await OpenAsync(Pan(critical: true));
        var pan = rig.Sut.ControlRows.OfType<NumberControlRow>().Single();

        pan.Draft = "20";
        rig.Sut.ShowConfirm.Should().BeFalse("typing asks nothing");
        await pan.CommitDraftCommand.ExecuteAsync(null);
        rig.Sut.PendingConfirmText.Should().Be($"Set Pan to {CanonicalValueFormatter.Number(20, null)}?");

        pan.Draft = "25";
        await pan.CommitDraftCommand.ExecuteAsync(null);

        rig.Commands.Should().BeEmpty("the first Return of 25 asks, it does not answer");
        rig.Sut.PendingConfirmText.Should().Be($"Set Pan to {CanonicalValueFormatter.Number(25, null)}?");

        await pan.CommitDraftCommand.ExecuteAsync(null);

        rig.Sent.Should().ContainSingle().Which.Should().Be(DeviceCommandValue.Number("camera.pan", 25));
    }

    [Fact]
    public async Task A_report_while_a_typed_number_waits_leaves_the_pill_and_the_confirm_on_the_armed_number()
    {
        var (rig, _) = await ArmedPanAsync(20);

        Push(rig, ("camera.pan", Num(12)));

        rig.Sut.PendingConfirmText.Should().Be($"Set Pan to {CanonicalValueFormatter.Number(20, null)}?");
        await rig.Sut.ConfirmPendingAsync();
        rig.Sent.Should().ContainSingle().Which.Should().Be(DeviceCommandValue.Number("camera.pan", 20));
    }

    [Fact]
    public async Task Typing_the_reported_number_back_withdraws_the_confirmation()
    {
        var (rig, pan) = await ArmedPanAsync(20);

        pan.Draft = "10";

        rig.Sut.ShowConfirm.Should().BeFalse();
        rig.Commands.Should().BeEmpty();
        pan.Draft.Should().Be("10");
    }

    [Fact]
    public async Task Typing_arms_nothing_and_half_typed_text_is_ignored()
    {
        var rig = await OpenAsync(Pan(critical: true));
        var pan = rig.Sut.ControlRows.OfType<NumberControlRow>().Single();

        pan.Draft = "20";
        rig.Sut.ShowConfirm.Should().BeFalse();

        await pan.CommitDraftCommand.ExecuteAsync(null);
        pan.Draft = "2x";
        pan.Draft = string.Empty;

        rig.Sut.PendingConfirmText.Should().Be($"Set Pan to {CanonicalValueFormatter.Number(20, null)}?", "text that is not a number is not a new value");
    }

    [Fact]
    public async Task A_text_typed_over_the_armed_one_withdraws_the_question_and_the_next_commit_asks_again()
    {
        var rig = await OpenAsync(Pan(critical: true));
        var chime = rig.Sut.ControlRows.OfType<TextControlRow>().Single();
        chime.Value = "bell";
        await chime.CommitCommand.ExecuteAsync(null);

        chime.Value = "gong";
        rig.Sut.ShowConfirm.Should().BeFalse();
        chime.Value.Should().Be("gong");

        await chime.CommitCommand.ExecuteAsync(null);
        rig.Commands.Should().BeEmpty();
        rig.Sut.PendingConfirmText.Should().Be("Set Chime name to “gong”?");
        await chime.CommitCommand.ExecuteAsync(null);

        rig.Sent.Should().ContainSingle().Which.Should().Be(DeviceCommandValue.Text("camera.chimeName", "gong"));
    }

    [Fact]
    public async Task A_report_of_a_text_arms_nothing_and_withdraws_nothing()
    {
        var rig = await OpenAsync(Pan(critical: true));

        Push(rig, ("camera.pan", Num(12)), ("camera.chimeName", new CanonicalCapabilityStateValue(CapabilityKind.Text, Text: "dong")));

        rig.Sut.ShowConfirm.Should().BeFalse();
        rig.Commands.Should().BeEmpty();
    }

    [Fact]
    public async Task Releasing_a_slider_on_the_reported_value_withdraws_the_confirmation()
    {
        var rig = await OpenAsync(CameraWith(critical: true));
        var zoom = rig.Sut.ControlRows.OfType<NumberControlRow>().Single();
        zoom.Value = 7;
        await zoom.CommitCommand.ExecuteAsync(null);

        zoom.Value = 4;
        await zoom.CommitCommand.ExecuteAsync(null);

        rig.Sut.ShowConfirm.Should().BeFalse();
        rig.Commands.Should().BeEmpty();
    }

    [Fact]
    public async Task A_critical_vessel_released_on_the_reported_level_arms_nothing_and_withdraws_what_waited()
    {
        var rig = await OpenAsync(Dimmer(critical: true));

        await rig.Sut.CommitLevelCommand.ExecuteAsync(null);
        rig.Sut.ShowConfirm.Should().BeFalse("applying the level the device already has is not an action");

        await Step(rig, 0.7);
        rig.Sut.ShowConfirm.Should().BeTrue();
        await Step(rig, 0.4);

        rig.Sut.ShowConfirm.Should().BeFalse();
        rig.Commands.Should().BeEmpty();
    }

    [Fact]
    public async Task A_lapse_drops_the_typed_number_and_the_row_shows_the_reported_one()
    {
        var (rig, pan) = await ArmedPanAsync(20);

        rig.Clock.Advance(CriticalConfirmationState.DefaultConfirmWindow + Second);

        rig.Sut.ShowConfirm.Should().BeFalse();
        pan.Draft.Should().Be(10.ToString(System.Globalization.CultureInfo.CurrentCulture));
        pan.Value.Should().Be(10);
        rig.Commands.Should().BeEmpty();
    }

    [Fact]
    public async Task A_lapse_after_a_withdrawn_number_leaves_nothing_to_confirm()
    {
        var (rig, pan) = await ArmedPanAsync(20);
        pan.Draft = "10";

        rig.Clock.Advance(CriticalConfirmationState.DefaultConfirmWindow + Second);
        await rig.Sut.ConfirmPendingAsync();

        rig.Commands.Should().BeEmpty();
    }

    [Fact]
    public async Task Loading_another_device_drops_what_was_armed_on_the_first()
    {
        var rig = await OpenAsync(CameraWith(critical: true));
        var zoom = rig.Sut.ControlRows.OfType<NumberControlRow>().Single();
        zoom.Value = 7;
        await zoom.CommitCommand.ExecuteAsync(null);

        await rig.Sut.LoadAsync(Guid.NewGuid());
        await rig.Sut.ConfirmPendingAsync();

        rig.Sut.ShowConfirm.Should().BeFalse();
        rig.Commands.Should().BeEmpty();
    }

    [Fact]
    public async Task An_aim_that_is_not_critical_neither_answers_nor_drops_a_waiting_confirmation()
    {
        var rig = await OpenAsync(Detail(
            DeviceType.Light,
            [
                new("x.power", CapabilityKind.Toggle, true, "Power", IsCritical: true),
                new("x.level", CapabilityKind.Number, true, "Level", Min: 0, Max: 10),
            ],
            State()));
        var power = rig.Sut.ControlRows.OfType<ToggleControlRow>().Single();
        await rig.Sut.PressToggleAsync(power);

        await rig.Sut.PressCapabilityBatchAsync(CameraPtzPadRow.PadKey, [DeviceCommandValue.Number("x.level", 5)]);

        rig.Sent.Should().ContainSingle().Which.Should().Be(DeviceCommandValue.Number("x.level", 5));
        rig.Sut.ShowConfirm.Should().BeTrue();
        await rig.Sut.ConfirmPendingAsync();
        rig.Sent.Should().Equal(DeviceCommandValue.Number("x.level", 5), DeviceCommandValue.Toggle("x.power", true));
    }

    [Fact]
    public async Task The_primary_button_is_the_devices_own_power_and_a_part_it_cannot_name_stays_a_row()
    {
        var oscillateOnly = await OpenAsync(Detail(DeviceType.Fan, [new("fan.oscillate", CapabilityKind.Toggle, true, "Oscillate")], State()));
        oscillateOnly.Sut.SheetRows.Primary.Should().BeNull();
        oscillateOnly.Sut.SheetRows.Others.Should().ContainSingle().Which.Key.Should().Be("fan.oscillate");

        var fan = await OpenAsync(Detail(
            DeviceType.Fan,
            [new("fan.oscillate", CapabilityKind.Toggle, true, "Oscillate"), new("fan.isOn", CapabilityKind.Toggle, true, "Power")],
            State()));
        fan.Sut.SheetRows.Primary!.Key.Should().Be("fan.isOn");
        fan.Sut.SheetRows.Others.Select(row => row.Key).Should().Equal("fan.oscillate");

        var twoPowers = await OpenAsync(Detail(
            DeviceType.Light,
            [new("a.isOn", CapabilityKind.Toggle, true, "A"), new("b.isOn", CapabilityKind.Toggle, true, "B")],
            State()));
        twoPowers.Sut.SheetRows.Primary.Should().BeNull();
        twoPowers.Sut.SheetRows.Others.Select(row => row.Key).Should().Equal("a.isOn", "b.isOn");
    }

    [Fact]
    public void A_stepper_is_disabled_where_it_would_do_nothing()
    {
        var atTop = new NumberControlRow("k", "K", true, 0, 10, 1, null, 10, null);
        atTop.CanStepUp.Should().BeFalse();
        atTop.CanStepDown.Should().BeTrue();

        var unreported = new NumberControlRow("k", "K", true, 0, 10, 1, null, 5, null, reported: false);
        unreported.CanStepUp.Should().BeFalse();
        unreported.CanStepDown.Should().BeFalse();

        atTop.SetStateSilently(4);
        atTop.CanStepUp.Should().BeTrue("the limit moves with the report");
    }
}
