using AwesomeAssertions;
using Reeve.Infrastructure.Automations.Reconciling;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations.Reconciling;

public sealed class AutomationStateTests
{
    private static AutomationRow Automation(bool enabled = true, string? inputs = null, bool debug = false, Guid? creator = null) =>
        new(Guid.NewGuid(), enabled, Guid.NewGuid(), inputs, debug, creator ?? Guid.NewGuid());

    private static TriggerRow Trigger(AutomationRow automation, bool enabled = true, string type = "Pulse") =>
        new(Guid.NewGuid(), automation.Id, type, "{}", enabled);

    [Fact]
    public void Enabled_triggers_are_those_enabled_on_an_enabled_automation()
    {
        var on = Automation();
        var off = Automation(enabled: false);
        var armed = Trigger(on);
        var disabledTrigger = Trigger(on, enabled: false);
        var ofDisabledAutomation = Trigger(off);

        var state = AutomationState.Build([on, off], [armed, disabledTrigger, ofDisabledAutomation]);

        state.EnabledTriggers.Select(row => row.Id).Should().Equal(armed.Id);
        state.Automations.Should().ContainKeys(on.Id, off.Id);
        state.Automations[on.Id].Triggers.Should().HaveCount(2);
    }

    [Fact]
    public void A_trigger_row_carries_its_automations_run_parameters_and_creator()
    {
        var creator = Guid.NewGuid();
        var automation = Automation(inputs: "{\"Room\":\"porch\"}", debug: true, creator: creator);
        var trigger = Trigger(automation, type: "Beat");

        var row = AutomationState.Build([automation], [trigger]).EnabledTriggers.Should().ContainSingle().Subject;

        row.AutomationId.Should().Be(automation.Id);
        row.TriggerTypeId.Should().Be("Beat");
        row.CreatedByUserId.Should().Be(creator);
        row.RunParameters.Should().Be(new Reeve.Infrastructure.Automations.AutomationRunParameters(
            automation.WorkflowId, "{\"Room\":\"porch\"}", true));
    }
}
