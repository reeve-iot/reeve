using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.ViewModels.Climate;

namespace Reeve.Mobile.Tests;

public sealed class ClimateSheetModelTests
{
    private static readonly TimeSpan Quiet = ClimateSheetModel.QuietPeriod;
    private static readonly TimeSpan Settle = ClimateSheetModel.SettleHold;

    private sealed class Rig : IDisposable
    {
        private readonly object gate = new();
        private readonly List<(Guid Device, DeviceCommandValue Value)> sent = [];

        private readonly SynchronizationContext? previousContext = SynchronizationContext.Current;

        public Rig(TypedDeviceDetailResponse? detail = null)
        {
            SynchronizationContext.SetSynchronizationContext(new InlineSynchronizationContext());
            Detail = detail ?? ClimateFixtures.AirConditioner();
            Model = new ClimateSheetModel(
                (device, value) =>
                {
                    lock (gate)
                    {
                        sent.Add((device, value));
                    }

                    return Respond(value);
                },
                Clock,
                background: message => Background.Add(message),
                isShown: () => Visible);
            Show(Detail);
        }

        public List<string> Background { get; } = [];

        public bool Visible { get; set; } = true;

        public FakeTimeProvider Clock { get; } = new();

        public ClimateSheetModel Model { get; }

        public TypedDeviceDetailResponse Detail { get; private set; }

        public Func<DeviceCommandValue, Task<ClimateSendResult>> Respond { get; set; } = _ => Task.FromResult(new ClimateSendResult(true));

        public IReadOnlyList<DeviceCommandValue> Sent
        {
            get
            {
                lock (gate)
                {
                    return sent.Select(entry => entry.Value).ToArray();
                }
            }
        }

        public IReadOnlyList<Guid> SentTo
        {
            get
            {
                lock (gate)
                {
                    return sent.Select(entry => entry.Device).ToArray();
                }
            }
        }

        public void Show(TypedDeviceDetailResponse detail)
        {
            Detail = detail;
            Model.Apply(ClimateFixtures.View(detail), detail.Id, detail.FriendlyName);
        }

        public void Push(TypedDeviceDetailResponse next) => Show(next with { Id = Detail.Id });

        public static void Expect(Func<bool> condition) => condition().Should().BeTrue("the sheet should have reached this state");

        public void Dispose()
        {
            Model.Dispose();
            SynchronizationContext.SetSynchronizationContext(previousContext);
        }
    }

    [Fact]
    public void A_run_of_taps_sends_one_command_with_the_last_value()
    {
        using var rig = new Rig();

        rig.Model.Setpoint!.Nudge(1);
        rig.Model.Setpoint.Nudge(1);
        rig.Model.Setpoint.Nudge(1);
        rig.Model.Setpoint.Text.Should().Contain("27", "the dial follows the taps at once");
        rig.Clock.Advance(Quiet - TimeSpan.FromMilliseconds(1));
        rig.Sent.Should().BeEmpty("the quiet period has not passed");

        rig.Clock.Advance(TimeSpan.FromMilliseconds(1));
        Rig.Expect(() => rig.Sent.Count == 1);
        rig.Sent.Single().Should().Be(DeviceCommandValue.Number(ClimateKeys.Target, 27.5));

        rig.Clock.Advance(Settle);
        rig.Sent.Should().HaveCount(1);
        rig.Model.Setpoint.Value.Should().Be(26, "the device never reported the change, so its report wins after the hold");
    }

    [Fact]
    public void Every_tap_starts_the_quiet_period_again()
    {
        using var rig = new Rig();

        rig.Model.Setpoint!.Nudge(-1);
        rig.Clock.Advance(Quiet * 0.75);
        rig.Model.Setpoint.Nudge(-1);
        rig.Clock.Advance(Quiet * 0.75);
        rig.Sent.Should().BeEmpty("the second tap restarted the wait");

        rig.Clock.Advance(Quiet * 0.25);
        Rig.Expect(() => rig.Sent.Count == 1);
        rig.Sent.Single().Should().Be(DeviceCommandValue.Number(ClimateKeys.Target, 25));
    }

