using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Automations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.IntegrationTests.WorkflowPersistence;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowExecutionLogDanglingReferenceTests
{
    private readonly ISystemClock clock = Substitute.For<ISystemClock>();
    private readonly TriggerPluginRegistry triggerRegistry = new([], []);
    private readonly WorkflowBlockRegistry blockRegistry = new([], [], true);

    private WorkflowService CreateService(ReeveDbContext db) => new(
        db, db.WorkflowStore(), WorkflowContextForTests.EditorFor(db, blockRegistry, clock),
        WorkflowContextForTests.CatalogOver(db, blockRegistry), clock, blockRegistry, triggerRegistry,
        Substitute.For<IAuditWriter>(),
        Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelRevalidator>(), NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(blockRegistry, null), NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(), Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All);

    [Fact]
    public async Task An_execution_survives_the_automation_and_trigger_that_started_it_and_still_reads_back()
    {
        var now = DateTimeOffset.UtcNow;
        clock.UtcNow.Returns(now);
        var db = TestDbContextFactory.Create(nameof(An_execution_survives_the_automation_and_trigger_that_started_it_and_still_reads_back));
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "WF", null, "{}", null, null, true, userId, now, null);
        await db.SeedWorkflowAsync(workflow);

        var automation = new Automation(Guid.NewGuid(), "Auto", null, workflow.Id, null, true, false, userId, now);
        var trigger = new AutomationTrigger(Guid.NewGuid(), automation.Id, "manual", "{}", true, now);
        db.Automations.Add(automation);
        db.AutomationTriggers.Add(trigger);
        await db.SaveChangesAsync();

        var execution = new WorkflowExecutionLog(
            Guid.NewGuid(), automation.Id, workflow.Id, workflow.CurrentVersionId!.Value,
            trigger.Id, WorkflowExecutionStatus.Running, now);
        execution.Complete(WorkflowExecutionStatus.Succeeded, now.AddSeconds(1), null, null);
        db.WorkflowStore().WorkflowExecutionLogs.Add(execution);
        await db.SaveBothAsync();

        db.AutomationTriggers.Remove(trigger);
        db.Automations.Remove(automation);
        await db.SaveChangesAsync();

        var detail = await CreateService(db).GetExecutionAsync(userId, workflow.Id, execution.Id);

        detail.Id.Should().Be(execution.Id);
        detail.AutomationId.Should().Be(automation.Id, "the reader copies the id out and never resolves it");
        detail.TriggerId.Should().Be(trigger.Id);
        (await db.WorkflowStore().WorkflowExecutionLogs.AsNoTracking().CountAsync(e => e.Id == execution.Id))
            .Should().Be(1, "no cascade may take the history with the automation");
    }
}
