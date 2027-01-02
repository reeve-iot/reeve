using Microsoft.EntityFrameworkCore;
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
using ReeveWorkflow.Core.Model;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class AutomationServicesTests
{
    private readonly ISystemClock _clock = Substitute.For<ISystemClock>();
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
        var service = new WorkflowService(db, db.WorkflowStore(), WorkflowContextForTests.EditorFor(db, _blockRegistry), WorkflowContextForTests.CatalogOver(db, _blockRegistry), _clock, _blockRegistry, auditWriter, WorkflowContextForTests.SettlementsFor(db), new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(_blockRegistry, null), DeploymentCapabilities.All, WorkflowContextForTests.CompanionsFor(db), WorkflowContextForTests.NamesFor(db));
        var request = new CreateWorkflowRequest("Test WF", "Desc", SeededWorkflow.StartOnly, null, null);

        var response = (await service.CreateWorkflowAsync(userId, request)).Workflow;

        response.Name.Should().Be("Test WF");
        db.WorkflowStore().Workflows.Should().ContainSingle(w => w.Id == response.Id);
    }

    [Fact]
    public async Task UpdateWorkflowAsync_holds_dependent_automations_a_new_required_parameter_breaks()
    {
        var db = TestDbContextFactory.Create(nameof(UpdateWorkflowAsync_holds_dependent_automations_a_new_required_parameter_breaks));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var auditWriter = Substitute.For<IAuditWriter>();
        var service = new WorkflowService(db, db.WorkflowStore(), WorkflowContextForTests.EditorFor(db, _blockRegistry), WorkflowContextForTests.CatalogOver(db, _blockRegistry), _clock, _blockRegistry, auditWriter, WorkflowContextForTests.SettlementsFor(db), new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(_blockRegistry, null), DeploymentCapabilities.All, WorkflowContextForTests.CompanionsFor(db), WorkflowContextForTests.NamesFor(db));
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

        var stored = await db.Automations.AsNoTracking().Include(item => item.Holds).SingleAsync(item => item.Id == automation.Id);
        stored.IsEnabled.Should().BeTrue("only a person changes the switch");
        AutomationRun.RunsNow(stored).Should().BeFalse();
        stored.Holds.Select(hold => hold.Reason).Should().Equal(AutomationDisabledReasons.WorkflowInputsChanged);
    }

    [Fact]
    public async Task CreateAutomationAsync_persists_automation_with_triggers()
    {
        var db = TestDbContextFactory.Create(nameof(CreateAutomationAsync_persists_automation_with_triggers));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);

        var service = new AutomationService(db, NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.HomeConfig>>(), WorkflowContextForTests.SharingStoreWith(db), _clock, TestTriggerConfigProtector.Instance, new TriggerStateConditionRegistry([new StateChangeStateCondition(ScopeFactoryForTests.Handing(db))]), findings: new Reeve.Infrastructure.Devices.ModelFindings.ObjectFindings(db, Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>()), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), auditWriter: NSubstitute.Substitute.For<Reeve.Application.Auditing.IAuditWriter>(), machineRuns: NSubstitute.Substitute.For<ReeveWorkflow.Core.Hosting.IMachineRunStore>(), held: StoredViews.HeldObjects(db, WorkflowContextForTests.SharingStoreWith(db)));
        var workflowId = Guid.NewGuid();
        await db.SeedWorkflowAsync(SeededWorkflow.New(workflowId, "WF", null, "{}", null, null, true, userId, DateTimeOffset.UtcNow, null));

        var request = new CreateAutomationRequest("Auto", "Desc", workflowId, null, new[] {
            new CreateAutomationTriggerRequest("Cron", """{"cronExpression":"0 12 * * *"}""")
        });

        var response = await service.CreateAutomationAsync(userId, request);

        response.Name.Should().Be("Auto");
        response.Triggers.Should().HaveCount(1);
        db.Automations.Should().ContainSingle(a => a.Id == response.Id);
        db.AutomationTriggers.Should().ContainSingle(t => t.AutomationId == response.Id);
    }
}
