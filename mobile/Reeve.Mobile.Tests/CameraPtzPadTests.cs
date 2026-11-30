using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.ViewModels.Controls;

namespace Reeve.Mobile.Tests;

public sealed class CameraPtzPadTests
{
    private static readonly DateTimeOffset Start = new(2026, 9, 3, 12, 0, 0, TimeSpan.Zero);

    private static NumberControlRow Axis(
        string key,
        string label,
        double value,
        double? min,
        double? max,
        double? step = null,
        bool reported = true,
        bool controllable = true)
        => new(key, label, controllable, min, max, step, "degrees", value, _ => Task.CompletedTask, reported);

    private sealed record Harness(
        CameraPtzPadRow Pad,
        NumberControlRow Pan,
        NumberControlRow Tilt,
        List<IReadOnlyList<DeviceCommandValue>> Sent,
        MutableTimeProvider Clock);

    private static Harness Build(
        double pan = 0,
        double tilt = 0,
        double? panMin = -170,
        double? panMax = 170,
        double? tiltMin = -15,
        double? tiltMax = 24,
        double? step = null,
        bool panReported = true,
        bool tiltReported = true,
        bool canControl = true,
        DeviceControlRow? moving = null)
    {
        var clock = new MutableTimeProvider(Start);
        var sent = new List<IReadOnlyList<DeviceCommandValue>>();
        var panRow = Axis("camera.pan", "Pan", pan, panMin, panMax, step, panReported);
        var tiltRow = Axis("camera.tilt", "Tilt", tilt, tiltMin, tiltMax, step, tiltReported);
        var pad = new CameraPtzPadRow(
            panRow,
            tiltRow,
            moving,
            canControl,
            values =>
            {
                sent.Add(values);
                return Task.CompletedTask;
            },
            clock);
        return new Harness(pad, panRow, tiltRow, sent, clock);
    }

    private static void Settle(Harness harness) => harness.Clock.Advance(CameraPtzPadRow.CommitDebounce + TimeSpan.FromMilliseconds(1));

    [Fact]
    public void A_two_axis_aim_leaves_as_ONE_command_carrying_both_axes()
    {
        var harness = Build();

        harness.Pad.PanRightCommand.Execute(null);
        harness.Pad.TiltUpCommand.Execute(null);
        Settle(harness);

        var command = harness.Sent.Should().ContainSingle().Subject;
        command.Select(value => value.Key).Should().BeEquivalentTo(["camera.pan", "camera.tilt"]);
        command.Should().NotBeEmpty().And.OnlyContain(value => value.Kind == CapabilityKind.Number);
    }

    [Fact]
    public void A_single_axis_aim_carries_only_that_axis()
    {
        var harness = Build();

        harness.Pad.PanLeftCommand.Execute(null);
        Settle(harness);

        var command = harness.Sent.Should().ContainSingle().Subject;
        command.Should().ContainSingle().Which.Key.Should().Be("camera.pan");
    }

    [Fact]
    public void Nothing_is_sent_until_the_presses_stop_arriving()
    {
        var harness = Build();

        harness.Pad.PanRightCommand.Execute(null);
        harness.Clock.Advance(CameraPtzPadRow.CommitDebounce - TimeSpan.FromMilliseconds(10));

        harness.Sent.Should().BeEmpty("a press still inside the debounce has not been committed yet");
    }

    [Fact]
    public void Repeated_presses_accumulate_against_the_pending_target_rather_than_the_stale_report()
    {
        var harness = Build(pan: 0);

        harness.Pad.PanRightCommand.Execute(null);
        harness.Pad.PanRightCommand.Execute(null);
        harness.Pad.PanRightCommand.Execute(null);
        Settle(harness);

        var step = PtzAxis.NudgeStep(harness.Pan);
        var value = harness.Sent.Should().ContainSingle().Subject.Should().ContainSingle().Subject;
        value.NumberValue.Should().Be(3 * step);
    }

    [Fact]
    public void The_nudge_is_a_twentieth_of_the_declared_range_when_the_descriptor_declares_no_step()
    {
        var harness = Build();

        PtzAxis.NudgeStep(harness.Pan).Should().Be(340d / 20);
        PtzAxis.NudgeStep(harness.Tilt).Should().Be(39d / 20);
    }

    [Fact]
    public void A_declared_step_wins_over_the_derived_one()
    {
        var harness = Build(step: 5);

        PtzAxis.NudgeStep(harness.Pan).Should().Be(5);
    }

