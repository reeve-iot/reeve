using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class AutomationRepairableTests
{
    [Fact]
    public void An_enabled_automation_is_never_repairable()
    {
        AutomationService.IsRepairable(true, AutomationDisabledReasons.DeviceModel, 0, true).Should().BeFalse();
    }

    [Fact]
    public void An_automation_disabled_by_the_operator_has_no_reason_to_repair()
    {
        AutomationService.IsRepairable(false, null, 0, true).Should().BeFalse();
    }

    [Fact]
    public void A_device_model_disable_is_repairable_once_no_error_remains()
    {
        AutomationService.IsRepairable(false, AutomationDisabledReasons.DeviceModel, 2, true).Should().BeFalse();
        AutomationService.IsRepairable(false, AutomationDisabledReasons.DeviceModel, 0, true).Should().BeTrue();
    }

    [Fact]
    public void An_inputs_disable_is_repairable_only_when_the_stored_inputs_fit_again_and_nothing_else_blocks_it()
    {
        AutomationService.IsRepairable(false, AutomationDisabledReasons.WorkflowInputsChanged, 0, false).Should().BeFalse();
        AutomationService.IsRepairable(false, AutomationDisabledReasons.WorkflowInputsChanged, 1, true).Should().BeFalse();
        AutomationService.IsRepairable(false, AutomationDisabledReasons.WorkflowInputsChanged, 0, true).Should().BeTrue();
    }

    [Fact]
    public void A_removed_device_stop_is_repairable_only_once_every_device_it_names_exists()
    {
        AutomationService.IsRepairable(false, AutomationDisabledReasons.DeviceRemoved, 0, true, devicesMissing: true).Should().BeFalse();
        AutomationService.IsRepairable(false, AutomationDisabledReasons.DeviceRemoved, 0, true, devicesMissing: false).Should().BeTrue();
    }
}
