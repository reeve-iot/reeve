using AwesomeAssertions;
using Reeve.Domain.Entities;

namespace Reeve.Domain.Tests;

public sealed class AutomationEntityTests
{
    [Fact]
    public void Automation_constructor_initializes_and_normalizes_properties()
    {
        var id = Guid.NewGuid();
        var workflowId = Guid.NewGuid();
        var creatorId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var inputParams = "{\"key\": \"value\"}";
        var automation = new Automation(id, "  My Automation  ", "  My Description  ", workflowId, "  " + inputParams + "  ", true, false, creatorId, now, null);

        automation.Id.Should().Be(id);
        automation.Name.Should().Be("My Automation");
        automation.Description.Should().Be("My Description");
        automation.FolderId.Should().BeNull();
        automation.WorkflowId.Should().Be(workflowId);
        automation.InputParametersJson.Should().Be(inputParams);
        automation.IsEnabled.Should().BeTrue();
        automation.IsDebugMode.Should().BeFalse();
        automation.CreatedByUserId.Should().Be(creatorId);
        automation.CreatedAtUtc.Should().Be(now);
        automation.UpdatedAtUtc.Should().Be(now);
    }

    [Fact]
    public void Automation_Update_updates_and_normalizes_properties()
    {
        var automation = new Automation(Guid.NewGuid(), "Old", null, Guid.NewGuid(), null, true, false, Guid.NewGuid(), DateTimeOffset.UtcNow, null);
        var newWorkflowId = Guid.NewGuid();
        var updateTime = DateTimeOffset.UtcNow.AddMinutes(1);
        var newInputParams = "{\"new\": \"params\"}";

        automation.Update("  New  ", "  Desc  ", newWorkflowId, "  " + newInputParams + "  ", updateTime, null);

        automation.Name.Should().Be("New");
        automation.Description.Should().Be("Desc");
        automation.FolderId.Should().BeNull();
        automation.WorkflowId.Should().Be(newWorkflowId);
        automation.InputParametersJson.Should().Be(newInputParams);
        automation.UpdatedAtUtc.Should().Be(updateTime);
    }

    [Fact]
    public void AutomationTrigger_constructor_initializes_and_normalizes_properties()
    {
        var id = Guid.NewGuid();
        var automationId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var trigger = new AutomationTrigger(id, automationId, "  cron  ", "{}", true, now);

        trigger.Id.Should().Be(id);
        trigger.AutomationId.Should().Be(automationId);
        trigger.TriggerTypeId.Should().Be("cron");
        trigger.ConfigurationJson.Should().Be("{}");
        trigger.IsEnabled.Should().BeTrue();
        trigger.CreatedAtUtc.Should().Be(now);
    }
}
