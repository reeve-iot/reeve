#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Reeve.Infrastructure.Configuration.Managed;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Automations;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Core.Model;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class AutomationServicesTests
{
    private readonly ISystemClock _clock = Substitute.For<ISystemClock>();
    private readonly TriggerPluginRegistry _triggerRegistry = new([], []);
    private readonly WorkflowBlockRegistry _blockRegistry = new([], [], true);

    public AutomationServicesTests()
    {
        _clock.UtcNow.Returns(DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task CreateWorkflowAsync_persists_workflow()
    {
        var db = TestDbContextFactory.Create(nameof(CreateWorkflowAsync_persists_workflow));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var auditWriter = Substitute.For<IAuditWriter>();
        var service = new WorkflowService(db, db.WorkflowStore(), WorkflowContextForTests.EditorFor(db, _blockRegistry), WorkflowContextForTests.CatalogOver(db, _blockRegistry), _clock, _blockRegistry, _triggerRegistry, auditWriter, modelRevalidator: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelRevalidator>(), NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(_blockRegistry, null), NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(), DeploymentCapabilities.All);
        var request = new CreateWorkflowRequest("Test WF", "Desc", SeededWorkflow.StartOnly, null, null);

        var response = (await service.CreateWorkflowAsync(userId, request)).Workflow;

        response.Name.Should().Be("Test WF");
        db.WorkflowStore().Workflows.Should().ContainSingle(w => w.Id == response.Id);
    }

    [Fact]
    public async Task UpdateWorkflowAsync_disables_dependent_automations_a_new_required_parameter_breaks()
    {
        var db = TestDbContextFactory.Create(nameof(UpdateWorkflowAsync_disables_dependent_automations_a_new_required_parameter_breaks));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var auditWriter = Substitute.For<IAuditWriter>();
        var service = new WorkflowService(db, db.WorkflowStore(), WorkflowContextForTests.EditorFor(db, _blockRegistry), WorkflowContextForTests.CatalogOver(db, _blockRegistry), _clock, _blockRegistry, _triggerRegistry, auditWriter, modelRevalidator: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelRevalidator>(), NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(_blockRegistry, null), NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(), DeploymentCapabilities.All);
        var now = DateTimeOffset.UtcNow;
        _clock.UtcNow.Returns(now);

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "WF", null, SeededWorkflow.StartOnly, null, null, true, userId, now, null);
        await db.SeedWorkflowAsync(workflow);

        var automation = new Automation(Guid.NewGuid(), "Auto", null, workflow.Id, null, true, false, userId, now, null);
        db.Automations.Add(automation);
        await db.SaveChangesAsync();

        var request = new UpdateWorkflowRequest("New Name", null, SeededWorkflow.StartOnly,
            "[{\"name\":\"in\",\"displayName\":\"In\",\"type\":\"String\",\"isRequired\":true}]", null);

        var (response, cascade, _, _, _, _) = await service.UpdateWorkflowAsync(userId, workflow.Id, request);

        response.Name.Should().Be("New Name");
        cascade.Should().NotBeNull();
        cascade!.HasErrors.Should().BeTrue();
        cascade.DisabledAutomations.Should().ContainSingle(a => a.AutomationId == automation.Id);

        var updatedAuto = await db.Automations.FindAsync(automation.Id);
        updatedAuto!.IsEnabled.Should().BeFalse();
    }

    [Fact]
    public async Task CreateAutomationAsync_persists_automation_with_triggers()
    {
        var db = TestDbContextFactory.Create(nameof(CreateAutomationAsync_persists_automation_with_triggers));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);

        var triggerFactory = Substitute.For<ITriggerPluginFactory>();
        triggerFactory.TriggerTypeId.Returns("test-trigger");
        var registry = new TriggerPluginRegistry([triggerFactory], []);

        var service = new AutomationService(db, WorkflowContextForTests.SharingStoreWith(db), _clock, registry, TestTriggerConfigProtector.For(registry), new TriggerStateConditionRegistry([new StateChangeStateCondition(ScopeFactoryForTests.Handing(db))]), modelRevalidator: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelRevalidator>(), NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), auditWriter: NSubstitute.Substitute.For<Reeve.Application.Auditing.IAuditWriter>(), machineRuns: NSubstitute.Substitute.For<ReeveWorkflow.Core.Hosting.IMachineRunStore>());
        var workflowId = Guid.NewGuid();
        await db.SeedWorkflowAsync(SeededWorkflow.New(workflowId, "WF", null, "{}", null, null, true, userId, DateTimeOffset.UtcNow, null));

        var request = new CreateAutomationRequest("Auto", "Desc", workflowId, null, new[] {
            new CreateAutomationTriggerRequest("test-trigger", "{}")
        });

        var response = await service.CreateAutomationAsync(userId, request);

        response.Name.Should().Be("Auto");
        response.Triggers.Should().HaveCount(1);
        db.Automations.Should().ContainSingle(a => a.Id == response.Id);
        db.AutomationTriggers.Should().ContainSingle(t => t.AutomationId == response.Id);
    }
}
