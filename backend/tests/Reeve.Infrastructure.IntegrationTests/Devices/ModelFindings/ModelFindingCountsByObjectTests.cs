using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelFindings;

namespace Reeve.Infrastructure.IntegrationTests.Devices.ModelFindings;

[Collection("InfrastructureIntegration")]
public sealed class ModelFindingCountsByObjectTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Open_errors_and_warnings_are_counted_apart_for_an_automation_its_workflow_and_a_scene()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Open_errors_and_warnings_are_counted_apart_for_an_automation_its_workflow_and_a_scene)}-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        var pluginId = Guid.NewGuid();
        db.SeedPluginInstance(pluginId);
        var device = new LogicalDevice(Guid.NewGuid(), "Light", "Test", null, new DeviceSource(pluginId, "source-a", "Light", "test", Now), Now);
        db.LogicalDevices.Add(device);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Counts", null, "{}", null, null, true, userId, Now, null);
        await db.SeedWorkflowAsync(workflow);
        var automation = new Automation(Guid.NewGuid(), "Counted", null, workflow.Id, null, true, false, userId, Now);
        var clean = new Automation(Guid.NewGuid(), "Clean", null, workflow.Id, null, true, false, userId, Now);
        db.Automations.AddRange(automation, clean);
        var sceneId = Guid.NewGuid();
        db.Scenes.Add(new Scene(sceneId, "Counted scene", null, null, null, true, userId, Now, false));
        await db.SaveChangesAsync();

        DeviceModelFinding Finding(string type, Guid id, string reference, FindingSeverity severity) =>
            new(Guid.NewGuid(), device.Id, type, id, reference, "device.channel.missing", "m", severity, null, Now);
        var cleared = Finding("automation", automation.Id, "trigger:cleared", FindingSeverity.Error);
        cleared.Clear(Now);
        db.DeviceModelFindings.AddRange(
            Finding("automation", automation.Id, "trigger:a", FindingSeverity.Error),
            Finding("automation", automation.Id, "trigger:b", FindingSeverity.Warning),
            Finding("workflow", workflow.Id, "node:n1:target", FindingSeverity.Warning),
            cleared,
            Finding("scene", sceneId, "action:a", FindingSeverity.Warning),
            Finding("scene", sceneId, "action:b", FindingSeverity.Warning),
            Finding("scene", sceneId, "action:c", FindingSeverity.Error));
        await db.SaveChangesAsync();
        var query = new EfDeviceModelFindingQuery(db, db.WorkflowStore());
        var automations = new[] { automation.Id, clean.Id };

        var errors = await query.CountOpenErrorsByObjectAsync("automation", automations, CancellationToken.None);
        var warnings = await query.CountOpenWarningsByObjectAsync("automation", automations, CancellationToken.None);

        errors.GetValueOrDefault(automation.Id).Should().Be(1);
        warnings.GetValueOrDefault(automation.Id).Should().Be(2, "the workflow's open warning counts for the automation that runs it");
        errors.GetValueOrDefault(clean.Id).Should().Be(0);
        warnings.GetValueOrDefault(clean.Id).Should().Be(1, "the shared workflow's warning reaches every automation on it");
        (await query.CountOpenErrorsByObjectAsync("scene", [sceneId], CancellationToken.None)).GetValueOrDefault(sceneId).Should().Be(1);
        (await query.CountOpenWarningsByObjectAsync("scene", [sceneId], CancellationToken.None)).GetValueOrDefault(sceneId).Should().Be(2);
    }
}
