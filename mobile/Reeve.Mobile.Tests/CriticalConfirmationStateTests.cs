using AwesomeAssertions;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Tests;

public sealed class CriticalConfirmationStateTests
{
    [Fact]
    public void A_non_critical_press_dispatches_immediately_and_never_arms()
    {
        var sut = new CriticalConfirmationState();

        var action = sut.Press(isCritical: false, capabilityKey: "cap", now: TimeSpan.Zero);

        action.Should().Be(ConfirmationAction.Dispatch);
        sut.IsArmed(TimeSpan.Zero).Should().BeFalse();
        sut.IsArmed(TimeSpan.FromSeconds(1)).Should().BeFalse();
    }

    [Fact]
    public void A_first_critical_press_arms_and_shows_confirm_within_the_window()
    {
        var sut = new CriticalConfirmationState();

        var action = sut.Press(isCritical: true, capabilityKey: "cap", now: TimeSpan.Zero);

        action.Should().Be(ConfirmationAction.ShowConfirm);
        sut.IsArmed(TimeSpan.FromSeconds(3)).Should().BeTrue("still inside the 4 s window");
    }

    [Fact]
    public void A_second_critical_press_within_the_window_dispatches_then_disarms()
    {
        var sut = new CriticalConfirmationState();
        sut.Press(isCritical: true, capabilityKey: "cap", now: TimeSpan.Zero).Should().Be(ConfirmationAction.ShowConfirm);

        var second = sut.Press(isCritical: true, capabilityKey: "cap", now: TimeSpan.FromSeconds(3));

        second.Should().Be(ConfirmationAction.Dispatch);
        sut.IsArmed(TimeSpan.FromSeconds(3)).Should().BeFalse("dispatch disarms the machine");
    }

    [Fact]
    public void The_window_auto_disarms_after_four_seconds()
    {
        var sut = new CriticalConfirmationState();
        sut.Press(isCritical: true, capabilityKey: "cap", now: TimeSpan.Zero);

        sut.IsArmed(TimeSpan.FromSeconds(5)).Should().BeFalse("the 4 s window has lapsed");
    }

    [Fact]
    public void A_press_after_the_window_lapses_re_arms_instead_of_dispatching()
    {
        var sut = new CriticalConfirmationState();
        sut.Press(isCritical: true, capabilityKey: "cap", now: TimeSpan.Zero);

        var reArm = sut.Press(isCritical: true, capabilityKey: "cap", now: TimeSpan.FromSeconds(5));

        reArm.Should().Be(ConfirmationAction.ShowConfirm, "the stale window means this is a fresh first tap");
        sut.IsArmed(TimeSpan.FromSeconds(6)).Should().BeTrue();
    }

    [Fact]
    public void The_default_confirm_window_is_exactly_four_seconds()
    {
        var sut = new CriticalConfirmationState();
        sut.Press(isCritical: true, capabilityKey: "cap", now: TimeSpan.Zero);

        sut.IsArmed(TimeSpan.FromSeconds(4)).Should().BeTrue("4 s is still within the inclusive window");
        sut.IsArmed(TimeSpan.FromMilliseconds(4001)).Should().BeFalse("just past 4 s the window is closed");
    }

    [Fact]
    public void The_confirm_window_is_injectable_for_deterministic_tests()
    {
        var sut = new CriticalConfirmationState(confirmWindow: TimeSpan.FromSeconds(1));
        sut.Press(isCritical: true, capabilityKey: "cap", now: TimeSpan.Zero);

        sut.IsArmed(TimeSpan.FromMilliseconds(500)).Should().BeTrue();
        sut.IsArmed(TimeSpan.FromMilliseconds(1500)).Should().BeFalse("past the injected 1 s window");
        sut.Press(isCritical: true, capabilityKey: "cap", now: TimeSpan.FromMilliseconds(1500))
            .Should().Be(ConfirmationAction.ShowConfirm, "re-arms after the injected window lapses");
    }

    [Fact]
    public void Reset_disarms_the_machine_so_the_next_press_arms_afresh()
    {
        var sut = new CriticalConfirmationState();
        sut.Press(isCritical: true, capabilityKey: "cap", now: TimeSpan.Zero);

        sut.Reset();

        sut.IsArmed(TimeSpan.FromSeconds(1)).Should().BeFalse("Reset clears the armed window");
        sut.Press(isCritical: true, capabilityKey: "cap", now: TimeSpan.FromSeconds(1))
            .Should().Be(ConfirmationAction.ShowConfirm, "after Reset the next critical press is a first tap");
    }

    [Fact]
    public void A_non_critical_press_while_armed_dispatches_and_clears_the_arming()
    {
        var sut = new CriticalConfirmationState();
        sut.Press(isCritical: true, capabilityKey: "cap", now: TimeSpan.Zero);

        var action = sut.Press(isCritical: false, capabilityKey: "cap", now: TimeSpan.FromSeconds(1));

        action.Should().Be(ConfirmationAction.Dispatch);
        sut.IsArmed(TimeSpan.FromSeconds(1)).Should().BeFalse("a non-critical dispatch leaves nothing armed");
    }

    [Fact]
    public void A_critical_press_of_a_different_capability_while_armed_re_arms_instead_of_dispatching()
    {
        var sut = new CriticalConfirmationState();
        sut.Press(isCritical: true, capabilityKey: "A", now: TimeSpan.Zero)
            .Should().Be(ConfirmationAction.ShowConfirm);

        var pressB = sut.Press(isCritical: true, capabilityKey: "B", now: TimeSpan.FromSeconds(1));

        pressB.Should().Be(ConfirmationAction.ShowConfirm, "a different critical capability must not confirm on A's armed window");

        sut.Press(isCritical: true, capabilityKey: "B", now: TimeSpan.FromSeconds(2))
            .Should().Be(ConfirmationAction.Dispatch, "B's own confirming second tap dispatches");
        sut.Press(isCritical: true, capabilityKey: "A", now: TimeSpan.FromSeconds(3))
            .Should().Be(ConfirmationAction.ShowConfirm, "A was superseded by B, so a fresh A press re-arms");
    }

    [Fact]
    public void A_second_press_of_the_SAME_capability_within_the_window_still_dispatches()
    {
        var sut = new CriticalConfirmationState();
        sut.Press(isCritical: true, capabilityKey: "A", now: TimeSpan.Zero);

        sut.Press(isCritical: true, capabilityKey: "A", now: TimeSpan.FromSeconds(1))
            .Should().Be(ConfirmationAction.Dispatch, "the same critical capability confirms on its second tap");
    }
}