    [Fact]
    public void A_drag_sends_nothing_while_the_finger_is_down_however_long_it_rests()
    {
        using var rig = new Rig();
        var setpoint = rig.Model.Setpoint!;

        Touch.Down(setpoint, 270);
        Touch.Move(setpoint, 270);
        rig.Clock.Advance(Quiet * 5);
        rig.Sent.Should().BeEmpty();

        Touch.Up(setpoint, 270);
        rig.Clock.Advance(Quiet);
        Rig.Expect(() => rig.Sent.Count == 1);
        rig.Sent.Single().Number().Should().BeGreaterThan(16, "straight up is mid-range, not the minimum");
    }

    [Fact]
    public void A_refusal_puts_the_dial_back_on_the_reported_value_and_says_so()
    {
        using var rig = new Rig();
        rig.Respond = _ => Task.FromResult(new ClimateSendResult(false, "The change was not saved. Refreshing."));

        rig.Model.Setpoint!.Nudge(1);
        rig.Clock.Advance(Quiet);
        Rig.Expect(() => rig.Model.HasNotice);

        rig.Model.Notice.Should().Be("The change was not saved. Refreshing.");
        rig.Model.Setpoint.Value.Should().Be(26);
    }

    [Fact]
    public void A_send_that_throws_is_a_refusal_not_a_crash()
    {
        using var rig = new Rig();
        rig.Respond = _ => throw new TimeoutException("the server did not answer");

        rig.Model.Setpoint!.Nudge(1);
        rig.Clock.Advance(Quiet);
        Rig.Expect(() => rig.Model.HasNotice);

        rig.Model.Notice.Should().Be(ClimateInput<double>.NotAccepted);
        rig.Model.Setpoint.Value.Should().Be(26);
    }

    [Fact]
    public void A_send_cancelled_underneath_is_a_refusal_too()
    {
        using var rig = new Rig();
        rig.Respond = _ => Task.FromCanceled<ClimateSendResult>(new CancellationToken(canceled: true));

        rig.Model.Setpoint!.Nudge(1);
        rig.Clock.Advance(Quiet);
        Rig.Expect(() => rig.Model.HasNotice);

        rig.Model.Setpoint.Value.Should().Be(26);
    }

    [Fact]
    public void A_push_while_a_change_is_waiting_does_not_move_the_dial_and_the_sent_value_holds_until_reported()
    {
        using var rig = new Rig();
        rig.Model.Setpoint!.Nudge(1);
        rig.Push(ClimateFixtures.AirConditioner(target: 20));
        rig.Model.Setpoint.Value.Should().Be(26.5, "a push never moves what the person is changing");

        rig.Clock.Advance(Quiet);
        Rig.Expect(() => rig.Sent.Count == 1);
        rig.Push(ClimateFixtures.AirConditioner(target: 20));
        rig.Model.Setpoint.Value.Should().Be(26.5, "the device has not reported the new value yet");

        rig.Push(ClimateFixtures.AirConditioner(target: 26.5));
        rig.Push(ClimateFixtures.AirConditioner(target: 21));
        rig.Model.Setpoint.Value.Should().Be(21, "the device reported the change, so a later push is followed again");
    }

    [Fact]
    public void A_change_the_device_never_reports_gives_way_to_its_report_after_the_hold()
    {
        using var rig = new Rig();
        rig.Model.Setpoint!.Nudge(1);
        rig.Clock.Advance(Quiet);
        Rig.Expect(() => rig.Sent.Count == 1);

        rig.Clock.Advance(Settle);
        Rig.Expect(() => rig.Model.Setpoint.Value == 26);
    }

    [Fact]
    public void The_dial_stays_inside_the_declared_range()
    {
        using var rig = new Rig();
        var setpoint = rig.Model.Setpoint!;

        for (var i = 0; i < 40; i++)
        {
            setpoint.Nudge(1);
        }

        setpoint.Value.Should().Be(30);
        for (var i = 0; i < 80; i++)
        {
            setpoint.Nudge(-1);
        }

        setpoint.Value.Should().Be(16);
    }

    [Fact]
    public void Choosing_a_mode_sends_it_at_once_and_rings_it()
    {
        using var rig = new Rig();
        var modes = rig.Model.Modes!;
        modes.Options.Single(o => o.IsSelected).Token.Should().Be("cool");

        modes.Options.Single(o => o.Token == "heat").SelectCommand.Execute(null);

        Rig.Expect(() => rig.Sent.Count == 1);
        rig.Sent.Single().Should().Be(DeviceCommandValue.Enum(ClimateKeys.Mode, "heat"));
        modes.Options.Single(o => o.IsSelected).Token.Should().Be("heat");
    }

