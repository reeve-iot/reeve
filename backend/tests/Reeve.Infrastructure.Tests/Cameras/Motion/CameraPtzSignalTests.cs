using AwesomeAssertions;
using Reeve.Infrastructure.Cameras.Motion;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.Motion;

public sealed class CameraPtzSignalTests
{
    private static CameraPtzMembers Members(double? pan = null, double? tilt = null, double? zoom = null, string? preset = null, bool? moving = null) =>
        new(pan, tilt, zoom, preset, moving);

    private static bool Plain(CameraPtzMembers old, CameraPtzMembers updated, bool oldHadState = true) =>
        CameraPtzSignal.ShouldSignal(false, oldHadState, old, updated);

    private static bool Declaring(CameraPtzMembers old, CameraPtzMembers updated) => CameraPtzSignal.ShouldSignal(true, true, old, updated);

    [Theory]
    [InlineData(10, 10.6, true)]
    [InlineData(10, 9.4, true)]
    [InlineData(10, 10.5, false)]
    [InlineData(10, 10.3, false)]
    [InlineData(-170, 175, true)]
    public void Pan_signals_only_beyond_half_a_degree(double before, double after, bool expected)
    {
        Plain(Members(pan: before), Members(pan: after)).Should().Be(expected);
    }

    [Theory]
    [InlineData(0, 0.6, true)]
    [InlineData(20, 19.2, true)]
    [InlineData(20, 20.5, false)]
    [InlineData(20, 19.8, false)]
    public void Tilt_signals_only_beyond_half_a_degree(double before, double after, bool expected)
    {
        Plain(Members(tilt: before), Members(tilt: after)).Should().Be(expected);
    }

    [Theory]
    [InlineData(40, 42, true)]
    [InlineData(40, 38, true)]
    [InlineData(40, 41, false)]
    [InlineData(40, 40, false)]
    public void Zoom_signals_only_beyond_one_percent(double before, double after, bool expected)
    {
        Plain(Members(zoom: before), Members(zoom: after)).Should().Be(expected);
    }

    [Fact]
    public void Every_position_member_inside_its_tolerance_at_once_is_still_jitter()
    {
        Plain(Members(pan: 10, tilt: 5, zoom: 30), Members(pan: 10.4, tilt: 5.4, zoom: 31)).Should().BeFalse();
    }

    [Fact]
    public void A_move_of_one_member_signals_whatever_the_others_do()
    {
        Plain(Members(pan: 10, tilt: 5, zoom: 30), Members(pan: 10, tilt: 5, zoom: 35)).Should().BeTrue();
    }

    [Theory]
    [InlineData("home", "door", true)]
    [InlineData("home", "home", false)]
    [InlineData("home", "Home", true)]
    public void A_preset_signals_when_it_changes_between_two_reported_presets(string before, string after, bool expected)
    {
        Plain(Members(preset: before), Members(preset: after)).Should().Be(expected);
    }

    [Theory]
    [InlineData(179.8, -179.8, false)]
    [InlineData(-179.8, 179.8, false)]
    [InlineData(359.9, 0.1, false)]
    [InlineData(0.1, 359.9, false)]
    [InlineData(359.5, 1, true)]
    [InlineData(170, -170, true)]
    public void Pan_is_judged_by_the_shorter_arc_so_jitter_across_the_wrap_point_is_not_a_move(double before, double after, bool expected)
    {
        Plain(Members(pan: before), Members(pan: after)).Should().Be(expected);
    }

    [Fact]
    public void Tilt_is_a_plain_difference_and_not_an_angle()
    {
        Plain(Members(tilt: -89), Members(tilt: 89)).Should().BeTrue();
    }

    [Fact]
    public void A_first_report_with_every_member_is_not_a_move()
    {
        Plain(Members(), Members(pan: 120, tilt: 30, zoom: 80, preset: "home", moving: true), oldHadState: false).Should().BeFalse();
    }

    [Fact]
    public void A_preset_recalled_after_a_stored_state_that_had_none_is_a_change()
    {
        Plain(Members(pan: 10), Members(pan: 10, preset: "home")).Should().BeTrue();
    }

    [Fact]
    public void A_preset_on_the_first_stored_state_is_not_a_change()
    {
        Plain(Members(), Members(preset: "home"), oldHadState: false).Should().BeFalse();
    }

    [Fact]
    public void A_member_missing_from_the_new_state_is_not_a_move()
    {
        Plain(Members(pan: 120, tilt: 30, zoom: 80, preset: "home"), Members()).Should().BeFalse();
    }

    [Fact]
    public void A_position_member_that_first_appears_is_not_a_move_even_far_from_zero()
    {
        Plain(Members(pan: 10), Members(pan: 10, tilt: 90, zoom: 100)).Should().BeFalse();
    }

    [Fact]
    public void A_preset_that_disappears_is_not_a_change()
    {
        Plain(Members(preset: "home"), Members()).Should().BeFalse();
    }

    [Fact]
    public void PtzMoving_is_not_looked_at_for_a_source_that_does_not_declare_it()
    {
        Plain(Members(moving: false), Members(moving: true)).Should().BeFalse();
    }

    [Fact]
    public void A_declaring_source_signals_when_the_flag_goes_from_false_to_true()
    {
        Declaring(Members(moving: false), Members(moving: true)).Should().BeTrue();
    }

    [Fact]
    public void A_declaring_source_signals_when_the_flag_goes_from_true_to_false()
    {
        Declaring(Members(moving: true), Members(moving: false)).Should().BeTrue();
    }

    [Fact]
    public void A_declaring_source_signals_when_the_flag_first_appears_as_true()
    {
        Declaring(Members(), Members(moving: true)).Should().BeTrue();
    }

    [Fact]
    public void A_declaring_source_does_not_signal_when_the_flag_first_appears_as_false()
    {
        Declaring(Members(), Members(moving: false)).Should().BeFalse();
    }

    [Fact]
    public void A_flag_stuck_at_true_signals_once_and_never_again()
    {
        Declaring(Members(moving: false), Members(moving: true)).Should().BeTrue();
        Declaring(Members(moving: true), Members(moving: true)).Should().BeFalse();
    }

    [Fact]
    public void A_flag_stuck_at_false_never_signals()
    {
        Declaring(Members(moving: false), Members(moving: false)).Should().BeFalse();
    }

    [Fact]
    public void A_declaring_source_that_drops_the_flag_does_not_signal()
    {
        Declaring(Members(moving: true), Members()).Should().BeFalse();
    }

    [Fact]
    public void A_declaring_source_ignores_position_and_preset_changes()
    {
        Declaring(Members(pan: 0, tilt: 0, zoom: 0, preset: "home", moving: false), Members(pan: 90, tilt: 45, zoom: 80, preset: "door", moving: false))
            .Should().BeFalse();
    }
}