    [Fact]
    public void An_axis_with_no_declared_range_still_nudges_and_is_never_confined_to_an_invented_one()
    {
        var harness = Build(panMin: null, panMax: null, pan: 12);

        harness.Pad.PanRightCommand.Execute(null);
        Settle(harness);

        var value = harness.Sent.Should().ContainSingle().Subject.Should().ContainSingle().Subject;
        value.NumberValue.Should().Be(12 + PtzAxis.FallbackNudgeDegrees);
    }

    [Fact]
    public void A_target_is_confined_to_the_declared_range()
    {
        var harness = Build(tilt: 23);

        harness.Pad.TiltUpCommand.Execute(null);
        Settle(harness);

        var value = harness.Sent.Should().ContainSingle().Subject.Should().ContainSingle().Subject;
        value.NumberValue.Should().Be(24);
    }

    [Fact]
    public void A_press_at_the_limit_sends_nothing_and_says_why()
    {
        var harness = Build(tilt: 24);

        harness.Pad.TiltUpCommand.Execute(null);
        Settle(harness);

        harness.Sent.Should().BeEmpty();
        harness.Pad.BlockedReason(harness.Tilt, allowed: true, direction: 1).Should().Be("Already at the limit");
    }

    [Fact]
    public void An_axis_the_camera_has_not_reported_cannot_be_nudged()
    {
        var harness = Build(panReported: false);

        harness.Pad.PanRightCommand.Execute(null);
        Settle(harness);

        harness.Sent.Should().BeEmpty();
        harness.Pad.BlockedReason(harness.Pan, allowed: true, direction: 1)
            .Should().Be("Waiting for the camera to report its position");
    }

    [Fact]
    public void Repeated_presses_of_a_fractional_step_stay_on_the_axis_grid()
    {
        var harness = Build(pan: 0, panMin: 0, panMax: 10, step: 0.1);

        for (var press = 0; press < 3; press++)
        {
            harness.Pad.PanRightCommand.Execute(null);
        }

        Settle(harness);

        var value = harness.Sent.Should().ContainSingle().Subject.Should().ContainSingle().Subject;
        value.NumberValue.Should().Be(0.3);
    }

    [Fact]
    public void Centre_aims_both_axes_at_zero_in_one_command_even_when_the_range_is_asymmetric()
    {
        var harness = Build(pan: 100, tilt: 20);

        harness.Pad.CentreCommand.Execute(null);
        Settle(harness);

        var command = harness.Sent.Should().ContainSingle().Subject;
        command.Should().HaveCount(2);
        command.Should().NotBeEmpty().And.OnlyContain(value => value.NumberValue == 0);
    }

    [Fact]
    public void Centre_falls_back_to_the_midpoint_only_when_the_range_excludes_zero()
    {
        var harness = Build(pan: 100, panMin: 10, panMax: 30);

        PtzAxis.RestPosition(harness.Pan).Should().Be(20);
    }

    [Fact]
    public void No_centre_is_offered_when_either_axis_declares_no_range()
    {
        var harness = Build(tiltMin: null, tiltMax: null);

        harness.Pad.HasHome.Should().BeFalse();

        harness.Pad.CentreCommand.Execute(null);
        Settle(harness);
        harness.Sent.Should().BeEmpty();
    }

    [Fact]
    public void A_state_push_arriving_while_the_camera_travels_does_not_drag_the_aim_back()
    {
        var harness = Build(pan: 0);

        harness.Pad.PanRightCommand.Execute(null);
        Settle(harness);
        var target = harness.Pan.Value;

        harness.Pan.SetStateSilently(0);

        harness.Pan.Value.Should().Be(target, "the local aim outranks the reported position while the move is in flight");
    }

    [Fact]
    public void A_second_press_during_the_hold_counts_from_the_aim_and_not_from_the_stale_report()
    {
        var harness = Build(pan: 0);
        var step = PtzAxis.NudgeStep(harness.Pan);

        harness.Pad.PanRightCommand.Execute(null);
        Settle(harness);
        harness.Pan.SetStateSilently(0);

        harness.Pad.PanRightCommand.Execute(null);
        Settle(harness);

        harness.Sent.Should().HaveCount(2);
        harness.Sent[1].Should().ContainSingle().Which.NumberValue.Should().Be(2 * step);
    }

    [Fact]
    public void The_camera_regains_the_aim_once_the_settle_window_lapses()
    {
        var harness = Build(pan: 0);

        harness.Pad.PanRightCommand.Execute(null);
        Settle(harness);
        harness.Clock.Advance(CameraPtzPadRow.Settle + TimeSpan.FromMilliseconds(1));

        harness.Pan.SetStateSilently(42);

        harness.Pan.Value.Should().Be(42, "once the move has settled the device is the authority again");
    }

