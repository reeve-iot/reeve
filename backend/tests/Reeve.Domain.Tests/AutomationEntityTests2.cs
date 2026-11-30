using AwesomeAssertions;
using Reeve.Domain.Entities;

namespace Reeve.Domain.Tests;

public sealed class AutomationEntityTests2
{
    [Fact]
    public void Automation_constructor_rejects_empty_id()
    {
        var action = () => new Automation(Guid.Empty, "Auto", null, Guid.NewGuid(), null, true, false, Guid.NewGuid(), DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("id");
    }

    [Fact]
    public void Automation_constructor_rejects_blank_name()
    {
        var action = () => new Automation(Guid.NewGuid(), "  ", null, Guid.NewGuid(), null, true, false, Guid.NewGuid(), DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("name");
    }

    [Fact]
    public void Automation_constructor_rejects_empty_workflowId()
    {
        var action = () => new Automation(Guid.NewGuid(), "Auto", null, Guid.Empty, null, true, false, Guid.NewGuid(), DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("workflowId");
    }

    [Fact]
    public void Automation_constructor_rejects_empty_createdByUserId()
    {
        var action = () => new Automation(Guid.NewGuid(), "Auto", null, Guid.NewGuid(), null, true, false, Guid.Empty, DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("createdByUserId");
    }

    [Fact]
    public void Automation_SetEnabled_toggles_state()
    {
        var now = DateTimeOffset.UtcNow;
        var automation = new Automation(Guid.NewGuid(), "Auto", null, Guid.NewGuid(), null, true, false, Guid.NewGuid(), now);
        var updateTime = now.AddMinutes(1);

        automation.SetEnabled(false, updateTime);

        automation.IsEnabled.Should().BeFalse();
        automation.UpdatedAtUtc.Should().Be(updateTime);
    }

    [Fact]
    public void Automation_SetDebugMode_toggles_state()
    {
        var now = DateTimeOffset.UtcNow;
        var automation = new Automation(Guid.NewGuid(), "Auto", null, Guid.NewGuid(), null, true, false, Guid.NewGuid(), now);
        var updateTime = now.AddMinutes(1);

        automation.SetDebugMode(true, updateTime);

        automation.IsDebugMode.Should().BeTrue();
        automation.UpdatedAtUtc.Should().Be(updateTime);
    }

    [Fact]
    public void Automation_Update_rejects_empty_workflowId()
    {
        var automation = new Automation(Guid.NewGuid(), "Auto", null, Guid.NewGuid(), null, true, false, Guid.NewGuid(), DateTimeOffset.UtcNow);

        var action = () => automation.Update("Auto", null, Guid.Empty, null, DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("workflowId");
    }

    [Fact]
    public void AutomationTrigger_constructor_rejects_empty_id()
    {
        var action = () => new AutomationTrigger(Guid.Empty, Guid.NewGuid(), "state-change", "{}", true, DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("id");
    }

    [Fact]
    public void AutomationTrigger_constructor_rejects_empty_automationId()
    {
        var action = () => new AutomationTrigger(Guid.NewGuid(), Guid.Empty, "state-change", "{}", true, DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("automationId");
    }

    [Fact]
    public void AutomationTrigger_constructor_rejects_blank_triggerTypeId()
    {
        var action = () => new AutomationTrigger(Guid.NewGuid(), Guid.NewGuid(), "  ", "{}", true, DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("triggerTypeId");
    }

    [Fact]
    public void AutomationTrigger_constructor_rejects_null_configurationJson()
    {
        var action = () => new AutomationTrigger(Guid.NewGuid(), Guid.NewGuid(), "state-change", null!, true, DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentNullException>().WithParameterName("configurationJson");
    }

    [Fact]
    public void AutomationTrigger_Update_changes_fields()
    {
        var trigger = new AutomationTrigger(Guid.NewGuid(), Guid.NewGuid(), "state-change", "{}", true, DateTimeOffset.UtcNow);

        trigger.Update(" schedule ", "{\"cron\":\"0 * * * *\"}");

        trigger.TriggerTypeId.Should().Be("schedule");
        trigger.ConfigurationJson.Should().Be("{\"cron\":\"0 * * * *\"}");
    }

    [Fact]
    public void AutomationTrigger_Update_rejects_null_configurationJson()
    {
        var trigger = new AutomationTrigger(Guid.NewGuid(), Guid.NewGuid(), "state-change", "{}", true, DateTimeOffset.UtcNow);

        var action = () => trigger.Update("state-change", null!);

        action.Should().Throw<ArgumentNullException>().WithParameterName("configurationJson");
    }

    [Fact]
    public void AutomationTrigger_SetEnabled_toggles_state()
    {
        var trigger = new AutomationTrigger(Guid.NewGuid(), Guid.NewGuid(), "state-change", "{}", true, DateTimeOffset.UtcNow);

        trigger.SetEnabled(false);

        trigger.IsEnabled.Should().BeFalse();
    }
}