    [Fact]
    public void Every_declared_mode_is_a_chip_and_the_row_has_no_cap()
    {
        using var rig = new Rig();

        rig.Model.Modes!.Options.Select(o => o.Token).Should().Equal(ClimateFixtures.DefaultModes);
    }

    [Fact]
    public void A_refused_mode_returns_the_ring_to_the_reported_mode()
    {
        using var rig = new Rig();
        rig.Respond = _ => Task.FromResult(new ClimateSendResult(false));

        rig.Model.Modes!.Options.Single(o => o.Token == "dry").SelectCommand.Execute(null);
        Rig.Expect(() => rig.Model.HasNotice);

        rig.Model.Modes.Options.Single(o => o.IsSelected).Token.Should().Be("cool");
    }

    [Fact]
    public void The_vendor_off_token_rings_the_off_chip()
    {
        using var rig = new Rig(ClimateFixtures.AirConditioner(mode: "off", running: null));

        rig.Model.Modes!.Options.Single(o => o.IsSelected).Token.Should().Be("system_off");
    }

    [Fact]
    public void Fan_swing_and_preset_each_send_their_own_capability()
    {
        using var rig = new Rig();

        rig.Model.Extras.Single(e => e.Key == ClimateKeys.Fan).Select("high");
        rig.Model.Extras.Single(e => e.Key == ClimateKeys.Swing).Select("auto");
        Rig.Expect(() => rig.Sent.Count == 2);

        rig.Sent.Should().BeEquivalentTo(
        [
            DeviceCommandValue.Enum(ClimateKeys.Fan, "high"),
            DeviceCommandValue.Enum(ClimateKeys.Swing, "auto"),
        ]);
    }

    [Fact]
    public void A_choice_that_is_not_among_the_declared_options_is_ignored()
    {
        using var rig = new Rig();

        rig.Model.Extras.Single(e => e.Key == ClimateKeys.Fan).Select("turbo");
        rig.Model.Modes!.Select("plasma");

        rig.Clock.Advance(Quiet * 2);
        rig.Sent.Should().BeEmpty();
    }

