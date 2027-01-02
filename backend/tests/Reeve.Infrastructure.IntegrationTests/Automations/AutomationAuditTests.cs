using Reeve.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class AutomationAuditTests
{
    private const string Secret = "s3cr3t-value-that-must-not-be-audited";
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
    private readonly List<AuditEntry> _entries = [];

    private AutomationService CreateService(ReeveDbContext db, IObjectFindings? findings = null)
    {
        var auditWriter = Substitute.For<IAuditWriter>();
        auditWriter.WriteAsync(Arg.Do<AuditEntry>(_entries.Add), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        return new AutomationService(
            db,
            NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.HomeConfig>>(), WorkflowContextForTests.SharingStoreWith(db), _clock, TestTriggerConfigProtector.Instance,
            new TriggerStateConditionRegistry([]), findings ?? new Reeve.Infrastructure.Devices.ModelFindings.ObjectFindings(db, Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>()), Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(),
            auditWriter, NSubstitute.Substitute.For<ReeveWorkflow.Core.Hosting.IMachineRunStore>(), held: StoredViews.HeldObjects(db, WorkflowContextForTests.SharingStoreWith(db)));
    }

    private async Task<(Guid UserId, Guid WorkflowId)> SeedOwnerAsync(ReeveDbContext db)
    {
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "WF", null, "{}", null, null, true, userId, _clock.UtcNow, null);
        await db.SeedWorkflowAsync(workflow);
        return (userId, workflow.Id);
    }

    private static string WebhookConfig(string webhookId) => $$"""{"webhookId":"{{webhookId}}","secret":"{{Secret}}"}""";

    private void AssertNoSecretAudited() =>
        JsonSerializer.Serialize(_entries.Select(e => e.Metadata)).Should().NotContain(Secret);

    [Fact]
    public async Task Creating_an_automation_with_a_webhook_trigger_audits_both_and_never_the_secret()
    {
        var db = TestDbContextFactory.Create(nameof(Creating_an_automation_with_a_webhook_trigger_audits_both_and_never_the_secret));
        var (userId, workflowId) = await SeedOwnerAsync(db);

        var created = await CreateService(db).CreateAutomationAsync(userId, new CreateAutomationRequest(
            "Auto", null, workflowId, null, [new CreateAutomationTriggerRequest("Webhook", WebhookConfig("wh-create"))]));

        _entries.Should().Contain(e => e.Action == "automation.created" && e.EntityType == "Automation"
                                       && e.EntityId == created.Id && e.ActorUserId == userId);
        _entries.Should().ContainSingle(e => e.Action == "automation.trigger.added" && e.EntityType == "AutomationTrigger");
        AssertNoSecretAudited();
    }

    [Fact]
    public async Task Updating_enabling_and_deleting_an_automation_are_audited()
    {
        var db = TestDbContextFactory.Create(nameof(Updating_enabling_and_deleting_an_automation_are_audited));
        var (userId, workflowId) = await SeedOwnerAsync(db);
        var service = CreateService(db);
        var automation = await service.CreateAutomationAsync(userId, new CreateAutomationRequest("Auto", null, workflowId, null, null));
        _entries.Clear();

        await service.UpdateAutomationAsync(userId, automation.Id, new UpdateAutomationRequest("Renamed", null, workflowId, null));
        await service.SetEnabledAsync(userId, automation.Id, false);
        await service.SetEnabledAsync(userId, automation.Id, true);
        await service.DeleteAutomationAsync(userId, automation.Id);

        _entries.Select(e => e.Action).Should().Equal(
            "automation.updated", "automation.enabled_changed", "automation.enabled_changed", "automation.deleted");
        _entries.Should().OnlyContain(e => e.EntityId == automation.Id && e.ActorUserId == userId);
        JsonSerializer.Serialize(_entries[1].Metadata).Should().Contain("false");
    }

    [Fact]
    public async Task Adding_changing_and_removing_a_webhook_trigger_is_audited_without_the_secret()
    {
        var db = TestDbContextFactory.Create(nameof(Adding_changing_and_removing_a_webhook_trigger_is_audited_without_the_secret));
        var (userId, workflowId) = await SeedOwnerAsync(db);
        var service = CreateService(db);
        var automation = await service.CreateAutomationAsync(userId, new CreateAutomationRequest("Auto", null, workflowId, null, null));
        _entries.Clear();

        var trigger = await service.AddTriggerAsync(userId, automation.Id, new CreateAutomationTriggerRequest("Webhook", WebhookConfig("wh-trigger")));
        await service.UpdateTriggerAsync(userId, automation.Id, trigger.Id, new UpdateAutomationTriggerRequest("Webhook", WebhookConfig("wh-trigger-2")));
        await service.DeleteTriggerAsync(userId, automation.Id, trigger.Id);

        _entries.Select(e => e.Action).Should().Equal("automation.trigger.added", "automation.trigger.updated", "automation.trigger.removed");
        _entries.Should().OnlyContain(e => e.EntityType == "AutomationTrigger" && e.EntityId == trigger.Id && e.ActorUserId == userId);
        AssertNoSecretAudited();
    }

    [Fact]
    public async Task Replacing_the_trigger_list_of_an_automation_audits_each_trigger_that_changed()
    {
        var db = TestDbContextFactory.Create(nameof(Replacing_the_trigger_list_of_an_automation_audits_each_trigger_that_changed));
        var (userId, workflowId) = await SeedOwnerAsync(db);
        var service = CreateService(db);
        var automation = await service.CreateAutomationAsync(userId, new CreateAutomationRequest(
            "Auto", null, workflowId, null, [new CreateAutomationTriggerRequest("Webhook", WebhookConfig("wh-keep"))]));
        var kept = automation.Triggers.Single();
        _entries.Clear();

        await service.UpdateAutomationAsync(userId, automation.Id, new UpdateAutomationRequest(
            "Auto", null, workflowId, null,
            Triggers: [new UpdateAutomationTriggerItem(kept.Id, "Webhook", """{"webhookId":"wh-keep","secret":"***"}"""),
                       new UpdateAutomationTriggerItem(null, "Webhook", WebhookConfig("wh-new"))]));
        _entries.Select(e => e.Action).Should().BeEquivalentTo("automation.updated", "automation.trigger.added");

        _entries.Clear();
        await service.UpdateAutomationAsync(userId, automation.Id, new UpdateAutomationRequest(
            "Auto", null, workflowId, null, Triggers: []));
        _entries.Select(e => e.Action).Should().BeEquivalentTo(
            "automation.updated", "automation.trigger.removed", "automation.trigger.removed");
        AssertNoSecretAudited();
    }

    [Fact]
    public async Task A_change_that_fails_inside_its_transaction_stores_and_audits_nothing()
    {
        var db = TestDbContextFactory.Create(nameof(A_change_that_fails_inside_its_transaction_stores_and_audits_nothing));
        var (userId, workflowId) = await SeedOwnerAsync(db);
        var findings = Substitute.For<IObjectFindings>();
        var service = CreateService(db, findings);
        var automation = await service.CreateAutomationAsync(userId, new CreateAutomationRequest("Auto", null, workflowId, null, null));
        _entries.Clear();
        findings.SettleAsync(Arg.Any<IReadOnlyCollection<FindingObject>>(), Arg.Any<IReadOnlyCollection<DeviceReference>>(),
                Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<IReadOnlyList<FindingObject>>(new InvalidOperationException("settling failed")));

        var update = () => service.UpdateAutomationAsync(userId, automation.Id, new UpdateAutomationRequest("Renamed", null, workflowId, null, Triggers:
            [new UpdateAutomationTriggerItem(null, "Cron", """{"cronExpression":"0 12 * * *"}""")]));
        await update.Should().ThrowAsync<InvalidOperationException>();
        db.ChangeTracker.Clear();
        var delete = () => service.DeleteAutomationAsync(userId, automation.Id);
        await delete.Should().ThrowAsync<InvalidOperationException>();

        db.ChangeTracker.Clear();
        (await db.Automations.AsNoTracking().SingleAsync(row => row.Id == automation.Id)).Name.Should().Be("Auto");
        _entries.Should().BeEmpty();
    }
}
