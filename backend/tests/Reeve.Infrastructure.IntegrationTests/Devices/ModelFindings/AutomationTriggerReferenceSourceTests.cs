using System.Text.Json;
using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelFindings;

namespace Reeve.Infrastructure.IntegrationTests.Devices.ModelFindings;

[Collection("InfrastructureIntegration")]
public sealed class AutomationTriggerReferenceSourceTests
{
    [Fact]
    public async Task Jsonb_device_filter_finds_disabled_automation_triggers()
    {
        var dbName = $"{nameof(Jsonb_device_filter_finds_disabled_automation_triggers)}-{Guid.NewGuid():N}";
        await using var db = await TestDbContextFactory.CreateAsync(dbName);
        var deviceId = Guid.NewGuid();
        var creatorId = Guid.NewGuid();
        await db.SeedUserAsync(creatorId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Automation workflow", null, "{}", null, null, true, creatorId, DateTimeOffset.UtcNow);
        await db.SeedWorkflowAsync(workflow);
        var automation = new Automation(Guid.NewGuid(), "Disabled", null, workflow.Id, null, false, false, creatorId, DateTimeOffset.UtcNow);
        db.Automations.Add(automation);
        db.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), automation.Id, "StateChange",
            JsonSerializer.Serialize(new { deviceId, canonicalCapabilityKey = "light.isOn" }), false, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();

        var references = await new AutomationTriggerReferenceSource(db).ReadForDeviceAsync(deviceId, CancellationToken.None);

        references.Should().ContainSingle(reference => reference.ObjectId == automation.Id && reference.CapabilityKey == "light.isOn");
    }

    [Fact]
    public async Task Trigger_source_bounds_the_reference_it_returns()
    {
        var dbName = $"{nameof(Trigger_source_bounds_the_reference_it_returns)}-{Guid.NewGuid():N}";
        await using var db = await TestDbContextFactory.CreateAsync(dbName);
        var deviceId = Guid.NewGuid();
        var creatorId = Guid.NewGuid();
        await db.SeedUserAsync(creatorId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Automation workflow", null, "{}", null, null, true, creatorId, DateTimeOffset.UtcNow);
        await db.SeedWorkflowAsync(workflow);
        var automation = new Automation(Guid.NewGuid(), "Long key", null, workflow.Id, null, false, false, creatorId, DateTimeOffset.UtcNow);
        var trigger = new AutomationTrigger(Guid.NewGuid(), automation.Id, "StateChange",
            JsonSerializer.Serialize(new { deviceId, canonicalCapabilityKey = new string('k', 300) }), false, DateTimeOffset.UtcNow);
        db.Automations.Add(automation);
        db.AutomationTriggers.Add(trigger);
        await db.SaveChangesAsync();

        var references = await new AutomationTriggerReferenceSource(db).ReadForObjectsAsync([automation.Id], CancellationToken.None);

        references.Should().ContainSingle();
        references[0].Reference.Should().HaveLength(256);
        references[0].Reference.Should().NotBe($"trigger:{trigger.Id}:{new string('k', 300)}");
    }
}