    [Fact]
    public void A_view_only_account_cannot_send_anything()
    {
        using var rig = new Rig(ClimateFixtures.AirConditioner(canControl: false));

        rig.Model.Setpoint!.Nudge(1);
        Touch.Down(rig.Model.Setpoint, 270);
        Touch.Up(rig.Model.Setpoint, 270);
        rig.Model.Modes!.Options.Single(o => o.Token == "heat").SelectCommand.Execute(null);
        rig.Model.Extras.Single(e => e.Key == ClimateKeys.Fan).Select("high");
        rig.Clock.Advance(Quiet * 2);

        rig.Sent.Should().BeEmpty();
        rig.Model.Setpoint.Value.Should().Be(26);
        rig.Model.Modes.Options.Single(o => o.Token == "heat").SelectCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public void A_device_with_only_a_setpoint_has_no_other_controls()
    {
        using var rig = new Rig(ClimateFixtures.AirConditioner(without: [ClimateKeys.Mode, ClimateKeys.Running, ClimateKeys.Current, ClimateKeys.Fan, ClimateKeys.Swing, ClimateKeys.SwingHorizontal, ClimateKeys.Preset]));

        rig.Model.HasSetpoint.Should().BeTrue();
        rig.Model.HasModes.Should().BeFalse();
        rig.Model.HasExtras.Should().BeFalse();
        rig.Model.HasCurrent.Should().BeFalse();
        rig.Model.HasBadge.Should().BeFalse();
    }

    [Fact]
    public void A_device_with_only_modes_has_no_dial()
    {
        using var rig = new Rig(ClimateFixtures.AirConditioner(without: [ClimateKeys.Target, ClimateKeys.Fan, ClimateKeys.Swing, ClimateKeys.SwingHorizontal, ClimateKeys.Preset]));

        rig.Model.HasSetpoint.Should().BeFalse();
        rig.Model.HasModes.Should().BeTrue();
        rig.Model.HasExtras.Should().BeFalse();
    }

    [Fact]
    public void Closing_the_sheet_sends_a_waiting_change_to_the_device_it_was_made_for()
    {
        using var rig = new Rig();
        var device = rig.Detail.Id;
        rig.Model.Setpoint!.Nudge(1);

        rig.Model.Flush();

        Rig.Expect(() => rig.Sent.Count == 1);
        rig.SentTo.Single().Should().Be(device);
    }

    [Fact]
    public void Opening_another_device_sends_a_waiting_change_to_the_first_not_the_second()
    {
        using var rig = new Rig();
        var first = rig.Detail.Id;
        rig.Model.Setpoint!.Nudge(1);

        rig.Show(ClimateFixtures.AirConditioner());

        Rig.Expect(() => rig.Sent.Count == 1);
        rig.SentTo.Single().Should().Be(first);
        rig.Model.Setpoint.Value.Should().Be(26, "the second device shows its own report");
        rig.Clock.Advance(Quiet * 2);
        rig.Sent.Should().HaveCount(1);
    }

    [Fact]
    public void Clearing_the_sheet_removes_every_control()
    {
        using var rig = new Rig();

        rig.Model.Clear();

        rig.Model.HasSetpoint.Should().BeFalse();
        rig.Model.HasModes.Should().BeFalse();
        rig.Model.HasExtras.Should().BeFalse();
        rig.Model.Tint.Should().Be(ClimateTint.Neutral);
    }

    [Fact]
    public void A_change_queued_behind_an_in_flight_send_survives_opening_another_device()
    {
        using var rig = new Rig();
        var first = rig.Detail.Id;
        var answer = new TaskCompletionSource<ClimateSendResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Respond = _ => answer.Task;

        rig.Model.Setpoint!.Nudge(1);
        rig.Clock.Advance(Quiet);
        Rig.Expect(() => rig.Sent.Count == 1);
        rig.Respond = _ => Task.FromResult(new ClimateSendResult(true));
        rig.Model.Setpoint.Nudge(1);

        rig.Show(ClimateFixtures.AirConditioner());
        answer.SetResult(new ClimateSendResult(true));

        Rig.Expect(() => rig.Sent.Count == 2);
        rig.SentTo.Should().NotBeEmpty().And.OnlyContain(id => id == first);
        rig.Sent[1].Should().Be(DeviceCommandValue.Number(ClimateKeys.Target, 27));
    }

    [Fact]
    public void A_change_queued_behind_an_in_flight_send_survives_Clear()
    {
        using var rig = new Rig();
        var answer = new TaskCompletionSource<ClimateSendResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Respond = _ => answer.Task;

        rig.Model.Setpoint!.Nudge(1);
        rig.Clock.Advance(Quiet);
        Rig.Expect(() => rig.Sent.Count == 1);
        rig.Respond = _ => Task.FromResult(new ClimateSendResult(true));
        rig.Model.Setpoint.Nudge(1);

        rig.Model.Clear();
        answer.SetResult(new ClimateSendResult(true));

        Rig.Expect(() => rig.Sent.Count == 2);
        rig.Sent[1].Should().Be(DeviceCommandValue.Number(ClimateKeys.Target, 27));
    }

    [Fact]
    public void Tapping_the_ringed_mode_again_while_it_settles_sends_nothing_more()
    {
        using var rig = new Rig();

        rig.Model.Modes!.Select("heat");
        rig.Sent.Should().HaveCount(1, "a mode is sent at once");

        rig.Model.Modes.Select("heat");
        rig.Sent.Should().HaveCount(1, "heat is already what the sheet asked for");
    }

    private static Rig CriticalRig() => new(ClimateFixtures.AirConditioner(critical: [ClimateKeys.Target, ClimateKeys.Mode]));

    [Fact]
    public void A_critical_dial_shows_the_reported_value_and_neither_a_tap_nor_a_touch_changes_or_sends_it()
    {
        using var rig = CriticalRig();
        var dial = rig.Model.Setpoint!;

        dial.IsControllable.Should().BeFalse();
        dial.IsLocked.Should().BeTrue();
        dial.Nudge(1);
        Touch.Down(dial, 90);
        Touch.Move(dial, 135);
        Touch.Up(dial, 135);
        rig.Clock.Advance(Quiet + Settle);

        dial.Value.Should().Be(26);
        rig.Sent.Should().BeEmpty();
    }

    [Fact]
    public void A_critical_mode_shows_the_reported_chip_and_a_tap_on_another_sends_nothing()
    {
        using var rig = CriticalRig();
        var modes = rig.Model.Modes!;

        modes.IsControllable.Should().BeFalse();
        modes.Options.Should().NotBeEmpty().And.OnlyContain(option => !option.IsControllable);
        modes.Options.Single(option => option.Token == "heat").SelectCommand.CanExecute(null).Should().BeFalse();
        modes.Select("heat");

        modes.Options.Single(option => option.IsSelected).Token.Should().Be("cool");
        rig.Sent.Should().BeEmpty();
    }

    [Fact]
    public void A_critical_number_shows_its_value_dimmed_and_a_nudge_sends_nothing()
    {
        using var rig = new Rig(ClimateFixtures.AirConditioner(with: [ClimateKeys.TargetHumidity], critical: [ClimateKeys.TargetHumidity]));
        var humidity = rig.Model.Numbers.Single();

        humidity.IsControllable.Should().BeFalse();
        humidity.ShowsStepper.Should().BeTrue("a locked stepper is drawn, dimmed");
        humidity.IsLocked.Should().BeTrue();
        humidity.NudgeUpCommand.CanExecute(null).Should().BeFalse();
        humidity.Nudge(1);
        rig.Clock.Advance(Quiet);

        humidity.Text.Should().Contain("50");
        rig.Sent.Should().BeEmpty();
    }

    [Fact]
    public void A_critical_segment_choice_cannot_be_changed_here()
    {
        using var rig = new Rig(ClimateFixtures.AirConditioner(critical: [ClimateKeys.Fan]));
        var fan = rig.Model.Extras.Single(e => e.Key == ClimateKeys.Fan);

        fan.IsControllable.Should().BeFalse();
        fan.Select("high");

        fan.Selected.Should().Be("auto");
        rig.Sent.Should().BeEmpty();
    }

    [Fact]
    public void A_non_critical_part_beside_a_critical_one_still_sends_at_once()
    {
        using var rig = CriticalRig();

        rig.Model.Extras.Single(e => e.Key == ClimateKeys.Fan).Select("high");

        Rig.Expect(() => rig.Sent.Count == 1);
        rig.Sent.Single().Should().Be(DeviceCommandValue.Enum(ClimateKeys.Fan, "high"));
    }

    [Theory]
    [InlineData(ClimateKeys.Target)]
    [InlineData(ClimateKeys.Mode)]
    [InlineData(ClimateKeys.Fan)]
    [InlineData(ClimateKeys.TargetHumidity)]
    public void Full_controls_are_offered_when_any_declared_part_is_critical(string critical)
    {
        using var rig = new Rig(ClimateFixtures.AirConditioner(with: [ClimateKeys.TargetHumidity], critical: [critical]));

        rig.Model.OffersFullControls.Should().BeTrue();
    }

    [Fact]
    public void Full_controls_are_not_offered_when_nothing_declared_is_critical()
    {
        using var rig = new Rig(ClimateFixtures.AirConditioner(with: [ClimateKeys.TargetHumidity]));

        rig.Model.OffersFullControls.Should().BeFalse();
    }

    [Fact]
    public void Full_controls_are_not_offered_for_a_critical_part_the_account_cannot_set_anyway()
    {
        using var viewOnly = new Rig(ClimateFixtures.AirConditioner(canControl: false, critical: [ClimateKeys.Target, ClimateKeys.Mode]));
        using var readOnly = new Rig(ClimateFixtures.AirConditioner(readOnly: [ClimateKeys.Mode], critical: [ClimateKeys.Mode]));

        viewOnly.Model.OffersFullControls.Should().BeFalse();
        readOnly.Model.OffersFullControls.Should().BeFalse();
    }

    [Fact]
    public void Full_controls_follow_the_device_the_sheet_shows()
    {
        using var rig = CriticalRig();
        rig.Model.OffersFullControls.Should().BeTrue();

        rig.Model.Clear();

        rig.Model.OffersFullControls.Should().BeFalse();
    }

    [Fact]
    public void A_refusal_that_lands_after_the_sheet_closed_goes_to_the_background_with_the_device_name()
    {
        using var rig = new Rig();
        var answer = new TaskCompletionSource<ClimateSendResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Respond = _ => answer.Task;
        rig.Model.Setpoint!.Nudge(1);
        rig.Model.Flush();
        Rig.Expect(() => rig.Sent.Count == 1);

        rig.Visible = false;
        answer.SetResult(new ClimateSendResult(false, "The change was not saved."));

        Rig.Expect(() => rig.Background.Count == 1);
        rig.Background.Single().Should().Be("Living room AC: The change was not saved.");
        rig.Model.HasNotice.Should().BeFalse("nobody is looking at this sheet");
    }

    [Fact]
    public void A_refusal_for_the_previous_device_never_appears_on_the_next_devices_sheet()
    {
        using var rig = new Rig();
        var answer = new TaskCompletionSource<ClimateSendResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Respond = _ => answer.Task;
        rig.Model.Setpoint!.Nudge(1);

        rig.Show(ClimateFixtures.AirConditioner());
        Rig.Expect(() => rig.Sent.Count == 1);
        answer.SetResult(new ClimateSendResult(false));

        Rig.Expect(() => rig.Background.Count == 1);
        rig.Model.HasNotice.Should().BeFalse();
        rig.Model.Setpoint!.Value.Should().Be(26, "the second device keeps its own report");
    }

    [Fact]
    public void A_refusal_while_the_sheet_is_open_stays_on_the_sheet()
    {
        using var rig = new Rig();
        rig.Respond = _ => Task.FromResult(new ClimateSendResult(false));

        rig.Model.Modes!.Select("heat");
        Rig.Expect(() => rig.Model.HasNotice);

        rig.Background.Should().BeEmpty();
    }

    [Fact]
    public void A_notice_goes_away_by_itself()
    {
        using var rig = new Rig();
        rig.Respond = _ => Task.FromResult(new ClimateSendResult(false));
        rig.Model.Modes!.Select("heat");
        Rig.Expect(() => rig.Model.HasNotice);

        rig.Clock.Advance(ClimateSheetModel.NoticeLifetime);

        Rig.Expect(() => !rig.Model.HasNotice);
    }

    [Fact]
    public void Touching_down_on_the_dial_changes_nothing()
    {
        using var rig = new Rig();
        var dial = rig.Model.Setpoint!;

        Touch.Down(dial, 270);
        rig.Clock.Advance(Quiet * 3);

        dial.Value.Should().Be(26);
        rig.Sent.Should().BeEmpty();
    }

    [Fact]
    public void A_gesture_the_scroll_view_takes_over_changes_nothing_and_sends_nothing()
    {
        using var rig = new Rig();
        var dial = rig.Model.Setpoint!;

        Touch.Down(dial, 270);
        dial.TouchMove(0, -100 + 30);
        dial.TouchCancel();
        rig.Clock.Advance(Quiet * 3);

        dial.Value.Should().Be(26, "the value shown before the touch is back");
        rig.Sent.Should().BeEmpty();
    }

    [Fact]
    public void A_tap_on_the_dial_that_ends_in_release_chooses_the_value_under_it_and_sends_it_once()
    {
        using var rig = new Rig();
        var dial = rig.Model.Setpoint!;

        Touch.Down(dial, 270);
        Touch.Up(dial, 270);
        rig.Clock.Advance(Quiet);

        Rig.Expect(() => rig.Sent.Count == 1);
        rig.Sent.Single().Number().Should().BeApproximately(23, 1, "straight up is the middle of 16..30");
    }

    [Fact]
    public void A_drag_shows_where_it_points_while_the_finger_is_down_and_chooses_on_release()
    {
        using var rig = new Rig();
        var dial = rig.Model.Setpoint!;

        Touch.Down(dial, 200);
        Touch.Move(dial, 300);
        var during = dial.Value;
        rig.Clock.Advance(Quiet * 2);
        rig.Sent.Should().BeEmpty();

        Touch.Up(dial, 300);
        rig.Clock.Advance(Quiet);

        Rig.Expect(() => rig.Sent.Count == 1);
        rig.Sent.Single().Number().Should().Be(during);
    }

    [Fact]
    public void A_cancelled_drag_leaves_an_earlier_nudge_to_be_sent()
    {
        using var rig = new Rig();
        var dial = rig.Model.Setpoint!;
        dial.Nudge(1);

        Touch.Down(dial, 270);
        Touch.Move(dial, 300);
        dial.TouchCancel();
        rig.Clock.Advance(Quiet);

        Rig.Expect(() => rig.Sent.Count == 1);
        rig.Sent.Single().Should().Be(DeviceCommandValue.Number(ClimateKeys.Target, 26.5));
    }

    [Fact]
    public void Each_declared_number_sends_its_own_capability_and_a_run_of_taps_is_one_command()
    {
        using var rig = new Rig(ClimateFixtures.AirConditioner(with: [ClimateKeys.HeatingSetpoint, ClimateKeys.CoolingSetpoint, ClimateKeys.TargetHumidity]));

        rig.Model.Numbers.Single(n => n.Key == ClimateKeys.HeatingSetpoint).Nudge(1);
        rig.Model.Numbers.Single(n => n.Key == ClimateKeys.HeatingSetpoint).Nudge(1);
        rig.Model.Numbers.Single(n => n.Key == ClimateKeys.CoolingSetpoint).Nudge(-1);
        rig.Model.Numbers.Single(n => n.Key == ClimateKeys.TargetHumidity).Nudge(1);
        rig.Clock.Advance(Quiet);

        Rig.Expect(() => rig.Sent.Count == 3);
        rig.Sent.Should().BeEquivalentTo(
        [
            DeviceCommandValue.Number(ClimateKeys.HeatingSetpoint, 21),
            DeviceCommandValue.Number(ClimateKeys.CoolingSetpoint, 25.5),
            DeviceCommandValue.Number(ClimateKeys.TargetHumidity, 55),
        ]);
    }

    [Fact]
    public void A_device_with_dual_setpoints_and_no_single_target_can_change_a_setpoint()
    {
        using var rig = new Rig(ClimateFixtures.AirConditioner(
            without: [ClimateKeys.Target, ClimateKeys.Mode, ClimateKeys.Fan, ClimateKeys.Swing, ClimateKeys.SwingHorizontal, ClimateKeys.Preset],
            with: [ClimateKeys.HeatingSetpoint, ClimateKeys.CoolingSetpoint]));

        rig.Model.HasSetpoint.Should().BeFalse();
        rig.Model.HasSummary.Should().BeTrue("the room temperature and badge still have a place");
        rig.Model.Numbers.Single(n => n.Key == ClimateKeys.HeatingSetpoint).Nudge(1);
        rig.Clock.Advance(Quiet);

        Rig.Expect(() => rig.Sent.Count == 1);
        rig.Sent.Single().Should().Be(DeviceCommandValue.Number(ClimateKeys.HeatingSetpoint, 20.5));
    }

    [Fact]
    public void A_device_that_declares_none_of_the_extra_numbers_has_none()
    {
        using var rig = new Rig();

        rig.Model.HasNumbers.Should().BeFalse();
        rig.Model.HasReadings.Should().BeFalse();
    }

    [Fact]
    public void A_reported_target_outside_the_declared_range_reads_as_reported()
    {
        using var rig = new Rig(ClimateFixtures.AirConditioner(target: 5));

        rig.Model.Setpoint!.Text.Should().Contain("5").And.NotContain("16");
        rig.Model.Setpoint.Fraction.Should().Be(0, "only the arc is clamped");
    }

    [Fact]
    public void With_no_dial_and_nothing_to_report_there_is_no_summary_block()
    {
        using var rig = new Rig(ClimateFixtures.AirConditioner(without: [ClimateKeys.Target, ClimateKeys.Running, ClimateKeys.Current, ClimateKeys.Mode]));

        rig.Model.HasSummary.Should().BeFalse();
    }
}

internal static class ClimateCommandValueExtensions
{
    public static double Number(this DeviceCommandValue value) => value.NumberValue ?? double.NaN;
}

internal static class Touch
{
    private static (double X, double Y) At(double degrees) =>
        (100 * Math.Cos(degrees * Math.PI / 180d), 100 * Math.Sin(degrees * Math.PI / 180d));

    public static void Down(ClimateSetpoint dial, double degrees) { var (x, y) = At(degrees); dial.TouchDown(x, y); }

    public static void Move(ClimateSetpoint dial, double degrees) { var (x, y) = At(degrees); dial.TouchMove(x, y); }

    public static void Up(ClimateSetpoint dial, double degrees) { var (x, y) = At(degrees); dial.TouchUp(x, y); }
}