    [Fact]
    public void A_camera_that_reports_itself_moving_is_held_for_as_long_as_it_keeps_moving()
    {
        var moving = new ToggleControlRow("camera.ptzMoving", "Moving", false, true, _ => Task.CompletedTask);
        var harness = Build(pan: 0, moving: moving);

        harness.Pad.PanRightCommand.Execute(null);
        Settle(harness);
        var target = harness.Pan.Value;

        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        harness.Pan.SetStateSilently(0);

        harness.Pan.Value.Should().Be(target, "a camera still reporting motion has not arrived yet");
    }

    [Fact]
    public void The_hold_ends_a_short_grace_after_the_moving_flag_clears()
    {
        var moving = new ToggleControlRow("camera.ptzMoving", "Moving", false, true, _ => Task.CompletedTask);
        var harness = Build(pan: 0, moving: moving);

        harness.Pad.PanRightCommand.Execute(null);
        Settle(harness);
        harness.Clock.Advance(TimeSpan.FromSeconds(30));

        moving.SetStateSilently(false);
        harness.Pan.SetStateSilently(1);
        harness.Pan.Value.Should().NotBe(1, "the grace has not elapsed yet");

        harness.Clock.Advance(CameraPtzPadRow.Settle + TimeSpan.FromMilliseconds(1));
        harness.Pan.SetStateSilently(2);
        harness.Pan.Value.Should().Be(2, "once the grace lapses the device is the authority again");
    }

    [Fact]
    public void A_camera_that_latches_its_moving_flag_cannot_wedge_the_hold_forever()
    {
        var moving = new ToggleControlRow("camera.ptzMoving", "Moving", false, true, _ => Task.CompletedTask);
        var harness = Build(pan: 0, moving: moving);

        harness.Pad.PanRightCommand.Execute(null);
        Settle(harness);

        harness.Clock.Advance(CameraPtzPadRow.SettleCap + TimeSpan.FromSeconds(1));
        harness.Pan.SetStateSilently(5);

        harness.Pan.Value.Should().Be(5);
    }

    [Fact]
    public void A_controllable_moving_flag_is_read_as_a_toggle()
    {
        var moving = new ToggleControlRow("camera.ptzMoving", "Moving", true, true, _ => Task.CompletedTask);
        var harness = Build(moving: moving);

        harness.Pad.IsMoving.Should().BeTrue();
    }

    [Fact]
    public void Detaching_gives_the_axes_back_to_the_device()
    {
        var harness = Build(pan: 0);

        harness.Pad.PanRightCommand.Execute(null);
        Settle(harness);
        harness.Pad.Detach();

        harness.Pan.SetStateSilently(7);

        harness.Pan.Value.Should().Be(7);
    }

    [Fact]
    public void An_aim_still_inside_the_debounce_when_the_sheet_closes_is_sent_rather_than_dropped()
    {
        var harness = Build();

        harness.Pad.PanRightCommand.Execute(null);
        harness.Pad.Flush();

        harness.Sent.Should().ContainSingle();
    }

    [Fact]
    public void A_slider_drag_supersedes_a_debounce_the_buttons_armed()
    {
        var harness = Build(pan: 0);

        harness.Pad.PanRightCommand.Execute(null);
        harness.Pan.Value = 90;
        harness.Pad.CommitPanDragCommand.Execute(null);
        Settle(harness);

        var value = harness.Sent.Should().ContainSingle().Subject.Should().ContainSingle().Subject;
        value.NumberValue.Should().Be(90);
    }

    [Fact]
    public void A_drag_on_one_axis_and_a_press_on_the_other_still_leave_together()
    {
        var harness = Build();

        harness.Pan.Value = 50;
        harness.Pad.CommitPanDragCommand.Execute(null);
        harness.Pad.TiltUpCommand.Execute(null);
        Settle(harness);

        harness.Sent.Should().ContainSingle().Which.Should().HaveCount(2);
    }

    [Fact]
    public void A_viewer_account_gets_a_pad_that_refuses_and_says_why()
    {
        var harness = Build(canControl: false);

        harness.Pad.CanPan.Should().BeFalse();
        harness.Pad.CanTilt.Should().BeFalse();

        harness.Pad.PanRightCommand.Execute(null);
        harness.Pad.CentreCommand.Execute(null);
        Settle(harness);

        harness.Sent.Should().BeEmpty();
        harness.Pad.BlockedReason(harness.Pan, allowed: false, direction: 1).Should().Be("You cannot control this camera");
    }

    [Fact]
    public void The_readout_names_an_unreported_axis_as_missing_rather_than_as_the_domain_floor()
    {
        var harness = Build(panReported: false, tilt: 3);

        harness.Pad.PositionDisplay.Should().Contain(CanonicalValueFormatter.Missing);
    }
}
