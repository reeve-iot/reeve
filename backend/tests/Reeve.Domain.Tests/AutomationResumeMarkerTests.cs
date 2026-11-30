using AwesomeAssertions;
using Reeve.Domain.Entities;

namespace Reeve.Domain.Tests;

public sealed class AutomationResumeMarkerTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 9, 12, 0, 0, TimeSpan.Zero);

    private static Automation Make(bool enabled = true) =>
        new(Guid.NewGuid(), "Porch", null, Guid.NewGuid(), null, enabled, false, Guid.NewGuid(), Now);

    private static Automation ModelDisabled()
    {
        var automation = Make();
        automation.DisableForDeviceModel(Now);
        return automation;
    }

    [Fact]
    public void A_new_automation_carries_no_marker()
    {
        Make().ModelResumeEligible.Should().BeFalse();
    }

    [Fact]
    public void Switching_an_enabled_automation_off_for_the_device_model_sets_the_marker()
    {
        var automation = Make(enabled: true);

        automation.DisableForDeviceModel(Now);

        automation.ModelResumeEligible.Should().BeTrue();
    }

    [Fact]
    public void A_model_disable_of_an_operator_disabled_automation_leaves_the_marker_unset()
    {
        var automation = Make(enabled: false);

        automation.DisableForDeviceModel(Now);

        automation.ModelResumeEligible.Should().BeFalse();
    }

    [Fact]
    public void A_model_disable_of_an_automation_the_inputs_cascade_switched_off_leaves_the_marker_unset()
    {
        var automation = Make(enabled: true);
        automation.DisableForWorkflowInputs(Now, null);

        automation.DisableForDeviceModel(Now.AddMinutes(1));

        automation.ModelResumeEligible.Should().BeFalse();
    }

    [Fact]
    public void A_repeated_model_disable_keeps_the_marker()
    {
        var automation = ModelDisabled();

        automation.DisableForDeviceModel(Now.AddMinutes(1));

        automation.ModelResumeEligible.Should().BeTrue();
    }

    [Fact]
    public void A_repeated_model_disable_does_not_set_a_marker_the_first_one_left_unset()
    {
        var automation = Make(enabled: false);
        automation.DisableForDeviceModel(Now);

        automation.DisableForDeviceModel(Now.AddMinutes(1));

        automation.ModelResumeEligible.Should().BeFalse();
    }

    [Fact]
    public void A_save_clears_the_marker()
    {
        var automation = ModelDisabled();

        automation.Update("Porch", null, automation.WorkflowId, null, Now.AddMinutes(1));

        automation.ModelResumeEligible.Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Enabling_or_disabling_by_hand_clears_the_marker(bool enabled)
    {
        var automation = ModelDisabled();

        automation.SetEnabled(enabled, Now.AddMinutes(1));

        automation.ModelResumeEligible.Should().BeFalse();
    }

    [Fact]
    public void Switching_debug_mode_clears_the_marker()
    {
        var automation = ModelDisabled();

        automation.SetDebugMode(true, Now.AddMinutes(1));

        automation.ModelResumeEligible.Should().BeFalse();
    }

    [Fact]
    public void The_inputs_cascade_clears_the_marker()
    {
        var automation = ModelDisabled();

        automation.DisableForWorkflowInputs(Now.AddMinutes(1), null);

        automation.ModelResumeEligible.Should().BeFalse();
    }

    [Fact]
    public void Releasing_the_model_disable_without_a_resume_clears_the_marker()
    {
        var automation = ModelDisabled();

        automation.ClearModelDisable();

        automation.ModelResumeEligible.Should().BeFalse();
    }

    [Fact]
    public void The_operator_write_method_the_trigger_paths_call_clears_the_marker()
    {
        var automation = ModelDisabled();

        automation.ClearResumeMarker();

        automation.ModelResumeEligible.Should().BeFalse();
    }

    [Fact]
    public void A_clear_leaves_the_model_disable_itself_in_place()
    {
        var automation = ModelDisabled();

        automation.ClearResumeMarker();

        automation.ModelDisabledAtUtc.Should().NotBeNull();
        automation.IsEnabled.Should().BeFalse();
    }

    [Fact]
    public void A_host_rewrite_of_the_inputs_keeps_the_marker_and_the_model_disable()
    {
        var automation = ModelDisabled();

        automation.RewriteInputsForHost("{\"Channel\":2}", Now.AddMinutes(1));

        automation.InputParametersJson.Should().Be("{\"Channel\":2}");
        automation.ModelResumeEligible.Should().BeTrue();
        automation.ModelDisabledAtUtc.Should().NotBeNull();
        automation.IsEnabled.Should().BeFalse();
    }

    [Fact]
    public void A_host_rewrite_does_not_set_a_marker_on_an_automation_that_never_had_one()
    {
        var automation = Make(enabled: false);

        automation.RewriteInputsForHost("{}", Now.AddMinutes(1));

        automation.ModelResumeEligible.Should().BeFalse();
    }

    [Fact]
    public void Resuming_enables_the_automation_and_clears_the_reason_the_disable_state_and_the_marker()
    {
        var automation = ModelDisabled();

        automation.ResumeAfterModelDisable(Now.AddMinutes(1));

        automation.IsEnabled.Should().BeTrue();
        automation.DisabledReason.Should().BeNull();
        automation.ModelDisabledAtUtc.Should().BeNull();
        automation.EnabledBeforeModelDisable.Should().BeNull();
        automation.ModelResumeEligible.Should().BeFalse();
        automation.UpdatedAtUtc.Should().Be(Now.AddMinutes(1));
    }

    [Fact]
    public void Releasing_the_model_disable_without_a_resume_clears_the_device_model_reason_and_leaves_the_automation_off()
    {
        var automation = ModelDisabled();

        automation.ClearModelDisable();

        automation.DisabledReason.Should().BeNull();
        automation.ModelDisabledAtUtc.Should().BeNull();
        automation.IsEnabled.Should().BeFalse();
    }

    [Fact]
    public void Releasing_a_model_block_on_an_automation_the_inputs_cascade_switched_off_keeps_that_reason_and_does_not_enable_it()
    {
        var automation = Make();
        automation.DisableForWorkflowInputs(Now, null);
        automation.DisableForDeviceModel(Now.AddMinutes(1));

        automation.ClearModelDisable();

        automation.DisabledReason.Should().Be(AutomationDisabledReasons.WorkflowInputsChanged);
        automation.IsEnabled.Should().BeFalse();
        automation.ModelDisabledAtUtc.Should().BeNull();
    }
}
