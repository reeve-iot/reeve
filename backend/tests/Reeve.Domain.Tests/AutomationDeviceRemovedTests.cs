using AwesomeAssertions;
using Reeve.Domain.Entities;

namespace Reeve.Domain.Tests;

public sealed class AutomationDeviceRemovedTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 9, 12, 0, 0, TimeSpan.Zero);

    private static Automation Make(bool enabled) =>
        new(Guid.NewGuid(), "High power - shed load", null, Guid.NewGuid(), null, enabled, false, Guid.NewGuid(), Now);

    [Fact]
    public void A_running_automation_is_stopped_once_with_the_removed_device_as_its_reason()
    {
        var automation = Make(enabled: true);

        automation.DisableForRemovedDevice(Now, "Device 'Oven plug' was removed.").Should().BeTrue();
        automation.DisableForRemovedDevice(Now.AddMinutes(1), "Device 3f2a was removed.").Should().BeFalse();

        automation.IsEnabled.Should().BeFalse();
        automation.DisabledReason.Should().Be(AutomationDisabledReasons.DeviceRemoved);
        automation.DisabledDetail.Should().Be("Device 'Oven plug' was removed.");
    }

    [Fact]
    public void An_automation_the_operator_turned_off_stays_off_without_a_reason()
    {
        var automation = Make(enabled: false);

        automation.DisableForRemovedDevice(Now).Should().BeFalse();

        automation.DisabledReason.Should().BeNull();
    }

    [Fact]
    public void A_device_model_block_becomes_a_removal_that_the_model_release_cannot_lift()
    {
        var automation = Make(enabled: true);
        automation.DisableForDeviceModel(Now);

        automation.DisableForRemovedDevice(Now.AddMinutes(1)).Should().BeTrue();
        automation.ClearModelDisable();

        automation.IsEnabled.Should().BeFalse();
        automation.ModelDisabledAtUtc.Should().BeNull();
        automation.DisabledReason.Should().Be(AutomationDisabledReasons.DeviceRemoved);
    }

    [Fact]
    public void A_workflow_inputs_disable_keeps_its_own_reason()
    {
        var automation = Make(enabled: true);
        automation.DisableForWorkflowInputs(Now, null);

        automation.DisableForRemovedDevice(Now.AddMinutes(1)).Should().BeFalse();

        automation.DisabledReason.Should().Be(AutomationDisabledReasons.WorkflowInputsChanged);
    }

    [Fact]
    public void Only_a_removal_stop_resumes_after_its_references_are_rewired()
    {
        var stopped = Make(enabled: true);
        stopped.DisableForRemovedDevice(Now, "Device 'Oven plug' was removed.");
        var operatorOff = Make(enabled: false);

        stopped.ResumeAfterDeviceRemoval(Now.AddMinutes(1)).Should().BeTrue();
        operatorOff.ResumeAfterDeviceRemoval(Now.AddMinutes(1)).Should().BeFalse();

        stopped.IsEnabled.Should().BeTrue();
        stopped.DisabledReason.Should().BeNull();
        stopped.DisabledDetail.Should().BeNull();
        operatorOff.IsEnabled.Should().BeFalse();
    }

    [Fact]
    public void A_removal_stop_does_not_resume_while_a_device_model_block_holds_it()
    {
        var automation = Make(enabled: true);
        automation.DisableForRemovedDevice(Now, "Device 'Oven plug' was removed.");
        automation.DisableForDeviceModel(Now.AddMinutes(1));

        automation.ResumeAfterDeviceRemoval(Now.AddMinutes(2)).Should().BeFalse();

        automation.IsEnabled.Should().BeFalse();
        automation.DisabledReason.Should().Be(AutomationDisabledReasons.DeviceRemoved);
    }
}
