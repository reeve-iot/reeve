using AwesomeAssertions;
using Reeve.Domain.Entities;

namespace Reeve.Domain.Tests;

public sealed class AutomationDisableReasonTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 8, 12, 0, 0, TimeSpan.Zero);

    private static Automation Make(bool enabled) =>
        new(Guid.NewGuid(), "Porch", null, Guid.NewGuid(), null, enabled, false, Guid.NewGuid(), Now);

    [Fact]
    public void Disabling_an_enabled_automation_for_the_device_model_reports_it_and_records_the_reason()
    {
        var automation = Make(enabled: true);

        automation.DisableForDeviceModel(Now).Should().BeTrue();

        automation.IsEnabled.Should().BeFalse();
        automation.DisabledReason.Should().Be(AutomationDisabledReasons.DeviceModel);
    }

    [Fact]
    public void An_automation_already_off_is_not_reported_and_gets_no_reason()
    {
        var automation = Make(enabled: false);

        automation.DisableForDeviceModel(Now).Should().BeFalse();

        automation.DisabledReason.Should().BeNull();
    }

    [Fact]
    public void A_second_disable_for_the_device_model_is_not_reported_again()
    {
        var automation = Make(enabled: true);
        automation.DisableForDeviceModel(Now);

        automation.DisableForDeviceModel(Now.AddMinutes(1)).Should().BeFalse();
    }

    [Fact]
    public void The_inputs_reason_survives_a_later_device_model_block_and_its_release()
    {
        var automation = Make(enabled: true);
        automation.DisableForWorkflowInputs(Now, null);

        automation.DisableForDeviceModel(Now.AddMinutes(1)).Should().BeFalse();
        automation.ClearModelDisable();

        automation.DisabledReason.Should().Be(AutomationDisabledReasons.WorkflowInputsChanged);
    }

    [Fact]
    public void Enabling_clears_the_reason()
    {
        var automation = Make(enabled: true);
        automation.DisableForDeviceModel(Now);

        automation.SetEnabled(true, Now.AddMinutes(1));

        automation.DisabledReason.Should().BeNull();
    }

    [Fact]
    public void The_inputs_baseline_outlives_an_edit_that_leaves_the_inputs_alone_and_ends_with_a_rewrite_or_enable()
    {
        var workflowId = Guid.NewGuid();
        var automation = new Automation(Guid.NewGuid(), "Porch", null, workflowId, "{\"Delay\":5}", true, false, Guid.NewGuid(), Now);
        automation.DisableForWorkflowInputs(Now, "[{\"name\":\"Delay\"}]");

        automation.Update("Porch renamed", null, workflowId, "{\"Delay\":5}", Now.AddMinutes(1));
        automation.InputsBaselineJson.Should().NotBeNull();

        automation.Update("Porch renamed", null, workflowId, "{\"Delay\":\"5\"}", Now.AddMinutes(2));
        automation.InputsBaselineJson.Should().BeNull();

        automation.DisableForWorkflowInputs(Now.AddMinutes(3), "[]");
        automation.SetEnabled(true, Now.AddMinutes(4));
        automation.InputsBaselineJson.Should().BeNull();
    }

    [Fact]
    public void The_cause_of_a_device_model_disable_lives_exactly_as_long_as_its_reason()
    {
        var automation = Make(enabled: true);
        automation.DisableForDeviceModel(Now, "Channel 3 of device 'Hallway' is no longer declared.");
        automation.DisabledDetail.Should().Be("Channel 3 of device 'Hallway' is no longer declared.");

        automation.RefreshModelDisableDetail("Capability 'light.dim' of device 'Porch' is no longer declared.");
        automation.DisabledDetail.Should().Contain("Porch");

        automation.ClearModelDisable();
        automation.DisabledReason.Should().BeNull();
        automation.DisabledDetail.Should().BeNull();
    }

    [Fact]
    public void Enabling_or_resuming_drops_the_cause_with_the_reason()
    {
        var enabled = Make(enabled: true);
        enabled.DisableForDeviceModel(Now, "cause");
        enabled.SetEnabled(true, Now.AddMinutes(1));
        enabled.DisabledDetail.Should().BeNull();

        var resumed = Make(enabled: true);
        resumed.DisableForDeviceModel(Now, "cause");
        resumed.ResumeAfterModelDisable(Now.AddMinutes(1));
        resumed.DisabledDetail.Should().BeNull();
    }

    [Fact]
    public void A_cause_never_leaks_onto_a_disable_that_has_another_reason()
    {
        var automation = Make(enabled: true);
        automation.DisableForWorkflowInputs(Now, null, "'Room' was removed.");

        automation.DisableForDeviceModel(Now.AddMinutes(1), "Channel 3 of device 'Hallway' is no longer declared.");
        automation.RefreshModelDisableDetail("another cause");

        (automation.DisabledReason, automation.DisabledDetail).Should().Be((AutomationDisabledReasons.WorkflowInputsChanged, "'Room' was removed."));
    }

    [Fact]
    public void A_cause_longer_than_the_column_is_cut_instead_of_making_the_disable_unsavable()
    {
        var automation = Make(enabled: true);

        automation.DisableForDeviceModel(Now, new string('x', 5000));

        automation.DisabledDetail!.Length.Should().BeLessThanOrEqualTo(1024);
    }

    [Fact]
    public void A_cause_cut_at_the_column_never_leaves_half_a_surrogate_pair()
    {
        var automation = Make(enabled: true);

        automation.DisableForDeviceModel(Now, new string('x', 1022) + "\U0001F4A1" + new string('y', 50));

        var stored = automation.DisabledDetail!;
        stored.Length.Should().BeLessThanOrEqualTo(1024);
        char.IsHighSurrogate(stored[^2]).Should().BeFalse();
        stored.Should().EndWith("…");
    }

    [Theory]
    [InlineData(AutomationDisabledReasons.DeviceModel, "Channel 3 of device 'Hallway' is no longer declared.", "Channel 3 of device 'Hallway' is no longer declared")]
    [InlineData(AutomationDisabledReasons.DeviceModel, null, "a device it uses changed")]
    [InlineData(AutomationDisabledReasons.DeviceModel, "  ", "a device it uses changed")]
    [InlineData(AutomationDisabledReasons.WorkflowInputsChanged, "'Room' was removed.", "'Room' was removed")]
    [InlineData(AutomationDisabledReasons.WorkflowInputsChanged, null, "its workflow's inputs changed")]
    public void The_alert_sentence_names_the_recorded_cause_and_falls_back_to_the_generic_sentence_without_one(string reason, string? detail, string sentence)
    {
        AutomationDisabledReasons.Explain(reason, detail).Should().Be(sentence);
    }
}
